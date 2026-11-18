using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using static SwAgent.Spikes.NativeMethods;

namespace SwAgent.Spikes;

/// <summary>Where <see cref="Sta.PostHeartbeat"/> sends its no-op message.</summary>
public enum HeartbeatTarget
{
    /// <summary>No heartbeat is posted.</summary>
    None,

    /// <summary><c>PostMessage</c> to the STA's message-only window.</summary>
    Window,

    /// <summary><c>PostThreadMessage</c> to the STA thread (a message with no window).</summary>
    Thread,
}

/// <summary>
/// A dedicated STA thread with a real Win32 message pump (<c>GetMessage</c> / <c>DispatchMessage</c>), unlike
/// SW File Manager's <c>StaComRunner</c>, which waits on a <c>BlockingCollection</c>. It registers a
/// <see cref="MessageFilter"/> (<c>CoRegisterMessageFilter</c>) that logs every <c>RetryRejectedCall</c> and
/// <c>MessagePending</c>.
///
/// <para>Work is queued and the pump is woken by a message to the thread's message-only window (a window message
/// survives modal loops that drop thread messages). Work never runs re-entrantly: if COM dispatches the wake-up
/// message while a work item is inside an outgoing call, it is ignored and the outer drain loop picks the item up
/// once the current item returns.</para>
///
/// <para>The heartbeat (DESIGN.md §4.1, spike 1 step 4) is a no-op message posted from another thread, at most one
/// outstanding at a time. It is consumed either by the pump, when the thread is idle, or inside
/// <c>MessagePending</c>, when the thread is waiting on an outgoing COM call; both are logged.</para>
/// </summary>
public sealed class Sta : IDisposable
{
    private const uint WM_WORK = WM_APP + 1;
    private const uint WM_HEARTBEAT = WM_APP + 2;

    private readonly ConcurrentQueue<Action> _queue = new();
    private readonly Thread _thread;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly JsonLog _log;
    private readonly string _className = "SwAgentSpikeSta_" + Guid.NewGuid().ToString("N");
    private WndProc? _wndProc; // kept alive: the window holds a native pointer to it
    private IntPtr _window;
    private uint _threadId;
    private bool _draining;
    private volatile bool _disposed;

    private int _hbOutstanding;
    private long _hbSeq;
    private long _hbPostedAtTicks;

    public Sta(string name, JsonLog log, TimeSpan retryWindow)
    {
        _log = log;
        Filter = new MessageFilter(log, retryWindow) { OnMessagePending = TakeHeartbeatFromQueue };
        _thread = new Thread(ThreadMain) { IsBackground = true, Name = name };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        // Throws the thread's own start failure, or TimeoutException.
        _ready.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
    }

    public MessageFilter Filter { get; }

    public uint ThreadId => _threadId;

    /// <summary>True when called on this STA's thread.</summary>
    public bool IsCurrent => Environment.CurrentManagedThreadId == _thread.ManagedThreadId;

    /// <summary>Runs <paramref name="work"/> on the STA thread. Called on the STA thread itself, it runs inline.</summary>
    public Task<T> Run<T>(Func<T> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (IsCurrent)
        {
            try { return Task.FromResult(work()); }
            catch (Exception ex) { return Task.FromException<T>(ex); }
        }

        ObjectDisposedException.ThrowIf(_disposed, this);
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _queue.Enqueue(() =>
        {
            try { tcs.TrySetResult(work()); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        });
        if (!PostMessage(_window, WM_WORK, IntPtr.Zero, IntPtr.Zero))
            tcs.TrySetException(new InvalidOperationException($"Could not wake the STA thread (Win32 error {Marshal.GetLastWin32Error()})."));
        return tcs.Task;
    }

    public Task Run(Action work)
    {
        ArgumentNullException.ThrowIfNull(work);
        return Run(() =>
        {
            work();
            return true;
        });
    }

    /// <summary>
    /// Posts one heartbeat message unless one is still outstanding (not yet taken by the pump or by
    /// <c>MessagePending</c>). Returns whether a message was posted. Callable from any thread.
    /// </summary>
    public bool PostHeartbeat(HeartbeatTarget target)
    {
        if (target == HeartbeatTarget.None) return false;
        if (Interlocked.CompareExchange(ref _hbOutstanding, 1, 0) != 0)
        {
            _log.Event("hb.skipped", new { reason = "previous heartbeat still outstanding", seq = Interlocked.Read(ref _hbSeq) });
            return false;
        }
        long seq = Interlocked.Increment(ref _hbSeq);
        Interlocked.Exchange(ref _hbPostedAtTicks, Environment.TickCount64);
        bool ok = target == HeartbeatTarget.Window
            ? PostMessage(_window, WM_HEARTBEAT, new IntPtr(seq), IntPtr.Zero)
            : PostThreadMessage(_threadId, WM_HEARTBEAT, new IntPtr(seq), IntPtr.Zero);
        if (!ok)
        {
            Interlocked.Exchange(ref _hbOutstanding, 0);
            _log.Event("hb.postFailed", new { seq, target = target.ToString(), win32Error = Marshal.GetLastWin32Error() });
            return false;
        }
        _log.Event("hb.posted", new { seq, target = target.ToString() });
        return true;
    }

    private void ThreadMain()
    {
        IOleMessageFilter? previous = null;
        try
        {
            _threadId = GetCurrentThreadId();
            Marshal.ThrowExceptionForHR(CoRegisterMessageFilter(Filter, out previous));
            CreateMessageWindow();
            _ready.SetResult();
        }
        catch (Exception ex)
        {
            _ready.TrySetException(ex);
            return;
        }

        try
        {
            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.hwnd == IntPtr.Zero && msg.message == WM_HEARTBEAT)
                {
                    ConsumeHeartbeat(msg.wParam, "pump-thread-message");
                    continue;
                }
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }
        finally
        {
            if (_window != IntPtr.Zero) DestroyWindow(_window);
            UnregisterClass(_className, GetModuleHandle(null));
            _ = CoRegisterMessageFilter(previous, out _);
        }
    }

    private void CreateMessageWindow()
    {
        _wndProc = WindowProc;
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = GetModuleHandle(null),
            lpszClassName = _className,
        };
        if (RegisterClassEx(ref wc) == 0)
            throw new InvalidOperationException($"RegisterClassEx failed (Win32 error {Marshal.GetLastWin32Error()}).");
        _window = CreateWindowEx(0, _className, _className, 0, 0, 0, 0, 0, HWND_MESSAGE, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
        if (_window == IntPtr.Zero)
            throw new InvalidOperationException($"CreateWindowEx failed (Win32 error {Marshal.GetLastWin32Error()}).");
    }

    private IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_WORK:
                Drain();
                return IntPtr.Zero;
            case WM_HEARTBEAT:
                ConsumeHeartbeat(wParam, "pump-window-message");
                return IntPtr.Zero;
            case WM_CLOSE:
                PostQuitMessage(0);
                return IntPtr.Zero;
            default:
                return DefWindowProc(hWnd, msg, wParam, lParam);
        }
    }

    private void Drain()
    {
        if (_draining)
        {
            // Dispatched re-entrantly while a work item waits on an outgoing COM call: the outer loop below runs
            // whatever is queued once that item returns.
            return;
        }
        _draining = true;
        try
        {
            while (_queue.TryDequeue(out var work)) work();
        }
        finally
        {
            _draining = false;
        }
    }

    /// <summary>MessagePending's callback: removes a queued heartbeat (window or thread message) so the next one
    /// can be posted, and says which it found.</summary>
    private string? TakeHeartbeatFromQueue()
    {
        if (PeekMessage(out var m, _window, WM_HEARTBEAT, WM_HEARTBEAT, PM_REMOVE))
            return ConsumeHeartbeat(m.wParam, "messagePending-window-message");
        if (PeekMessage(out m, new IntPtr(-1), WM_HEARTBEAT, WM_HEARTBEAT, PM_REMOVE))
            return ConsumeHeartbeat(m.wParam, "messagePending-thread-message");
        return null;
    }

    private string ConsumeHeartbeat(IntPtr wParam, string via)
    {
        long latency = Environment.TickCount64 - Interlocked.Read(ref _hbPostedAtTicks);
        Interlocked.Exchange(ref _hbOutstanding, 0);
        // inCall: true when a work item is running, i.e. the message was dispatched inside COM's modal loop while an
        // outgoing call waits; false when the idle pump took it.
        _log.Event("hb.consumed", new { seq = wParam.ToInt64(), via, inCall = _draining, msSincePosted = latency });
        return $"seq {wParam.ToInt64()} via {via}{(_draining ? " in call" : "")}";
    }

    /// <summary>Stops the pump. Work still queued is abandoned. If the thread is wedged inside a COM call it is
    /// left behind (it is a background thread and dies with the process).</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_window != IntPtr.Zero) PostMessage(_window, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        if (!_thread.Join(TimeSpan.FromSeconds(10)))
            _log.Event("sta.disposeTimedOut", new { thread = _thread.Name });
    }
}
