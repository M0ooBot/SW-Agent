using System.ComponentModel;
using System.Runtime.InteropServices;
using static SwAgent.Spikes.Spike06.Worker.NativeMethods;

namespace SwAgent.Spikes.Spike06.Worker;

/// <summary>
/// Mechanism (a): a transparent window of the worker's over the spike's SolidWorks frame, and only the frame. It is
/// layered with alpha 1 (invisible, yet it takes the mouse), a tool window (no taskbar button), and never activated:
/// <c>WS_EX_NOACTIVATE</c>, shown with <c>SW_SHOWNOACTIVATE</c>, moved with <c>SWP_NOACTIVATE</c>, and
/// <c>WM_MOUSEACTIVATE</c> answered <c>MA_NOACTIVATEANDEAT</c>, so a click on it is swallowed and focus stays where it
/// was. Every 100 ms it follows the frame's visible bounds and sits directly above the frame in the z-order, below
/// every other window (SolidWorks' own dialogs included); it hides while the frame is minimised or hidden, and ends if
/// the frame goes away. It does not see keys: the keyboard still reaches whatever has the focus (that is a result).
/// Owner "frame" makes it an owned window of the frame (always above it; Windows then shares the two threads' input
/// state), owner "none" keeps it unowned and re-places it every tick.
/// </summary>
internal class BlockingWindow(JsonLog log, int swPid, IntPtr frame, int seconds, bool ownedByFrame, string? mechanism = null)
    : HoldOff(mechanism ?? (ownedByFrame ? "window" : "window-unowned"), log, swPid, frame, seconds)
{
    private readonly string _className = "SwAgentSpike06Block_" + Guid.NewGuid().ToString("N");
    private WndProc? _wndProc; // kept alive: the window class holds a native pointer to it
    private IntPtr _hwnd;
    private IntPtr _cursor;
    private int _clicksSwallowed, _wheel, _activated, _foregroundIsOurs, _zFixes, _moves, _hidden, _setPosFailures;
    private RECT _last;

    /// <summary>The window's handle (0 before Start), for the parent to check it is gone after a kill.</summary>
    public long Hwnd => _hwnd.ToInt64();

    protected override void Setup()
    {
        _wndProc = WindowProc;
        _cursor = LoadCursor(IntPtr.Zero, new IntPtr(IDC_NO));
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = GetModuleHandle(null),
            hCursor = _cursor,
            lpszClassName = _className,
        };
        if (RegisterClassEx(ref wc) == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "RegisterClassEx failed.");
        var r = FrameBounds();
        _hwnd = CreateWindowEx(WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, _className, "SW-Agent spike 6 input hold-off", WS_POPUP,
            r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, ownedByFrame ? Frame : IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateWindowEx failed.");
        if (!SetLayeredWindowAttributes(_hwnd, 0, 1, LWA_ALPHA))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "SetLayeredWindowAttributes failed.");
        Place(show: true);
        Details = new { hwnd = Hwnd, owner = ownedByFrame ? Frame.ToInt64() : 0, bounds = Bounds(r) };
    }

    protected override void Tick() => Place(show: false);

    /// <summary>On the hold-off thread, for every click the window swallows (no I/O here).</summary>
    protected virtual void OnClickEaten() { }

    /// <summary>Follows the frame: same visible bounds, directly above it, never above anything else, never activated.</summary>
    private void Place(bool show)
    {
        if (!IsWindow(Frame))
        {
            ReleaseFromThread("frameGone");
            return;
        }
        if (IsIconic(Frame) || !IsWindowVisible(Frame))
        {
            if (IsWindowVisible(_hwnd))
            {
                ShowWindow(_hwnd, SW_HIDE);
                Interlocked.Increment(ref _hidden);
            }
            return;
        }
        if (GetForegroundWindow() == _hwnd) Interlocked.Increment(ref _foregroundIsOurs); // must stay 0

        var r = FrameBounds();
        bool moved = r.Left != _last.Left || r.Top != _last.Top || r.Right != _last.Right || r.Bottom != _last.Bottom;
        IntPtr above = GetWindow(Frame, GW_HWNDPREV);
        bool zOk = above == _hwnd;
        if (!moved && zOk && IsWindowVisible(_hwnd) && !show) return;

        uint flags = SWP_NOACTIVATE | SWP_SHOWWINDOW | SWP_NOOWNERZORDER;
        IntPtr insertAfter = IntPtr.Zero;
        if (zOk) flags |= SWP_NOZORDER;
        else
        {
            // Directly above the frame: behind whatever is above it now. If that is a topmost window (or nothing), the
            // frame is the top of the normal band, and HWND_TOP puts this window just above it, still not topmost.
            insertAfter = above == IntPtr.Zero || IsTopmost(above) ? HWND_TOP : above;
            Interlocked.Increment(ref _zFixes);
        }
        if (!SetWindowPos(_hwnd, insertAfter, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, flags))
        {
            if (Interlocked.Increment(ref _setPosFailures) == 1) Sample(new { t = Elapsed, setWindowPosFailed = Marshal.GetLastWin32Error() });
            return;
        }
        if (moved)
        {
            Interlocked.Increment(ref _moves);
            _last = r;
        }
        if (show) ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
    }

    private RECT FrameBounds()
    {
        // The visible bounds, without the invisible resize borders, so nothing beside the frame is covered.
        if (DwmGetWindowAttribute(Frame, DWMWA_EXTENDED_FRAME_BOUNDS, out var r, Marshal.SizeOf<RECT>()) == 0) return r;
        GetWindowRect(Frame, out r);
        return r;
    }

    private static bool IsTopmost(IntPtr hwnd) => (GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64() & WS_EX_TOPMOST) != 0;

    private static object Bounds(RECT r) => new { r.Left, r.Top, width = r.Right - r.Left, height = r.Bottom - r.Top };

    private IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_MOUSEACTIVATE:
                // A click: neither activate this window nor deliver the click anywhere.
                if (Interlocked.Increment(ref _clicksSwallowed) <= 20) Sample(new { t = Elapsed, swallowed = "click", message = (lParam.ToInt64() >> 16) & 0xFFFF });
                OnClickEaten();
                return new IntPtr(MA_NOACTIVATEANDEAT);
            case WM_MOUSEWHEEL or WM_MOUSEHWHEEL:
                if (Interlocked.Increment(ref _wheel) <= 5) Sample(new { t = Elapsed, swallowed = "wheel" });
                return IntPtr.Zero;
            case WM_SETCURSOR:
                SetCursor(_cursor); // the "not allowed" cursor over SolidWorks while it is held off
                return new IntPtr(1);
            case WM_ACTIVATE:
                if ((wParam.ToInt64() & 0xFFFF) != 0) Interlocked.Increment(ref _activated); // must stay 0
                return IntPtr.Zero;
            default:
                return DefWindowProc(hWnd, msg, wParam, lParam);
        }
    }

    protected override string? Teardown()
    {
        string? problem = null;
        if (_hwnd != IntPtr.Zero && !DestroyWindow(_hwnd)) problem = $"DestroyWindow failed (Win32 error {Marshal.GetLastWin32Error()})";
        if (_hwnd != IntPtr.Zero && IsWindow(_hwnd)) problem ??= "the window still exists";
        UnregisterClass(_className, GetModuleHandle(null));
        return problem;
    }

    protected override object Stats() => new
    {
        hwnd = Hwnd,
        clicksSwallowed = Volatile.Read(ref _clicksSwallowed),
        wheelSwallowed = Volatile.Read(ref _wheel),
        activated = Volatile.Read(ref _activated),
        foregroundWasThisWindow = Volatile.Read(ref _foregroundIsOurs),
        zOrderFixes = Volatile.Read(ref _zFixes),
        moves = Volatile.Read(ref _moves),
        hiddenWithFrame = Volatile.Read(ref _hidden),
        setWindowPosFailures = Volatile.Read(ref _setPosFailures),
    };
}
