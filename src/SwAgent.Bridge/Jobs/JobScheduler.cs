using System.Globalization;
using SwAgent.Bridge.Tools;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;

namespace SwAgent.Bridge.Jobs;

/// <summary>The scheduler's timings (SPEC/01 §5.3); tests shorten them.</summary>
/// <param name="QueueWait">How long a call waits to reach the worker before <c>sw_busy</c>.</param>
/// <param name="Retention">How long finished jobs stay readable through <c>sw_change</c>.</param>
/// <param name="DeadlineCheck">How often the running job's deadlines are checked.</param>
internal sealed record SchedulerOptions(TimeSpan QueueWait, TimeSpan Retention, TimeSpan DeadlineCheck)
{
    /// <summary>The spec's values: 5 s, 1 hour, checked every 250 ms.</summary>
    public static SchedulerOptions Default { get; } = new(TimeSpan.FromSeconds(5), TimeSpan.FromHours(1), TimeSpan.FromMilliseconds(250));

    /// <summary>
    /// How long past a running observed read's own deadline a call queued behind it keeps waiting (SPEC/11 §6.1 item 6): the bridge's
    /// deadline stop and worker kill end the read within it, so a hung read never holds the queue for longer.
    /// </summary>
    public TimeSpan ObservedReadMargin { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>The scheduler's queue at one moment (for <c>sw_status</c>).</summary>
/// <param name="Running">The job the worker is running, if any.</param>
/// <param name="Waiting">The first queued jobs, in dispatch order.</param>
/// <param name="WaitingCount">How many jobs are queued in all.</param>
internal sealed record QueueView(Job? Running, IReadOnlyList<Job> Waiting, int WaitingCount);

/// <summary>
/// The job queue (SPEC/01 §5.3, DESIGN.md §4.1, §10.2): every SolidWorks-touching call is a
/// <see cref="Job"/>; one at a time goes to the worker, in arrival order. A call that cannot reach
/// the worker within <see cref="SchedulerOptions.QueueWait"/> ends <c>sw_busy {what, since}</c>, at
/// once when the worker cannot come back by itself (<c>left_open</c>, <c>start_failed</c>), and
/// <c>sw_modal_dialog {title, text}</c> at once while a SolidWorks dialog holds the running call or recovery
/// (SPEC/02 §5.1 rows 4 and 10), as does every call still queued when such a hold begins. The running job's deadlines are watched here (SPEC/02 §5.3): suspended while a
/// dialog holds its call, decided again after waiting up to 3 s for heartbeats when a kill falls due with a dialog
/// seen, and given 30 s of grace when a hold ends past a deadline; a deadline that passes is reported to the port,
/// which stops the worker (or, with the kill switched off, asks it to cancel). Finished jobs stay readable for an
/// hour. Jobs survive their session: nothing here is per connection. Thread-safe.
/// </summary>
internal sealed class JobScheduler : IDisposable
{
    /// <summary>How long a kill that fell due with a dialog seen waits for heartbeats before it is decided (SPEC/02 §5.3).</summary>
    public static readonly TimeSpan HeartbeatWait = TimeSpan.FromSeconds(3);

    private readonly Lock _gate = new();
    private readonly IWorkerPort _port;
    private readonly IBridgeLog _log;
    private readonly IPathSystem? _drives;
    private readonly ResultCut _cut;
    private readonly TimeProvider _time;
    private readonly SchedulerOptions _options;
    private readonly LinkedList<Job> _waiting = new();
    private readonly Dictionary<JobId, Job> _jobs = [];
    private readonly ITimer _deadlineTimer;
    private Job? _running;
    private int _finishing;
    private bool _disposed;

    internal UpdateAdmission? UpdateAdmission { get; set; }
    internal Func<Job, ToolResult?>? BeforeDispatch { get; set; }

    /// <summary>A scheduler over a worker port.</summary>
    /// <param name="port">The worker.</param>
    /// <param name="log">The bridge log.</param>
    /// <param name="drives">Mapped-drive answers for rendering paths for WSL callers; null treats every drive as fixed.</param>
    /// <param name="cut">The result cap, applied as it finishes to the result of each job a client reads (<see cref="JobResultReader"/>).</param>
    /// <param name="time">The clock.</param>
    /// <param name="options">The timings.</param>
    public JobScheduler(IWorkerPort port, IBridgeLog log, IPathSystem? drives, ResultCut cut, TimeProvider time, SchedulerOptions options)
    {
        _port = port ?? throw new ArgumentNullException(nameof(port));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _drives = drives;
        _cut = cut ?? throw new ArgumentNullException(nameof(cut));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _port.AvailabilityChanged += Pump;
        _port.PhaseReceived += OnPhase;
        _port.StageReceived += OnOwnedStage;
        _port.RunStarted += OnRunStarted;
        _port.ResultReceived += OnResult;
        _port.WorkerEnded += OnWorkerEnded;
        _port.ProgressReceived += OnProgress;
        _port.FindingReceived += OnFinding;
        _deadlineTimer = _time.CreateTimer(_ => CheckDeadline(), null, _options.DeadlineCheck, _options.DeadlineCheck);
    }

    /// <summary>Raised when a job is queued, dispatched or finished (for <c>status.json</c> and the recycle check), outside the lock.</summary>
    public event Action? Changed;

    public event Action<Job>? WorkerCompleted;

    internal event Action<WorkerEnd, Job?, bool>? WorkerLost;


    /// <summary>A finished hidden-document handoff that left the document read-only.</summary>
    public event Action<JobFinding>? ReadOnlyHandoff;

    /// <summary>Whether no job runs and none waits (SPEC/02 §8: a recycle waits for this).</summary>
    public bool IsIdle
    {
        get
        {
            lock (_gate)
                return _running is null && _waiting.Count == 0;
        }
    }

    internal bool HasExtensionWork(string extension)
    {
        lock (_gate)
            return Matches(_running) || _waiting.Any(Matches);

        bool Matches(Job? job) => job is not null && JobResults.Extension(job) is { } metadata &&
            metadata.GetProperty("id").GetString() == extension;
    }

    internal bool IsQuiescentForUpdate
    {
        get
        {
            lock (_gate)
                return _running is null && _waiting.Count == 0 && _finishing == 0;
        }
    }

    /// <summary>The job the worker is running, if any.</summary>
    public Job? Running
    {
        get
        {
            lock (_gate)
                return _running;
        }
    }

    /// <summary>The running job and up to <paramref name="limit"/> queued jobs in dispatch order.</summary>
    /// <param name="limit">The most queued jobs to return.</param>
    /// <returns>The view.</returns>
    public QueueView Queue(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        lock (_gate)
            return new(_running, [.. _waiting.Take(limit)], _waiting.Count);
    }

    /// <summary>
    /// Hands the bridge the whole result of a finished job it reads itself (<see cref="JobResultReader.Bridge"/>), once, and
    /// keeps in the job only the result within the cap, so no whole result is held for the retention hour. Over the cap, the
    /// whole result is then in the job's results file.
    /// </summary>
    /// <param name="job">The finished job.</param>
    /// <returns>The whole result; for a job a client reads, its result (already within the cap).</returns>
    /// <exception cref="InvalidOperationException">The job has not finished, or its whole result was already taken.</exception>
    public ToolResult TakeResult(Job job)
    {
        ArgumentNullException.ThrowIfNull(job);
        ToolResult whole;
        lock (_gate)
        {
            whole = job.Result ?? throw new InvalidOperationException($"Job {job.Id} has not finished.");
            if (job.Request.ResultReader != JobResultReader.Bridge)
                return whole;
            if (job.ResultTaken)
                throw new InvalidOperationException($"The whole result of job {job.Id} was already taken.");
            job.ResultTaken = true;
        }
        var bounded = _cut.Apply(whole, job.WholeResultName, job.Request.Caller); // may write the whole result: outside the lock
        lock (_gate)
            job.Keep(bounded);
        return whole;
    }

    /// <summary>Queues a job. It may finish at once (<c>sw_busy</c> when the worker cannot come back by itself).</summary>
    /// <param name="request">What to run.</param>
    /// <param name="beforeEnqueue">Optional durable registration required before the worker can receive this job.</param>
    /// <returns>The job.</returns>
    public Job Submit(JobRequest request, Action<Job>? beforeEnqueue = null) =>
        Submit(request, JobId.New(), null, beforeEnqueue);

    internal Job Submit(JobRequest request, JobId id, Action<ToolResult>? onCompleted, Action<Job>? beforeEnqueue = null,
        SlotId? completionReceiptSlot = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var admission = UpdateAdmission?.Enter();
        var now = _time.GetUtcNow();
        var job = new Job(id, request, now, onCompleted, completionReceiptSlot);
        // The change ledger can reject this job before it becomes visible to Pump.
        beforeEnqueue?.Invoke(job);
        ToolResult? refused = null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Prune(now);
            _jobs.Add(job.Id, job);
            var availability = _port.Availability;
            if (UpdateAdmission is not null && admission is null)
            {
                refused = ToolResult.Failure(ErrorCode.BridgeUnavailable, "SW-Agent is restarting to install an update.");
                job.Complete(refused, null, now);
            }
            else if (!availability.Ready && !availability.Waitable)
            {
                refused = Refusal(availability);
                job.BlockedBy = Blocker(job, now).Holder;
                job.Complete(refused, null, now);
            }
            else
            {
                _waiting.AddLast(job);
                _log.Event("job.queued", $"{job.Id} {request.Tool} session={request.SessionId}");
            }
        }
        if (refused is not null)
        {
            RaiseChanged();
            return job;
        }

        StartQueueWait(job);
        Pump();
        RaiseChanged();
        return job;
    }

    /// <summary>A job by id, while it is running, queued or finished less than an hour ago.</summary>
    /// <param name="id">The job id.</param>
    /// <returns>The job, or null.</returns>
    public Job? Find(JobId id)
    {
        lock (_gate)
        {
            Prune(_time.GetUtcNow());
            return _jobs.GetValueOrDefault(id);
        }
    }

    /// <summary><c>sw_cancel(id)</c>: only the owning session; a queued job ends at once, a running one is asked to stop.</summary>
    /// <param name="id">The job.</param>
    /// <param name="sessionId">The calling session.</param>
    /// <returns>The answer.</returns>
    public ToolResult Cancel(JobId id, string sessionId) => Cancel(id, sessionId, isService: false);

    // Only ClientJobLedger calls this after checking the durable owner.
    internal ToolResult CancelService(JobId id) => Cancel(id, null, isService: true);

    private ToolResult Cancel(JobId id, string? sessionId, bool isService)
    {
        Job? job;
        var sendCancel = false;
        var removed = false;
        lock (_gate)
        {
            Prune(_time.GetUtcNow());
            job = _jobs.GetValueOrDefault(id);
            if (job is null)
                return ToolResult.Failure(ErrorCode.NotFound, $"No call has the id {id}: it never existed, or finished more than an hour ago.");
            if (isService ? job.Request.Service is null :
                job.Request.Service is { SessionOwned: false } ||
                !string.Equals(job.Request.SessionId, sessionId, StringComparison.Ordinal))
                return ToolResult.Failure(ErrorCode.NotOwner, $"Call {id} belongs to another session; only the session that started it can cancel it.");
            if (job.IsDone)
                return ToolResult.Success($"Call {id} had already finished; nothing to cancel.", ("id", id.Value), ("stage", job.Stage.ToWire()));
            job.CancelReason = CancelReason.Owner;
            if (_waiting.Remove(job))
            {
                job.Complete(ToolResult.Failure(ErrorCode.Cancelled, "The call was cancelled before it reached the worker."), null, _time.GetUtcNow());
                removed = true;
            }
            else
            {
                sendCancel = ReferenceEquals(_running, job);
            }
        }
        _log.Event("job.cancel", $"{id} by {job.Request.Service?.ClientName ?? sessionId}: {(removed ? "removed from the queue" : sendCancel ? "sent to the worker" : "not running")}");
        if (removed)
        {
            RaiseChanged();
            return ToolResult.Success($"Call {id} was cancelled before it started.", ("id", id.Value));
        }
        if (sendCancel)
            _ = _port.CancelAsync(id);
        if (isService)
            return ToolResult.Success($"Cancellation requested for service job {id}. Poll its receipt for the final outcome.", ("id", id.Value));
        var summary = job.Request.Kind == JobKind.Snippet
            ? $"Cancellation requested for call {id}. Poll sw_change for the final result."
            : $"Cancel sent to call {id}; it ends with cancelled as soon as it stops (poll sw_change).";
        return ToolResult.Success(summary, ("id", id.Value));
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }
        _deadlineTimer.Dispose();
        _port.AvailabilityChanged -= Pump;
        _port.PhaseReceived -= OnPhase;
        _port.StageReceived -= OnOwnedStage;
        _port.RunStarted -= OnRunStarted;
        _port.ResultReceived -= OnResult;
        _port.WorkerEnded -= OnWorkerEnded;
        _port.ProgressReceived -= OnProgress;
        _port.FindingReceived -= OnFinding;
    }

    // What a call gets when the slot cannot take it: sw_modal_dialog while a dialog holds a call or recovery, else sw_busy.
    private static ToolResult Refusal(WorkerAvailability availability) =>
        availability.Dialog is { } dialog ? JobResults.ModalDialog(dialog, availability.DialogHoldsRecovery, availability.DialogHoldsStart) : Busy(availability.What, availability.Since);

    private static ToolResult Busy(string what, DateTimeOffset since) =>
        ToolResult.Failure(ErrorCode.SwBusy, $"SW-Agent cannot take SolidWorks calls now: {what}. Wait and retry; knowledge tools still answer.",
            [("what", what), ("since", since.ToString("O", CultureInfo.InvariantCulture))]);

    private void Pump()
    {
        if (RefuseWaitingForDialog())
            RaiseChanged();
        Job? next;
        lock (_gate)
        {
            if (_disposed || _running is not null || _waiting.Count == 0 || !_port.Availability.Ready)
                return;
            next = _waiting.First!.Value;
            _waiting.RemoveFirst();
            _running = next;
            next.MarkDispatched(_time.GetUtcNow());
        }
        _log.Event("job.dispatched", $"{next.Id} {next.Request.Tool} queueWait={next.QueueWait.TotalMilliseconds:0}ms");
        RaiseChanged();
        _ = SendAsync(next);
    }

    // SPEC/02 §5.1 rows 4 and 10: once a dialog holds the running call or recovery, no queued call can be answered within
    // its 5 s, so each is answered sw_modal_dialog at once, as a new call is. True when any was.
    private bool RefuseWaitingForDialog()
    {
        List<Job> refused = [];
        lock (_gate)
        {
            if (_disposed || _waiting.Count == 0 || _port.Availability is not { Dialog: not null } held)
                return false;
            var now = _time.GetUtcNow();
            foreach (var job in _waiting)
            {
                job.BlockedBy = Blocker(job, now).Holder;
                job.Complete(Refusal(held), null, now);
                refused.Add(job);
            }
            _waiting.Clear();
        }
        foreach (var job in refused)
            _log.Event("job.modalDialog", $"{job.Id} {job.Request.Tool}: queued when a SolidWorks dialog began to hold the slot; answered sw_modal_dialog");
        return true;
    }

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke();
        }
#pragma warning disable CA1031 // A listener must not break the queue.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _log.Event("job.listenerFailed", $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task SendAsync(Job job)
    {
        if (BeforeDispatch?.Invoke(job) is { } refusal)
        {
            lock (_gate)
            {
                if (!ReferenceEquals(_running, job) || job.IsDone)
                    return;
                _running = null;
                job.Complete(JobResults.WithExtension(job, refusal), null, _time.GetUtcNow());
            }
            RaiseChanged();
            await Task.Yield(); // A run of queued refusals must not recurse through Pump synchronously.
            Pump();
            return;
        }
        if (await _port.TrySendAsync(job.ToRunMessage(), job.MarkSendAttempted, job.Request.StopMode).ConfigureAwait(false))
        {
            // A cancel made after this job left the queue but before the port took it found no job to cancel there, so
            // ask again now the run is out. The worker takes a second cancel of the same job as nothing new.
            bool cancelled;
            lock (_gate)
                cancelled = ReferenceEquals(_running, job) && !job.IsDone && job.CancelReason == CancelReason.Owner;
            if (cancelled)
                await _port.CancelAsync(job.Id).ConfigureAwait(false);
            return;
        }
        var requeued = false;
        lock (_gate)
        {
            if (!ReferenceEquals(_running, job) || job.IsDone)
                return;
            _running = null;
            if (job.SendAttempted)
                job.Complete(ToolResult.Failure(ErrorCode.SwLost,
                    "The worker connection was lost while sending the job. Its execution could not be confirmed."), null, _time.GetUtcNow());
            else if (job.CancelReason == CancelReason.Owner)
                job.Complete(ToolResult.Failure(ErrorCode.Cancelled, "The call was cancelled before it reached the worker."), null, _time.GetUtcNow());
            else
            {
                job.MarkRequeued();
                _waiting.AddFirst(job);
                requeued = true;
            }
        }
        RaiseChanged();
        if (!requeued)
        {
            Pump();
            return;
        }
        _log.Event("job.requeued", $"{job.Id}: the worker could not take it");
        StartQueueWait(job); // dispatched again when the worker is ready (AvailabilityChanged)
    }

    // The wait ends at the job's first change (dispatched or finished) or when it expires.
    private void StartQueueWait(Job job)
    {
        var changed = job.ChangedAsync();
        var timer = _time.CreateTimer(_ => QueueWaitExpired(job), null, _options.QueueWait, Timeout.InfiniteTimeSpan);
        _ = changed.ContinueWith(_ => timer.Dispose(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void QueueWaitExpired(Job job)
    {
        bool dispatchNow;
        lock (_gate)
        {
            if (!_waiting.Contains(job))
                return;
            var now = _time.GetUtcNow();
            // The running job just came off the worker (OnResult clears _running before it shapes the result and pumps): nothing
            // holds this job any more, so it goes now instead of answering sw_busy in that window.
            dispatchNow = !_disposed && _running is null && _finishing > 0 && ReferenceEquals(_waiting.First?.Value, job) && _port.Availability.Ready;
            if (!dispatchNow && _running is { RunsObserved: true, IsDone: false, DispatchedAt: { } dispatched } observed &&
                _port.Availability is not { Dialog: not null } &&
                now < dispatched + TimeSpan.FromMilliseconds(observed.Request.Deadlines.ComputeMs) + _options.ObservedReadMargin)
            {
                // SPEC/11 §6.1 item 6: an observed read blocks no write. What queues behind it waits for it to end, at most until the
                // read's own deadline plus a margin, instead of answering sw_busy.
                _log.Event("job.waitsForObservedRead", $"{job.Id} {job.Request.Tool}: queued behind observed read {observed.Id}");
                StartQueueWait(job);
                return;
            }
            if (!dispatchNow)
            {
                var (what, since, holder) = Blocker(job, now);
                _waiting.Remove(job);
                var busy = _port.Availability is { Dialog: not null } held ? Refusal(held) : Busy(what, since);
                job.BlockedBy = holder;
                job.Complete(busy, null, now);
            }
        }
        if (dispatchNow)
        {
            Pump();
            return;
        }
        _log.Event("job.busy", $"{job.Id} {job.Request.Tool}: not dispatched within {_options.QueueWait.TotalSeconds:0.#} s");
        RaiseChanged();
    }

    // Holds _gate. What keeps the job (still queued, or new) from the worker: the running job, the job queued ahead of it,
    // or the worker's state (issue #2: a refusal names what it waited behind).
    private (string What, DateTimeOffset Since, QueueHolder Holder) Blocker(Job job, DateTimeOffset now)
    {
        if (_running is { } running)
            return ($"another call is running ({running.Request.Tool}, {running.Id}, stage {running.Stage.ToWire()})",
                running.DispatchedAt ?? running.CreatedAt, QueueHolder.ForJob(running, now));
        var availability = _port.Availability;
        if (!availability.Ready)
            return (availability.What, availability.Since, QueueHolder.ForWorker(availability.What, availability.Since, now));
        if (_waiting.First?.Value is { } ahead && !ReferenceEquals(ahead, job))
            return ("a call queued ahead of this one had not reached the worker", now, QueueHolder.ForJob(ahead, now));
        const string idle = "the worker had not taken the next call yet";
        return (idle, now, QueueHolder.ForWorker(idle, now, now));
    }

    private void OnPhase(PhaseMessage message)
    {
        bool changed;
        lock (_gate)
        {
            changed = _running is { } job && job.Id == message.JobId && !job.IsDone;
            if (changed)
            {
                var running = _running!;
                var now = _time.GetUtcNow();
                if (message.Observed && running.Request.Kind == JobKind.Snippet)
                    running.MarkObserved();
                running.EnterPhase(message.Phase, now, message.CallbackError);
            }
        }
        if (changed)
            RaiseChanged();
        else
            _log.Event("job.strayPhase", $"{message.JobId} {message.Phase}: not the running job");
    }

    private void OnOwnedStage(StageMessage message)
    {
        JobClockMessage? clock = null;
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            if (!_disposed && _running is { } job && job.Id == message.JobId && job.TryEnterOwnedStage(message, now))
                clock = job.ClockSnapshot(now);
        }

        if (clock is not null)
        {
            _port.UpdateJobClock(clock);
            RaiseChanged();
        }
        else
            _log.Event("job.stageRefused", $"{message.JobId} {message.Stage} #{message.Seq}: stage start refused");
    }

    private void OnRunStarted(RunStartedMessage message)
    {
        lock (_gate)
            if (_running is { } job && job.Id == message.JobId)
                job.ConfirmDispatch();
    }

    private void OnProgress(ProgressMessage message)
    {
        lock (_gate)
        {
            if (_running is { } job && job.Id == message.JobId && !job.IsDone)
                job.AddProgressLine(message.Line);
        }
    }

    private void OnFinding(FindingMessage message)
    {
        lock (_gate)
        {
            if (_running is { Request.Kind: JobKind.Snippet } job && job.Id == message.JobId && !job.IsDone)
                job.AddFinding(message.Finding);
        }
    }

    private void OnResult(ResultMessage message)
    {
        Job job;
        lock (_gate)
        {
            if (_running is not { } running || running.Id != message.JobId || running.IsDone)
            {
                _log.Event("job.strayResult", $"{message.JobId}: not the running job");
                return;
            }
            job = running;
            var now = _time.GetUtcNow();
            job.MarkWorkerFinished(now, message);
            var expired = job.IsPastDeadline(now, out var deadline);
            if (message.Ok && job.Request.Kind == JobKind.Snippet && (job.DeadlinePassed || expired))
            {
                job.DeadlineWhat ??= deadline;
                message = ResultMessage.Failure(job.Id,
                    new JobError(ErrorCode.Timeout, job.DeadlineWhat ?? "The snippet ran past its deadline."),
                    message.Timing) with { Findings = message.Findings };
            }
            _running = null; // off the worker: the next job can go while this result is shaped
            _finishing++;
        }

        try
        {
            // The cap may write the whole result to a file: outside the lock. A result the bridge reads itself stays whole.
            var result = JobResults.FromWorker(job, message, _drives, _port.NotRunningReason);
            if (job.Request.ResultReader == JobResultReader.Client)
                result = _cut.Apply(result, job.WholeResultName, job.Request.Caller);
            lock (_gate)
                job.Complete(result, message.Timing, _time.GetUtcNow());
            _log.Event("job.done", $"{job.Id} {job.Request.Tool} ok={message.Ok}{(message.Ok ? "" : " " + message.Error!.Code.ToWire())} total={message.Timing.TotalMs}ms");
            Pump();
            RaiseChanged();
            AnnounceReadOnlyHandoffs((message.Findings ?? []).Concat(job.Findings));
            WorkerCompleted?.Invoke(job);
        }
        finally
        {
            lock (_gate)
                _finishing--;
        }
    }

    private void OnWorkerEnded(WorkerEnd end)
    {
        Job? job;
        bool executing;
        lock (_gate)
        {
            job = _running;
            executing = end.Kind == WorkerEndKind.DeadlineKill
                ? job?.ExtensionDeadlineCharge == true
                : job is { Stage: JobStage.Acting, IsHeld: false };
            _running = null;
            if (job is not null && !job.IsDone)
            {
                job.EndedWorker = end;
                if (job.IsVerifying)
                    job.AddFinding(new("comparisonInterrupted", "(session)", "The worker ended before confirming verification."));
                job.Complete(JobResults.WithFindings(JobResults.WithExtension(job, JobResults.FromWorkerEnd(job, end)), job.Findings,
                    job.Request.Caller, _drives), null, _time.GetUtcNow());
            }
            else
            {
                job = null;
            }
        }
        WorkerLost?.Invoke(end, job, executing);
        if (job is null)
            return;
        RaiseChanged();
        AnnounceReadOnlyHandoffs(job.Findings);
        _log.Event("job.workerEnded", $"{job.Id} {job.Request.Tool}: {end.Kind} exit={end.ExitCode?.ToString("X8", CultureInfo.InvariantCulture) ?? "-"} {end.Reason}");
    }

    private void AnnounceReadOnlyHandoffs(IEnumerable<JobFinding> findings)
    {
        if (ReadOnlyHandoff is not { } listener)
            return;
        foreach (var finding in findings.Where(finding => finding.Kind == "leftReadOnly")
            .DistinctBy(finding => finding.Path, StringComparer.OrdinalIgnoreCase))
        {
            try { listener(finding); }
#pragma warning disable CA1031 // A desktop listener cannot alter a finished job.
            catch (Exception ex) { _log.Event("job.handoffNoticeFailed", ex.Message); }
#pragma warning restore CA1031
        }
    }

    private int _checkingDeadline;

    // SPEC/02 §5.3, on each check: held suspends the deadline (the time held is added to the current phase's); a hold
    // that ends past a deadline gives 30 s of grace; a kill that falls due while a dialog is seen but the call is not held
    // waits up to 3 s for heartbeats (a call that entered the dialog just before its deadline is held, not killed), then
    // is decided; a dialog that holds no call suspends nothing.
    private void CheckDeadline()
    {
        // Timer callbacks may overlap. An old watchdog reading must not supersede a new
        // dialog state or publish an older clock sample with a newer revision.
        if (Interlocked.Exchange(ref _checkingDeadline, 1) != 0)
            return;
        try
        {
            CheckDeadlineCore();
        }
        finally
        {
            Volatile.Write(ref _checkingDeadline, 0);
        }
    }

    private void CheckDeadlineCore()
    {
        Job? job;
        lock (_gate)
        {
            job = _running;
            if (_disposed || job is null || job.IsDone || (job.DeadlinePassed && !job.Request.Deadlines.FollowBridgeClock))
                return;
        }
        var hold = _port.HoldOf(job.Id); // outside this lock: the port has its own
        var now = _time.GetUtcNow();
        string? what = null;
        string? held = null;
        TimeSpan? ended = null;
        var waits = false;
        var kill = false;
        JobClockMessage? clock = null;
        lock (_gate)
        {
            if (!ReferenceEquals(_running, job) || job.IsDone)
                return;
            if (job.DeadlinePassed)
            {
                if (!job.Request.Deadlines.FollowBridgeClock)
                    return;
            }
            else if (hold is { Held: true, Dialog: { } dialog })
            {
                if (!job.IsHeld)
                {
                    job.HoldBegin(now, dialog);
                    held = dialog.Title;
                }
                else
                {
                    job.UpdateHeldDialog(dialog);
                }
            }
            else
            {
                if (job.IsHeld)
                    ended = job.HoldEnd(now);
                if (job.IsPastDeadline(now, out what) && !(job.GraceUntil is { } grace && now < grace))
                {
                    if (hold.DialogSeen && (job.DecideBy ??= now + HeartbeatWait) is var decideBy && now < decideBy)
                    {
                        waits = decideBy - now == HeartbeatWait; // logged once, when the wait starts
                    }
                    else
                    {
                        kill = true;
                        job.DeadlinePassed = true;
                        job.ExtensionDeadlineCharge = job.Stage == JobStage.Acting && !hold.DialogSeen &&
                            _port.Availability.What is not ("user_busy" or "user busy");
                        job.DeadlineWhat = what;
                        if (job.CancelReason == CancelReason.None)
                            job.CancelReason = CancelReason.Deadline;
                    }
                }
            }
            if (job.Request.Deadlines.FollowBridgeClock && job.DispatchedAt is not null)
                clock = job.ClockSnapshot(now);
        }
        if (clock is not null)
            _port.UpdateJobClock(clock);
        if (held is not null)
            _log.Event("job.heldByDialog", $"{job.Id} {job.Request.Tool}: SolidWorks shows “{held}”; the deadline is suspended while it holds the call");
        if (ended is { } duration)
        {
            _log.Event("job.holdEnded", string.Create(CultureInfo.InvariantCulture, $"{job.Id} {job.Request.Tool}: held {duration.TotalSeconds:0.#} s")
                + (job.GraceUntil is { } until && until > now ? string.Create(CultureInfo.InvariantCulture, $"; past its deadline: {Job.HoldGrace.TotalSeconds:0} s of grace") : ""));
        }
        if (held is not null || ended is not null)
            RaiseChanged();
        if (waits)
            _log.Event("job.deadlineWaitsForHeartbeat", string.Create(CultureInfo.InvariantCulture, $"{job.Id} {job.Request.Tool}: {what}, with a SolidWorks dialog up; decided within {HeartbeatWait.TotalSeconds:0} s"));
        if (!kill)
            return;
        _log.Event("job.deadline", $"{job.Id} {job.Request.Tool}: {what}");
        _port.DeadlinePassed(job.Id, what!);
    }

    // Holds _gate.
    private void Prune(DateTimeOffset now)
    {
        List<JobId>? old = null;
        foreach (var (id, job) in _jobs)
        {
            if (job.FinishedAt is { } finished && now - finished > _options.Retention)
                (old ??= []).Add(id);
        }
        foreach (var id in old ?? [])
            _jobs.Remove(id);
    }
}
