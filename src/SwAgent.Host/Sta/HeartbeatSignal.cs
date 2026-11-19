using static SwAgent.Host.Interop.NativeMethods;

namespace SwAgent.Host.Sta;

/// <summary>
/// The heartbeat's signal of a call held behind a dialog (SPEC/02 §4.2, DESIGN.md §4.1, spike 1). The
/// heartbeat thread posts <see cref="Message"/> to the STA thread's message-only window once a second,
/// never with one still outstanding (so the STA queue never fills while it works outside COM). While an
/// outgoing COM call waits, COM calls the message filter's <c>MessagePending</c> for that message: it
/// records when the call began and when it was last seen waiting, and removes that message (that window,
/// that message only), so the next one can be posted. Outside a call the window procedure takes it.
/// <see cref="InComCallSince"/> is the call's start while the last <c>MessagePending</c> (or
/// <c>RetryRejectedCall</c>) is under 2 s old. The pair is copied under a lock held only for the copy:
/// the STA never waits on the heartbeat thread.
/// </summary>
/// <param name="time">The clock.</param>
internal sealed class HeartbeatSignal(TimeProvider time)
{
    /// <summary>The posted message: WM_APP + 1.</summary>
    public const uint Message = WmApp + 1;

    /// <summary>How recent the last sign of a waiting call must be for the call to count as still in progress.</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromSeconds(2);

    private readonly Lock _gate = new();
    private nint _window;
    private int _posted;
    private long _taken;
    private DateTimeOffset? _callStart;
    private DateTimeOffset? _lastPending;

    /// <summary>Creates the signal on the system clock.</summary>
    public HeartbeatSignal()
        : this(TimeProvider.System)
    {
    }

    /// <summary>The STA thread's message-only window, or 0 while there is none (posts are then skipped).</summary>
    public nint Window
    {
        get => Volatile.Read(ref _window);
        internal set => Volatile.Write(ref _window, value);
    }

    /// <summary>Whether a posted message has not been taken yet.</summary>
    public bool Outstanding => Volatile.Read(ref _posted) != 0;

    /// <summary>How many posted messages <c>MessagePending</c> took out of the queue (that is, inside a waiting call).</summary>
    public long TakenInCall => Interlocked.Read(ref _taken);

    /// <summary>Posts the heartbeat message unless one is still outstanding. Any thread.</summary>
    /// <returns>Whether a message was posted.</returns>
    public bool TryPost()
    {
        var window = Window;
        if (window == 0 || Interlocked.CompareExchange(ref _posted, 1, 0) != 0)
            return false;
        if (PostMessage(window, Message, 0, 0))
            return true;
        Volatile.Write(ref _posted, 0); // the window is gone: nothing is outstanding
        return false;
    }

    /// <summary><c>MessagePending</c>, on the STA thread inside a waiting call: records the call and takes the heartbeat message out of the queue.</summary>
    /// <param name="tickCount">COM's <c>dwTickCount</c>: milliseconds the call has waited.</param>
    public void OnMessagePending(int tickCount)
    {
        Record(tickCount);
        var window = Window;
        if (window != 0 && PeekMessage(out _, window, Message, Message, PmRemove))
        {
            Interlocked.Increment(ref _taken);
            Volatile.Write(ref _posted, 0);
        }
    }

    /// <summary><c>RetryRejectedCall</c>, on the STA thread: records the call.</summary>
    /// <param name="tickCount">COM's <c>dwTickCount</c>: milliseconds since the call began.</param>
    public void OnRetryRejected(int tickCount) => Record(tickCount);

    /// <summary>The window procedure took the message (the STA was not in a call).</summary>
    internal void OnWindowMessage() => Volatile.Write(ref _posted, 0);

    /// <summary>When the waiting call began, while it was last seen waiting under 2 s ago; else null (the call returned, or none was made).</summary>
    /// <returns>The call's start, or null.</returns>
    public DateTimeOffset? InComCallSince()
    {
        DateTimeOffset? start;
        DateTimeOffset? last;
        lock (_gate)
        {
            start = _callStart;
            last = _lastPending;
        }
        return last is { } seen && time.GetUtcNow() - seen < Fresh ? start : null;
    }

    private void Record(int tickCount)
    {
        var now = time.GetUtcNow();
        var start = now - TimeSpan.FromMilliseconds(Math.Max(0, tickCount));
        lock (_gate)
        {
            _callStart = start;
            _lastPending = now;
        }
    }
}
