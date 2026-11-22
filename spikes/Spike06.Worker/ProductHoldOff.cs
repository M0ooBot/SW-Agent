using System.ComponentModel;
using System.Runtime.InteropServices;
using static SwAgent.Spikes.Spike06.Worker.NativeMethods;

namespace SwAgent.Spikes.Spike06.Worker;

/// <summary>
/// The product's mechanism as decided after spike 6 (P6-1, P6-2; DESIGN.md §8.4), for the re-run P6-7: the window for
/// the mouse (<see cref="BlockingWindow"/>, owned by the frame) plus a <b>keyboard-only</b> low-level hook, both on this
/// one hold-off thread. No release hot key. The way out:
/// <list type="bullet">
/// <item>A click the window eats while the frame is not the foreground window brings the frame to the foreground
/// (<c>SetForegroundWindow</c>, which Windows allows because this thread received that input). Each try and whether
/// the frame then was foreground is counted and sampled.</item>
/// <item>While the frame is the foreground window, every key press is swallowed (key releases, modifiers, Alt+Tab,
/// Alt+Esc, Ctrl+Esc and the Windows key pass, as in the spike's hook). Two Esc presses within
/// <see cref="DoubleEscMs"/>, with a release between them, end the hold-off (<c>esc-esc</c>). A held Esc's auto-repeat
/// does not count, and neither does a second press after a longer gap. Every Esc is sampled with how it was taken
/// (<c>single</c> with the gap to the press before, <c>held-repeat</c>, <c>double</c>).</item>
/// </list>
/// SolidWorks' other top-level windows (its dialogs, an undocked FeatureManager) are not covered: Esc on a dialog still
/// reaches the dialog.
/// </summary>
internal sealed class ProductHoldOff(JsonLog log, int swPid, IntPtr frame, int seconds, bool stallOnce = false)
    : BlockingWindow(log, swPid, frame, seconds, ownedByFrame: true, mechanism: "product")
{
    /// <summary>Two Esc presses at most this far apart (press to press) end the hold-off (P6-2: "about 0.5 s").</summary>
    public const uint DoubleEscMs = 500;

    private HookProc? _keyProc; // kept alive while hooked
    private IntPtr _keyHook;
    private bool _escDown;
    private uint _lastEscPress;
    private bool _hasLastEsc;
    private int _foregroundTries, _foregroundOk, _keysBlocked, _keysPassedTarget, _keysOther;
    private int _escSingles, _escRepeats, _escDouble, _escElsewhere;
    private const double StallAtSeconds = 8;
    private static readonly TimeSpan StallDuration = TimeSpan.FromSeconds(5);
    private double _stallStarted, _stallEnded;
    private int _callbacksAfterStall, _frameKeysBlockedAfterStall;

    protected override bool UsesReleaseHotKeys => false;

    protected override void Setup()
    {
        // Logged before the hook goes in: once it is in, this thread does no I/O until it is out.
        Log.Event("holdOff.hooking", new { scope = "frame", keyboardOnly = true, doubleEscMs = DoubleEscMs });
        base.Setup();
        _keyProc = KeyProc;
        _keyHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyProc, GetModuleHandle(null), 0);
        if (_keyHook == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "SetWindowsHookEx(WH_KEYBOARD_LL) failed.");
        Details = new { window = Details, keyboardHook = _keyHook.ToInt64(), doubleEscMs = DoubleEscMs };
    }

    protected override void OnClickEaten()
    {
        if (GetForegroundWindow() == Frame) return;
        int n = Interlocked.Increment(ref _foregroundTries);
        bool set = SetForegroundWindow(Frame);
        bool isForeground = GetForegroundWindow() == Frame;
        if (isForeground) Interlocked.Increment(ref _foregroundOk);
        if (n <= 5) Sample(new { t = Elapsed, foregroundTry = n, setForegroundWindow = set, frameIsForeground = isForeground });
    }

    protected override void Tick()
    {
        if (stallOnce && _stallStarted == 0 && Elapsed >= StallAtSeconds)
        {
            // Deliberately stop pumping messages on this thread. The worker STA and pipe stay live.
            // The thread resumes on its own even if Windows stops delivering hook callbacks.
            Volatile.Write(ref _stallStarted, Elapsed);
            Thread.Sleep(StallDuration);
            Volatile.Write(ref _stallEnded, Elapsed);
        }
        base.Tick();
    }

    private IntPtr KeyProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            if (_stallEnded > 0) Interlocked.Increment(ref _callbacksAfterStall);
            uint msg = (uint)wParam.ToInt64();
            var key = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            int vk = (int)key.vkCode;
            bool down = msg is WM_KEYDOWN or WM_SYSKEYDOWN;
            if (vk == VK_ESCAPE && !down) _escDown = false; // every release, wherever it goes: the next press is a new one
            bool target = down && GetAncestor(GetForegroundWindow(), GA_ROOT) == Frame;
            if (!target)
            {
                if (down && vk == VK_ESCAPE) EscapeElsewhere();
                Interlocked.Increment(ref _keysOther);
                return CallNextHookEx(_keyHook, nCode, wParam, lParam);
            }
            bool ctrl = Pressed(VK_CONTROL), alt = Pressed(VK_MENU), win = Pressed(VK_LWIN) || Pressed(VK_RWIN);
            bool exempt = IsModifier(vk) || win || (alt && vk == VK_TAB) || ((alt || ctrl) && vk == VK_ESCAPE);
            if (exempt)
            {
                Interlocked.Increment(ref _keysPassedTarget);
                return CallNextHookEx(_keyHook, nCode, wParam, lParam);
            }
            if (vk == VK_ESCAPE) return Escape(key.time);
            if (_stallEnded > 0) Interlocked.Increment(ref _frameKeysBlockedAfterStall);
            if (Interlocked.Increment(ref _keysBlocked) <= 20) Sample(new { t = Elapsed, blocked = "key", vk });
            return new IntPtr(1);
        }
        return CallNextHookEx(_keyHook, nCode, wParam, lParam);
    }

    /// <summary>An Esc press at the frame: always swallowed; the second of two quick presses ends the hold-off.</summary>
    private IntPtr Escape(uint time)
    {
        if (_escDown)
        {
            // Auto-repeat of a held Esc: no release since the last press, so it never counts as a second press.
            if (Interlocked.Increment(ref _escRepeats) <= 3) Sample(new { t = Elapsed, esc = "held-repeat" });
            return new IntPtr(1);
        }
        _escDown = true;
        uint? gap = _hasLastEsc ? unchecked(time - _lastEscPress) : null;
        _lastEscPress = time;
        _hasLastEsc = true;
        if (gap is { } g && g <= DoubleEscMs)
        {
            Interlocked.Increment(ref _escDouble);
            Sample(new { t = Elapsed, esc = "double", gapMs = g });
            ReleaseFromThread("esc-esc");
            return new IntPtr(1);
        }
        Interlocked.Increment(ref _escSingles);
        Sample(new { t = Elapsed, esc = "single", gapMs = gap });
        return new IntPtr(1);
    }

    /// <summary>An Esc press while something other than the frame is in front (one of SolidWorks' own dialogs, another
    /// app): passed on, never counted toward Esc Esc. Sampled with the window in front and whether it is SolidWorks'
    /// (part E: Esc on a SolidWorks dialog during a hold-off).</summary>
    private void EscapeElsewhere()
    {
        int n = Interlocked.Increment(ref _escElsewhere);
        if (n > 5) return;
        IntPtr foreground = GetForegroundWindow();
        _ = GetWindowThreadProcessId(foreground, out uint pid);
        Sample(new { t = Elapsed, esc = "elsewhere", counted = false, foreground = foreground.ToInt64(), foregroundIsSolidWorks = pid == (uint)SwPid });
    }

    private static bool Pressed(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    private static bool IsModifier(int vk) => vk is VK_SHIFT or VK_CONTROL or VK_MENU or VK_LSHIFT or VK_RSHIFT
        or VK_LCONTROL or VK_RCONTROL or VK_LMENU or VK_RMENU or VK_LWIN or VK_RWIN;

    protected override string? Teardown()
    {
        string? hook = null;
        if (_keyHook != IntPtr.Zero && !UnhookWindowsHookEx(_keyHook)) hook = $"keyboard hook: UnhookWindowsHookEx failed (Win32 error {Marshal.GetLastWin32Error()})";
        _keyHook = IntPtr.Zero;
        string? window = base.Teardown();
        return hook is null ? window : window is null ? hook : $"{hook}; {window}";
    }

    protected override object Stats() => new
    {
        window = base.Stats(),
        foregroundTries = Volatile.Read(ref _foregroundTries),
        foregroundOk = Volatile.Read(ref _foregroundOk),
        keysBlocked = Volatile.Read(ref _keysBlocked),
        keysPassedToTarget = Volatile.Read(ref _keysPassedTarget),
        keysPassedElsewhereOrUp = Volatile.Read(ref _keysOther),
        escSingles = Volatile.Read(ref _escSingles),
        escHeldRepeats = Volatile.Read(ref _escRepeats),
        escDouble = Volatile.Read(ref _escDouble),
        escElsewhere = Volatile.Read(ref _escElsewhere),
        stall = stallOnce ? new
        {
            startedSeconds = Volatile.Read(ref _stallStarted),
            endedSeconds = Volatile.Read(ref _stallEnded),
            keyboardCallbacksAfterStall = Volatile.Read(ref _callbacksAfterStall),
            frameKeysBlockedAfterStall = Volatile.Read(ref _frameKeysBlockedAfterStall),
        } : null,
    };
}
