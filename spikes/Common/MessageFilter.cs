using System.Runtime.InteropServices;

namespace SwAgent.Spikes;

/// <summary>Counts of the filter's callbacks since the last <see cref="MessageFilter.TakeStats"/>.</summary>
public sealed record FilterStats(
    int MessagePending,
    int RetryRejectedCall,
    int RetryCancelled,
    int HandleInComingCall,
    int HeartbeatsConsumedInMessagePending,
    int MaxTickCountSeen);

/// <summary>
/// The OLE message filter the STA registers (SPEC/00 "Harness": logs every <c>RetryRejectedCall</c> and
/// <c>MessagePending</c> with timestamps). <c>RetryRejectedCall</c> retries a rejected call every 250 ms until
/// <see cref="RetryWindow"/> has passed since the call started, then cancels it (DESIGN.md §7.1 uses 10 s).
/// <c>MessagePending</c> lets COM do its default processing, after taking the STA's own heartbeat message out of the
/// queue (see <see cref="Sta"/>), so the next heartbeat can be posted.
/// Lines are rate-limited to <see cref="MaxLinesPerSecond"/> per kind per second; the rest are counted, and the count
/// is logged when the second rolls over, so a filter COM calls in a tight loop cannot flood the log.
/// </summary>
[ComVisible(true)]
public sealed class MessageFilter : IOleMessageFilter
{
    private const int SERVERCALL_ISHANDLED = 0;
    private const int PENDINGMSG_WAITDEFPROCESS = 2;
    private const int MaxLinesPerSecond = 20;

    private readonly JsonLog _log;
    private readonly object _gate = new();
    private int _messagePending, _retry, _cancelled, _incoming, _hbConsumed, _maxTick;
    private long _rateSecond = -1;
    private int _rateMp, _rateRetry, _suppressedMp, _suppressedRetry;

    public MessageFilter(JsonLog log, TimeSpan retryWindow)
    {
        _log = log;
        RetryWindow = retryWindow;
    }

    /// <summary>How long a rejected call is retried before it is cancelled (the call then throws
    /// RPC_E_CALL_REJECTED). Zero cancels at once, so a probe sees every rejection.</summary>
    public TimeSpan RetryWindow { get; set; }

    /// <summary>Called inside <c>MessagePending</c> on the STA thread; returns a description of the heartbeat
    /// message it removed from the queue, or null if there was none.</summary>
    internal Func<string?>? OnMessagePending { get; set; }

    public int HandleInComingCall(int dwCallType, IntPtr hTaskCaller, int dwTickCount, IntPtr lpInterfaceInfo)
    {
        Interlocked.Increment(ref _incoming);
        _log.Event("filter.handleInComingCall", new { callType = dwCallType, tickCount = dwTickCount });
        return SERVERCALL_ISHANDLED;
    }

    public int RetryRejectedCall(IntPtr hTaskCallee, int dwTickCount, int dwRejectType)
    {
        Interlocked.Increment(ref _retry);
        bool cancel = dwTickCount >= RetryWindow.TotalMilliseconds;
        if (cancel) Interlocked.Increment(ref _cancelled);
        NoteTick(dwTickCount);
        if (Admit(ref _rateRetry, ref _suppressedRetry))
        {
            _log.Event("filter.retryRejectedCall", new
            {
                tickCount = dwTickCount,
                rejectType = dwRejectType switch { 1 => "SERVERCALL_REJECTED", 2 => "SERVERCALL_RETRYLATER", _ => dwRejectType.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                decision = cancel ? "cancel" : "retry-in-250ms",
            });
        }
        return cancel ? -1 : 250;
    }

    public int MessagePending(IntPtr hTaskCallee, int dwTickCount, int dwPendingType)
    {
        Interlocked.Increment(ref _messagePending);
        NoteTick(dwTickCount);
        string? consumed = null;
        try { consumed = OnMessagePending?.Invoke(); }
        catch (Exception ex) { _log.Event("filter.messagePending.callbackFailed", new { error = ex.Message }); }
        if (consumed is not null) Interlocked.Increment(ref _hbConsumed);
        if (Admit(ref _rateMp, ref _suppressedMp) || consumed is not null)
        {
            _log.Event("filter.messagePending", new
            {
                tickCount = dwTickCount,
                pendingType = dwPendingType switch { 1 => "PENDINGTYPE_TOPLEVEL", 2 => "PENDINGTYPE_NESTED", _ => dwPendingType.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                heartbeat = consumed,
            });
        }
        return PENDINGMSG_WAITDEFPROCESS;
    }

    /// <summary>Returns the counts since the last call and starts counting again from zero.</summary>
    public FilterStats TakeStats()
    {
        lock (_gate) FlushSuppressedLocked();
        return new FilterStats(
            Interlocked.Exchange(ref _messagePending, 0),
            Interlocked.Exchange(ref _retry, 0),
            Interlocked.Exchange(ref _cancelled, 0),
            Interlocked.Exchange(ref _incoming, 0),
            Interlocked.Exchange(ref _hbConsumed, 0),
            Interlocked.Exchange(ref _maxTick, 0));
    }

    private void NoteTick(int tick)
    {
        int seen;
        do { seen = _maxTick; } while (tick > seen && Interlocked.CompareExchange(ref _maxTick, tick, seen) != seen);
    }

    /// <summary>True if this line may be logged in the current second.</summary>
    private bool Admit(ref int countThisSecond, ref int suppressed)
    {
        lock (_gate)
        {
            long second = Environment.TickCount64 / 1000;
            if (second != _rateSecond)
            {
                FlushSuppressedLocked();
                _rateSecond = second;
                _rateMp = 0;
                _rateRetry = 0;
            }
            if (++countThisSecond <= MaxLinesPerSecond) return true;
            suppressed++;
            return false;
        }
    }

    private void FlushSuppressedLocked()
    {
        if (_suppressedMp == 0 && _suppressedRetry == 0) return;
        _log.Event("filter.suppressed", new { messagePending = _suppressedMp, retryRejectedCall = _suppressedRetry, perSecondLimit = MaxLinesPerSecond });
        _suppressedMp = 0;
        _suppressedRetry = 0;
    }
}
