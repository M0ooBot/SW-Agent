using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using static SwAgent.Host.Jobs.FrameInputNative;

namespace SwAgent.Host.Jobs;

/// <summary>The input lease observed at guarded write boundaries.</summary>
internal interface IWriteInputHold
{
    bool IsHolding { get; }
    bool WasReleasedByUser { get; }
}

/// <summary>A bounded mouse shield and keyboard-only hook on their own Windows message thread.</summary>
internal sealed partial class FrameInputHold(int pid, nint frame, TimeSpan duration, Action<int, string?> stateChanged,
    BridgeJobClock? bridgeClock = null, Action<int>? observeHold = null) : IDisposable, IWriteInputHold
{
    private const uint ReleaseMessage = WM_APP + 1;
    private static readonly TimeSpan TeardownTimeout = TimeSpan.FromSeconds(2);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly DoubleEscape _escape = new();
    private readonly object _releaseGate = new();
    private readonly string _className = "SwAgentInputHold_" + Guid.NewGuid().ToString("N");
    private Thread? _thread;
    private uint _threadId;
    private string? _reason;
    private nint _module, _shield, _cursor, _hook;
    private WndProc? _windowProc;
    private HookProc? _keyboardProc;
    private RECT _lastBounds;
    private bool _classRegistered;

    internal string? RemovalError { get; private set; }
    internal string? Failure { get; private set; }
    internal string Reason => Volatile.Read(ref _reason) ?? "unavailable";
    public bool WasReleasedByUser => Reason is "release-input" or "esc-esc";
    public bool IsHolding => _ready.Task.IsCompletedSuccessfully && Volatile.Read(ref _reason) is null &&
        bridgeClock?.LeaseExpired != true;

#if DEBUG
    internal bool MatchesHeldFrame(nint expected, int owner) => expected == frame && owner == pid && IsHolding && OwnsFrame();
#endif

    // The bridge adjudicates deadline expiry, including a dialog on the deadline boundary.
    // A disconnected or stalled bridge cannot keep the input controls installed indefinitely.
    private string? ExpirationReason => bridgeClock is not null
        ? (bridgeClock.LeaseExpired ? "bridgeClockLost" : null)
        : (_clock.Elapsed >= duration ? "maxDuration" : null);

    internal void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "SolidWorks input hold" };
        _thread.Start();
        if (!_ready.Task.Wait(TeardownTimeout))
        {
            Release("unavailable");
            WaitForExit();
        }
    }

    internal void Release(string reason)
    {
        lock (_releaseGate)
        {
            if (_reason is not null)
                return;
            Volatile.Write(ref _reason, reason);
        }
        var threadId = Volatile.Read(ref _threadId);
        if (threadId != 0)
            _ = PostThreadMessage(threadId, ReleaseMessage, 0, 0);
    }

    // Only run the local atomic rename here. COM and long-running verification must run
    // outside the gate so that the input hook can process a takeover during those calls.
    internal void PublishWhileHolding(Action publish)
    {
        lock (_releaseGate)
        {
            if (!IsHolding || (bridgeClock is null && _clock.Elapsed >= duration))
                throw new IOException("SolidWorks input was released before study capture publication.");
            publish();
        }
    }

    public void Dispose()
    {
        Release("act-ended");
        WaitForExit();
    }

    private void WaitForExit()
    {
        // Process death removes both input controls even if their owner thread has become wedged.
        if (_thread is { } thread && !thread.Join(TeardownTimeout))
            Environment.FailFast("The SolidWorks input hold thread did not exit after release.");
    }

    private int SecondsLeft()
    {
        var remaining = bridgeClock?.Remaining ?? duration - _clock.Elapsed;
        return (int)Math.Clamp(Math.Ceiling(remaining.TotalSeconds), 1, int.MaxValue);
    }

    private void Run()
    {
        nuint timer = 0;
        try
        {
            if (SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2) == 0)
                throw Win32Failure("Could not set per-monitor DPI awareness for the input hold.");
            if (!OwnsFrame())
                throw new InvalidOperationException("The input hold could not identify the attached SolidWorks frame.");

            // Create the message queue before exposing the thread ID to off-STA cancellation.
            timer = SetTimer(0, 0, 100, 0);
            if (timer == 0)
                throw Win32Failure("Could not start the input hold timer.");
            Volatile.Write(ref _threadId, GetCurrentThreadId());
            if (Volatile.Read(ref _reason) is not null)
                return;

            InstallControls();
            var nextObservation = _clock.Elapsed + TimeSpan.FromSeconds(2);
            if (ExpirationReason is { } expired)
                Release(expired);
            if (Volatile.Read(ref _reason) is not null)
                return;
            stateChanged(SecondsLeft(), null);
            _ready.TrySetResult();

            int read;
            while ((read = GetMessage(out var message, 0, 0, 0)) > 0)
            {
                if (Volatile.Read(ref _reason) is not null)
                    break;
                if (ExpirationReason is { } expiration)
                {
                    Release(expiration);
                    break;
                }
                if (message.hwnd == 0 && message.message == WM_TIMER)
                {
                    if (!OwnsFrame())
                    {
                        Release("frameGone");
                        break;
                    }
                    if (observeHold is not null && _clock.Elapsed >= nextObservation && IsHolding)
                    {
                        observeHold(SecondsLeft());
                        nextObservation = _clock.Elapsed + TimeSpan.FromSeconds(2);
                    }
                    ProbeStall();
                    PlaceShield();
                    continue;
                }
                if (message.hwnd == 0 && message.message == ReleaseMessage)
                    break;
                _ = TranslateMessage(ref message);
                _ = DispatchMessage(ref message);
            }
            if (read < 0)
                throw Win32Failure("Could not read the input hold message queue.");
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            Failure = error.Message;
            Release("unavailable");
        }
        finally
        {
            if (timer != 0)
                _ = KillTimer(0, timer);
            RemoveControls();
            _clock.Stop();
            Volatile.Write(ref _threadId, 0);
            stateChanged(0, Reason);
            _ready.TrySetResult();
        }
    }

    private void InstallControls()
    {
        _module = GetModuleHandle(null);
        _windowProc = WindowProc;
        _cursor = LoadCursor(0, IDC_NO);
        var window = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_windowProc),
            hInstance = _module,
            hCursor = _cursor,
            lpszClassName = _className,
        };
        _classRegistered = RegisterClassEx(ref window) != 0;
        if (!_classRegistered)
            throw Win32Failure("Could not register the input shield window.");
        var bounds = FrameBounds();
        _shield = CreateWindowEx(WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, _className,
            "SW-Agent input hold", WS_POPUP, bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top,
            frame, 0, _module, 0);
        if (_shield == 0 || !SetLayeredWindowAttributes(_shield, 0, 1, LWA_ALPHA))
            throw Win32Failure("Could not create the input shield over SolidWorks.");
        PlaceShield();
        _keyboardProc = KeyboardProc;
        _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, _module, 0);
        if (_hook == 0)
            throw Win32Failure("Could not install the SolidWorks keyboard input hold.");
    }

    private bool OwnsFrame() => frame != 0 && IsWindow(frame) &&
        GetWindowThreadProcessId(frame, out var owner) != 0 && owner == (uint)pid;

    private RECT FrameBounds()
    {
        if (DwmGetWindowAttribute(frame, DWMWA_EXTENDED_FRAME_BOUNDS, out var bounds, Marshal.SizeOf<RECT>()) != 0 &&
            !GetWindowRect(frame, out bounds))
            throw Win32Failure("Could not read the bounds of the SolidWorks frame.");
        return bounds;
    }

    private void PlaceShield()
    {
        if (IsIconic(frame) || !IsWindowVisible(frame))
        {
            _ = ShowWindow(_shield, SW_HIDE);
            return;
        }
        var bounds = FrameBounds();
        var above = GetWindow(frame, GW_HWNDPREV);
        var directlyAbove = above == _shield;
        if (directlyAbove && _lastBounds.Equals(bounds) && IsWindowVisible(_shield))
            return;
        // Stay behind any dialog or tool window above the frame. HWND_TOP is the top of the normal band.
        var insertAfter = above == 0 || (GetWindowLongPtr(above, GWL_EXSTYLE).ToInt64() & WS_EX_TOPMOST) != 0 ? HWND_TOP : above;
        var flags = SWP_SHOWWINDOW | SWP_NOACTIVATE | SWP_NOOWNERZORDER | (directlyAbove ? SWP_NOZORDER : 0);
        if (!SetWindowPos(_shield, insertAfter, bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top, flags))
            throw Win32Failure("Could not place the input shield above the SolidWorks frame.");
        _lastBounds = bounds;
    }

    private nint WindowProc(nint window, uint message, nint wParam, nint lParam)
    {
        switch (message)
        {
            case WM_MOUSEACTIVATE:
                if (Volatile.Read(ref _reason) is not null || !OwnsFrame())
                {
                    _ = ShowWindow(window, SW_HIDE);
                    return MA_NOACTIVATE;
                }
                ObserveClick();
                if (GetForegroundWindow() != frame)
                    _ = SetForegroundWindow(frame);
                return MA_NOACTIVATEANDEAT;
            case WM_MOUSEWHEEL or WM_MOUSEHWHEEL:
                ObserveWheel();
                return 0;
            case WM_SETCURSOR:
                _ = SetCursor(_cursor);
                return 1;
            case WM_ACTIVATE:
                return 0;
            default:
                return DefWindowProc(window, message, wParam, lParam);
        }
    }

    private nint KeyboardProc(int code, nint wParam, nint lParam)
    {
        if (code < 0 || Volatile.Read(ref _reason) is not null)
            return CallNextHookEx(_hook, code, wParam, lParam);
        ObserveKeyboardCallback();
        var data = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
        var key = (int)data.vkCode;
        bool down = (uint)wParam is WM_KEYDOWN or WM_SYSKEYDOWN;
        var foreground = down ? GetForegroundWindow() : 0;
        bool onFrame = down && GetAncestor(foreground, GA_ROOT) == frame;
        bool exempt = !onFrame || IsModifier(key) || Pressed(VK_LWIN) || Pressed(VK_RWIN) ||
            (Pressed(VK_MENU) && key is VK_TAB or VK_ESCAPE) || (Pressed(VK_CONTROL) && key == VK_ESCAPE);
        ObserveProbeKey(key, down, exempt, data.flags, foreground);
        if (key == VK_ESCAPE && _escape.Observe(down, !exempt, data.time))
            Release("esc-esc");
        if (exempt)
            return CallNextHookEx(_hook, code, wParam, lParam);
        if (key != VK_ESCAPE)
            ObserveBlockedKey();
        return 1;
    }

    private static bool Pressed(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;

    private static bool IsModifier(int key) => key is VK_SHIFT or VK_CONTROL or VK_MENU or VK_LSHIFT or VK_RSHIFT
        or VK_LCONTROL or VK_RCONTROL or VK_LMENU or VK_RMENU or VK_LWIN or VK_RWIN;

    partial void ProbeStall();
    partial void ObserveClick();
    partial void ObserveWheel();
    partial void ObserveKeyboardCallback();
    partial void ObserveBlockedKey();
    partial void ObserveProbeKey(int key, bool down, bool exempt, uint flags, nint foreground);

    private void RemoveControls()
    {
        if (_hook != 0 && !UnhookWindowsHookEx(_hook))
            RemovalError = Win32Failure("Could not confirm removal of the keyboard input hold.").Message;
        if (_shield != 0 && !DestroyWindow(_shield) && IsWindow(_shield))
            RemovalError = Win32Failure("Could not confirm removal of the SolidWorks input shield.").Message;
        if (_classRegistered)
            _ = UnregisterClass(_className, _module);
    }

    private static Win32Exception Win32Failure(string message) => new(Marshal.GetLastWin32Error(), message);

    internal sealed class DoubleEscape
    {
        private const uint MaximumGapMs = 500;
        private bool _down, _hasPress;
        private uint _lastPress;

        internal bool Observe(bool down, bool onFrame, uint time)
        {
            if (!down)
            {
                _down = false;
                return false;
            }
            if (!onFrame)
            {
                _down = true;
                _hasPress = false;
                return false;
            }
            if (_down)
                return false;
            _down = true;
            var release = _hasPress && unchecked(time - _lastPress) <= MaximumGapMs;
            _lastPress = time;
            _hasPress = true;
            return release;
        }
    }
}
