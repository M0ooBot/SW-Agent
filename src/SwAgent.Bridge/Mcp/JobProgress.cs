using SwAgent.Bridge.Jobs;

namespace SwAgent.Bridge.Mcp;

/// <summary>Where a call's MCP progress goes: <c>notifications/progress</c> for the call's <c>_meta.progressToken</c>.</summary>
internal interface IProgressSink
{
    /// <summary>Sends one progress notification.</summary>
    /// <param name="progress">The counter (1, 2, 3, …).</param>
    /// <param name="message">The stage or the line.</param>
    /// <returns>A task that ends when it is sent.</returns>
    Task SendAsync(int progress, string message);
}

/// <summary>
/// MCP progress for one call that follows a job (SPEC/02 §10.6, DESIGN.md §10.2): from the moment the call starts
/// following it until it returns, one notification at each stage change (<c>queued</c>, <c>compiling</c>,
/// <c>opening-document</c>, <c>running</c>, <c>serialising</c>, <c>waiting-for-dialog</c>), one per worker
/// <c>progress</c> line, and one every <see cref="KeepAlive"/> while nothing else was sent (Claude Code drops a stdio call
/// after 30 minutes without a response or progress). The progress value is a counter; the message is the stage or the
/// line. Sent in order, one at a time; a client that has gone only loses its notifications.
/// </summary>
internal sealed class JobProgress : IAsyncDisposable
{
    /// <summary>The longest time between two notifications.</summary>
    public static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(15);

    private readonly Lock _gate = new();
    private readonly Job _job;
    private readonly IProgressSink _sink;
    private readonly TimeSpan _keepAlive;
    private readonly ITimer _timer;
    private readonly IDisposable _following;
    private Task _sending = Task.CompletedTask;
    private int _count;
    private bool _closed;

    /// <summary>Starts following the job: its current stage is sent at once.</summary>
    /// <param name="job">The job.</param>
    /// <param name="sink">Where the notifications go.</param>
    /// <param name="time">The clock (the keep-alive timer).</param>
    /// <param name="keepAlive">The keep-alive interval; <see cref="KeepAlive"/> when null.</param>
    public JobProgress(Job job, IProgressSink sink, TimeProvider time, TimeSpan? keepAlive = null)
    {
        _job = job ?? throw new ArgumentNullException(nameof(job));
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        ArgumentNullException.ThrowIfNull(time);
        _keepAlive = keepAlive ?? KeepAlive;
        _timer = time.CreateTimer(_ => Report(_job.ProgressText()), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _following = job.Observe(Report);
        if (!job.IsDone)
            Report(job.ProgressText());
    }

    /// <summary>Stops following: nothing is sent after the notifications already on their way (waited for, briefly).</summary>
    /// <returns>A task that ends when they are sent.</returns>
    public async ValueTask DisposeAsync()
    {
        Task sending;
        lock (_gate)
        {
            _closed = true;
            sending = _sending;
        }
        _following.Dispose();
        await _timer.DisposeAsync().ConfigureAwait(false);
        try
        {
            await sending.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // a client that does not read: its notifications are not waited for
        }
    }

    // May run under the scheduler's lock (a stage change): queues the send, never waits.
    private void Report(string message)
    {
        lock (_gate)
        {
            if (_closed)
                return;
            var progress = ++_count;
            _sending = _sending.ContinueWith(_ => SendAsync(progress, message), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
            _timer.Change(_keepAlive, _keepAlive); // the next keep-alive counts from this one
        }
    }

    private async Task SendAsync(int progress, string message)
    {
        try
        {
            await _sink.SendAsync(progress, message).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // A client that went away loses its progress; the call goes on.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }
}
