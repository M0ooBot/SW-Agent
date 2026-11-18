using System.ComponentModel;
using System.Runtime.InteropServices;
using static SwAgent.Spikes.Spike06.Worker.NativeMethods;

namespace SwAgent.Spikes.Spike06.Worker;

/// <summary>
/// Mechanism (b): low-level mouse and keyboard hooks (<c>WH_MOUSE_LL</c>, <c>WH_KEYBOARD_LL</c>) on the hold-off's own
/// message-loop thread, filtered to the spike's SolidWorks only. Scope "frame": a click or wheel over the frame (or a
/// child of it), and a key while the frame is the foreground window; SolidWorks' other top-level windows (its dialogs,
/// Measure) are let through. Scope "process": every window of that SolidWorks process. Everything else is passed on.
/// Pointer moves are always passed (the cursor never sticks), and so is every key-up, every modifier, and the system
/// keys (Alt+Tab, Alt+Esc, Ctrl+Esc, the Windows key), so the user can always leave SolidWorks. Ctrl+Alt+Break (or
/// Ctrl+Alt+Pause) ends the hold-off at once. The procedures do no I/O and no cross-process calls beyond
/// <c>WindowFromPoint</c> and <c>GetWindowThreadProcessId</c>, so they answer well inside Windows' hook timeout.
/// </summary>
internal sealed class InputHook(JsonLog log, int swPid, IntPtr frame, int seconds, bool processScope)
    : HoldOff(processScope ? "hook-process" : "hook", log, swPid, frame, seconds)
{
    private HookProc? _mouseProc; // kept alive while hooked
    private HookProc? _keyProc;
    private IntPtr _mouseHook;
    private IntPtr _keyHook;
    private readonly bool[] _downPassed = new bool[5];
    private int _mouseBlocked, _mousePassed, _keysBlocked, _keysPassedTarget, _keysOther, _releaseKey;

    protected override void Setup()
    {
        _mouseProc = MouseProc;
        _keyProc = KeyProc;
        IntPtr module = GetModuleHandle(null);
        object? timeout = HookTimeoutSetting();
        string scope = Mechanism == "hook" ? "frame" : "process";
        // Logged before the hooks go in: once they are in, this thread does no I/O until they are out.
        Log.Event("holdOff.hooking", new { scope, lowLevelHooksTimeoutMs = timeout });
        _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, module, 0);
        if (_mouseHook == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "SetWindowsHookEx(WH_MOUSE_LL) failed.");
        _keyHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyProc, module, 0);
        if (_keyHook == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "SetWindowsHookEx(WH_KEYBOARD_LL) failed.");
        Details = new { mouseHook = _mouseHook.ToInt64(), keyboardHook = _keyHook.ToInt64(), scope, lowLevelHooksTimeoutMs = timeout };
    }

    /// <summary>Whether a window belongs to what is held off: the frame (scope "frame") or the process.</summary>
    private bool IsTarget(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        IntPtr root = GetAncestor(hwnd, GA_ROOT);
        if (Mechanism == "hook") return root == Frame;
        _ = GetWindowThreadProcessId(root, out uint pid);
        return pid == (uint)SwPid;
    }

    private IntPtr MouseProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            uint msg = (uint)wParam.ToInt64();
            if (msg != WM_MOUSEMOVE)
            {
                var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                int button = ButtonOf(msg);
                bool down = msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN or WM_XBUTTONDOWN
                    or WM_LBUTTONDBLCLK or WM_RBUTTONDBLCLK or WM_MBUTTONDBLCLK or WM_XBUTTONDBLCLK;
                bool up = msg is WM_LBUTTONUP or WM_RBUTTONUP or WM_MBUTTONUP or WM_XBUTTONUP;
                bool target = IsTarget(WindowFromPoint(info.pt));
                bool block;
                if (up && button >= 0 && _downPassed[button])
                {
                    block = false; // its press went through (outside SolidWorks): let the release follow it
                    _downPassed[button] = false;
                }
                else
                {
                    block = target;
                }
                if (down && button >= 0) _downPassed[button] = !block;
                if (block)
                {
                    if (Interlocked.Increment(ref _mouseBlocked) <= 20) Sample(new { t = Elapsed, blocked = "mouse", message = msg, info.pt.X, info.pt.Y });
                    return new IntPtr(1);
                }
                Interlocked.Increment(ref _mousePassed);
            }
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private IntPtr KeyProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            uint msg = (uint)wParam.ToInt64();
            var key = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            int vk = (int)key.vkCode;
            bool down = msg is WM_KEYDOWN or WM_SYSKEYDOWN;
            bool ctrl = Pressed(VK_CONTROL), alt = Pressed(VK_MENU), win = Pressed(VK_LWIN) || Pressed(VK_RWIN);
            if (down && (vk == VK_CANCEL || vk == VK_PAUSE) && ctrl && alt)
            {
                Interlocked.Increment(ref _releaseKey);
                ReleaseFromThread("releaseKey");
                return new IntPtr(1);
            }
            bool target = down && IsTarget(GetForegroundWindow());
            if (!target)
            {
                Interlocked.Increment(ref _keysOther);
            }
            else
            {
                bool exempt = IsModifier(vk) || win || (alt && vk == VK_TAB) || ((alt || ctrl) && vk == VK_ESCAPE);
                if (!exempt)
                {
                    if (Interlocked.Increment(ref _keysBlocked) <= 20) Sample(new { t = Elapsed, blocked = "key", vk, ctrl, alt });
                    return new IntPtr(1);
                }
                Interlocked.Increment(ref _keysPassedTarget);
            }
        }
        return CallNextHookEx(_keyHook, nCode, wParam, lParam);
    }

    private static bool Pressed(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    private static bool IsModifier(int vk) => vk is VK_SHIFT or VK_CONTROL or VK_MENU or VK_LSHIFT or VK_RSHIFT
        or VK_LCONTROL or VK_RCONTROL or VK_LMENU or VK_RMENU or VK_LWIN or VK_RWIN;

    private static int ButtonOf(uint msg) => msg switch
    {
        WM_LBUTTONDOWN or WM_LBUTTONUP or WM_LBUTTONDBLCLK => 0,
        WM_RBUTTONDOWN or WM_RBUTTONUP or WM_RBUTTONDBLCLK => 1,
        WM_MBUTTONDOWN or WM_MBUTTONUP or WM_MBUTTONDBLCLK => 2,
        WM_XBUTTONDOWN or WM_XBUTTONUP or WM_XBUTTONDBLCLK => 3,
        _ => -1, // the wheel: no press to pair
    };

    /// <summary>HKCU\Control Panel\Desktop\LowLevelHooksTimeout, if set (Windows removes a hook that exceeds it).</summary>
    private static object? HookTimeoutSetting()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
            return key?.GetValue("LowLevelHooksTimeout");
        }
        catch (System.Security.SecurityException) { return null; }
    }

    protected override string? Teardown()
    {
        var problems = new List<string>();
        if (_keyHook != IntPtr.Zero && !UnhookWindowsHookEx(_keyHook)) problems.Add($"keyboard hook: Win32 error {Marshal.GetLastWin32Error()}");
        if (_mouseHook != IntPtr.Zero && !UnhookWindowsHookEx(_mouseHook)) problems.Add($"mouse hook: Win32 error {Marshal.GetLastWin32Error()}");
        _keyHook = _mouseHook = IntPtr.Zero;
        return problems.Count == 0 ? null : "UnhookWindowsHookEx failed: " + string.Join("; ", problems);
    }

    protected override object Stats() => new
    {
        mouseBlocked = Volatile.Read(ref _mouseBlocked),
        mousePassed = Volatile.Read(ref _mousePassed),
        keysBlocked = Volatile.Read(ref _keysBlocked),
        keysPassedToTarget = Volatile.Read(ref _keysPassedTarget),
        keysPassedElsewhereOrUp = Volatile.Read(ref _keysOther),
        releaseKey = Volatile.Read(ref _releaseKey),
    };
}
