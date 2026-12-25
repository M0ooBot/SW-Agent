using System.Runtime.InteropServices;
using SwAgent.Host.Interop;

namespace SwAgent.Host.Sta;

/// <summary>
/// The OLE message filter on the worker's STA thread (SPEC/01 §5.2, DESIGN.md §7.1). When SolidWorks
/// rejects an outgoing call (<c>SERVERCALL_REJECTED</c>, or <c>SERVERCALL_RETRYLATER</c> while it is
/// busy or showing a dialog), <c>RetryRejectedCall</c> retries it with a growing delay until
/// <see cref="RetryWindow"/> has passed since the call started, then cancels it: the call then fails
/// with <c>RPC_E_CALL_REJECTED</c>, which the job reports as <c>sw_rejected</c>. Incoming calls are
/// accepted and pending messages get COM's default handling, after <c>MessagePending</c> has fed the
/// <see cref="Heartbeat"/> (SPEC/02 §4.2): it records the waiting call and takes the heartbeat's own
/// message out of the queue. <c>RetryRejectedCall</c> records the call too.
/// </summary>
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
internal sealed class ComMessageFilter : IOleMessageFilter
{
    /// <summary>How long a rejected call is retried by default: 10 s (DESIGN.md §7.1).</summary>
    public static readonly TimeSpan DefaultRetryWindow = TimeSpan.FromSeconds(10);

    /// <summary>The shortest delay COM accepts as "wait, then retry" (lower values retry at once).</summary>
    internal const int MinDelayMs = 100;

    /// <summary>The longest delay between two retries.</summary>
    internal const int MaxDelayMs = 1000;

    /// <summary>Returned to cancel the call.</summary>
    internal const int CancelCall = -1;

    private const int ServerCallIsHandled = 0;
    private const int PendingMsgWaitDefProcess = 2;

    private long _retries;
    private long _cancelled;

    /// <summary>Creates the filter.</summary>
    /// <param name="retryWindow">How long to retry a rejected call; <see cref="DefaultRetryWindow"/> when null.</param>
    /// <param name="heartbeat">The heartbeat signal the filter feeds; a new one on the system clock when null.</param>
    public ComMessageFilter(TimeSpan? retryWindow = null, HeartbeatSignal? heartbeat = null)
    {
        var window = retryWindow ?? DefaultRetryWindow;
        ArgumentOutOfRangeException.ThrowIfLessThan(window, TimeSpan.Zero, nameof(retryWindow));
        RetryWindow = window;
        Heartbeat = heartbeat ?? new HeartbeatSignal();
    }

    /// <summary>The heartbeat signal (SPEC/02 §4.2); its window is the STA thread's message-only window.</summary>
    public HeartbeatSignal Heartbeat { get; }

    /// <summary>How long a rejected call is retried before it is cancelled.</summary>
    public TimeSpan RetryWindow { get; }

    private TimeSpan? _brief;

    /// <summary>
    /// Shortens the retry window until disposed, for a call whose answer is not worth <see cref="RetryWindow"/> of waiting. On
    /// the filter's STA thread. It bounds only calls SolidWorks rejects, not one it accepted and is slow to answer.
    /// </summary>
    internal IDisposable Brief(TimeSpan window)
    {
        _brief = window;
        return new Restore(this);
    }

    private sealed class Restore(ComMessageFilter filter) : IDisposable
    {
        public void Dispose() => filter._brief = null;
    }

    /// <summary>How many times a rejected call has been retried since the filter was made.</summary>
    public long Retries => Interlocked.Read(ref _retries);

    /// <summary>How many rejected calls have been cancelled after the retry window.</summary>
    public long Cancelled => Interlocked.Read(ref _cancelled);

    /// <summary>
    /// The delay before the next retry of a call rejected <paramref name="elapsedMs"/> after it
    /// started, or <see cref="CancelCall"/> once the window is over. The delay grows with the time
    /// already spent (a quarter of it, from 100 ms up to 1 s) and never runs far past the window.
    /// </summary>
    /// <param name="elapsedMs">Milliseconds since the call started (COM's <c>dwTickCount</c>).</param>
    /// <param name="windowMs">The retry window in milliseconds.</param>
    /// <returns>The delay in milliseconds (at least 100), or -1 to cancel.</returns>
    internal static int RetryDelay(int elapsedMs, int windowMs)
    {
        if (elapsedMs < 0 || elapsedMs >= windowMs)
            return CancelCall;
        var delay = Math.Clamp(elapsedMs / 4, MinDelayMs, MaxDelayMs);
        return Math.Max(MinDelayMs, Math.Min(delay, windowMs - elapsedMs));
    }

    /// <inheritdoc/>
    public int HandleInComingCall(int callType, nint taskCaller, int tickCount, nint interfaceInfo) => ServerCallIsHandled;

    /// <inheritdoc/>
    public int RetryRejectedCall(nint taskCallee, int tickCount, int rejectType)
    {
        Heartbeat.OnRetryRejected(tickCount);
        var delay = RetryDelay(tickCount, (int)Math.Min(int.MaxValue, (_brief ?? RetryWindow).TotalMilliseconds));
        Interlocked.Increment(ref delay == CancelCall ? ref _cancelled : ref _retries);
        return delay;
    }

    /// <inheritdoc/>
    public int MessagePending(nint taskCallee, int tickCount, int pendingType)
    {
        Heartbeat.OnMessagePending(tickCount);
        return PendingMsgWaitDefProcess;
    }
}
