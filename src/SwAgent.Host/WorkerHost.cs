using System.Threading.Channels;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Processes;
using SwAgent.Core.Ipc;
using SwAgent.Core.Journal;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using SwAgent.Host.Journal;
using SwAgent.Host.Logging;
using SwAgent.Host.Query;
using SwAgent.Host.Sta;
using SwAgent.Win32.Windows;

namespace SwAgent.Host;

/// <summary>What the worker is made of; the program builds the real ones, tests their own.</summary>
/// <param name="Sta">The STA thread.</param>
/// <param name="Connection">The SolidWorks connection.</param>
/// <param name="States">The attached instance's journal and leftovers.</param>
/// <param name="Tools">The tools by name.</param>
/// <param name="Log">The worker log.</param>
/// <param name="Time">The clock.</param>
/// <param name="DataRoot">The data root.</param>
/// <param name="KitVersion">The Kit version reported in <c>ready</c>.</param>
/// <param name="TestDelayOpen">Debug builds, <c>--test-delay-open</c>.</param>
internal sealed record WorkerServices(
    StaRunner Sta,
    SolidWorksConnection Connection,
    InstanceStateProvider States,
    IReadOnlyDictionary<string, IToolHandler> Tools,
    IWorkerLog Log,
    TimeProvider Time,
    Core.DataRoot DataRoot,
    string KitVersion,
    TimeSpan TestDelayOpen = default)
{
    /// <summary>How often the connection looks for SolidWorks while it has none.</summary>
    public TimeSpan PollInterval { get; init; } = SolidWorksConnection.DefaultPollInterval;

    /// <summary>How often status is sent while idle (SPEC/01 §5.1: at most every 5 s; while not attached it carries only the recycle inputs, SPEC/02 §8).</summary>
    public TimeSpan StatusInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>The Debug acceptance hold before model work, outside the visibility mutex.</summary>
    public TimeSpan TestDelayWork { get; init; }

    /// <summary>How long shutdown waits for the job in flight to end after cancelling it.</summary>
    public TimeSpan ShutdownJobWait { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The bridge started this worker with <c>--recovering</c>: its predecessor was killed or crashed
    /// while running a job or a replay (SPEC/01 §5.4).
    /// </summary>
    public bool Recovering { get; init; }

    /// <summary>The SolidWorks the predecessor was attached to (<c>--recovering-instance</c>), when the bridge knows it.</summary>
    public (int Pid, DateTimeOffset Start)? RecoveringInstance { get; init; }

    /// <summary>The only SolidWorks process id the worker attaches to (<c>--sw-pid</c>, Debug builds), or null.</summary>
    public int? PinnedPid { get; init; }

    /// <summary>Whether a process with that id and start time runs (null: cannot tell).</summary>
    public Func<int, DateTimeOffset, bool?> IsRunning { get; init; } = ProcessIdentity.IsRunning;

    /// <summary>The bounds of recovery: 30 minutes of waiting, 60 s of replay.</summary>
    public RecoveryLimits RecoveryLimits { get; init; } = new();

    /// <summary>Sees SolidWorks' dialogs through Win32 (replay holds while one is up).</summary>
    public IDialogDetector Dialogs { get; init; } = new Win32DialogDetector();

    /// <summary>Replays an attached instance's journal entries; null builds the real one over <see cref="States"/>.</summary>
    public IJournalReplayer? Replayer { get; init; }

    /// <summary>The process ids in SolidWorks' Running Object Table monikers, read without binding (STA thread).</summary>
    public Func<IReadOnlyList<int>> SolidWorksPids { get; init; } = () => [.. RunningObjectTable.SolidWorksEntries().Select(e => e.Pid)];

    /// <summary>A process's start time, or null when it is gone or unreadable.</summary>
    public Func<int, DateTimeOffset?> StartTimeOf { get; init; } = SolidWorksFinder.StartTimeOf;

    /// <summary>How long the exit waits for the last messages to be written.</summary>
    public TimeSpan FlushWait { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The compiled-query cache <c>sw_query</c> compiles through, made once at worker start; its
    /// compiler is warmed (the compile server started) before <c>ready</c>. Without one, queries are
    /// refused.
    /// </summary>
    public QueryCache? Queries { get; init; }

    /// <summary>
    /// How long the start waits for the query compiler's warm-up before sending <c>ready</c> anyway
    /// (the warm-up goes on; the first query then waits for it).
    /// </summary>
    public TimeSpan WarmWait { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The unique pipe generation supplied by the bridge at worker launch.</summary>
    public string? WorkerGeneration { get; init; }

    /// <summary>Only executable, independently gated write capabilities are announced.</summary>
    public IReadOnlyList<string>? WriteCapabilities { get; init; }

    /// <summary>The instance slot the worker serves (<c>--slot</c>, SPEC/02 §4.1).</summary>
    public SlotId Slot { get; init; } = SlotId.User;

    /// <summary>The slot's instance choice: the command line's at start, then each <c>selection</c> message's (SPEC/02 §9).</summary>
    public SelectionState Selection { get; init; } = new();

    /// <summary>What the attach last read of each SolidWorks it bound, for the instances scan.</summary>
    public ProbeFacts Probes { get; init; } = new();

    /// <summary>Where the instances scan reads its facts (SPEC/02 §9.1); null runs no scan (tests).</summary>
    public InstanceScanSources? Scan { get; init; }

    /// <summary>How often the instances scan runs.</summary>
    public TimeSpan ScanInterval { get; init; } = InstanceScanner.DefaultInterval;

    /// <summary>How often a heartbeat is sent while a job runs (SPEC/02 §4.2).</summary>
    public TimeSpan HeartbeatInterval { get; init; } = JobHeartbeat.DefaultInterval;

    /// <summary>
    /// Debug builds: the worker serves test jobs (<c>run {kind: "test"}</c>, SPEC/02 §7.3) and takes an
    /// allow list in a <c>selection</c> (SPEC/02 §2). A Release worker refuses both.
    /// </summary>
    public bool TestFeaturesAllowed { get; init; }

    /// <summary>Reads what the attached SolidWorks shows (on the STA thread); null reads it through COM (tests read a stand-in).</summary>
    public Func<AttachedInstance, StatusMessage>? ReadStatus { get; init; }

    /// <summary>The worker's private bytes, read fresh (SPEC/02 §8's recycle input).</summary>
    public Func<long> PrivateBytes { get; init; } = ProcessPrivateBytes;

    private static long ProcessPrivateBytes()
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        return self.PrivateMemorySize64;
    }
}

/// <summary>
/// The worker side of the private pipe (SPEC/01 §5.1, DESIGN.md §4.1): attaches, sends
/// <c>ready</c>, then runs one job at a time from <c>run</c>, sets a job's cancellation on
/// <c>cancel</c>, sends <c>state</c> on every connection change and <c>status</c> after every job
/// and every 5 s while idle (while not attached, only the recycle inputs), and on <c>shutdown</c> (or the pipe closing) cancels the
/// job in flight, releases SolidWorks and ends. Every message goes out through one queue, so frames
/// never interleave and no thread blocks on the pipe.
/// </summary>
/// <remarks>
/// The pipe is read from the start. Before <c>ready</c> the worker attaches and, when it is recovering
/// or its SolidWorks has journal entries, waits and replays them, reporting the <c>recovery</c> stages
/// (<see cref="WorkerRecovery"/>; SPEC/01 §5.4, §6); a shutdown or a closed pipe meanwhile ends that.
/// Entries of a SolidWorks attached later are replayed by the same rules, the stages reported again.
/// </remarks>
internal sealed class WorkerHost
{
    private readonly WorkerServices _services;
    private readonly IJournalReplayer _replayer;
    private readonly WriteBoundaryBroker _writeBoundaries;
    private readonly Channel<IpcMessage> _outbox = Channel.CreateUnbounded<IpcMessage>(new UnboundedChannelOptions { SingleReader = true });
    private readonly object _gate = new();
    private bool _ready;
    private ActiveJob? _active;
    private int _extensionJobsStarted;
    private Task _laterRecovery = Task.CompletedTask;
    private CancellationToken _stopping;
    private JobHeartbeat? _heartbeat;
    private readonly List<long> _selectionsPending = []; // the seqs of the selections not yet answered, in order
    private bool _selectionApplying;
    private Task _selectionApply = Task.CompletedTask;
    private TaskCompletionSource _selectionDecided = Decided();
    private bool _selectionPastReplay;
    private TaskCompletionSource _selectionRest = Decided();
    private InstanceSelection _appliedSelection = InstanceSelection.None;

    /// <summary>Creates the worker side of the pipe.</summary>
    /// <param name="services">What the worker is made of.</param>
    public WorkerHost(WorkerServices services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _services = services;
        _writeBoundaries = new();
        _replayer = services.Replayer ?? new JournalReplayer<ModelDoc2>(
            services.States, i => new SldWorksHiddenDocHost((ISldWorks)i.App, i.Pid, i.Started), services.Log, services.Time, settingsFor: i => new SldWorksSettings((ISldWorks)i.App));
    }

    /// <summary>Serves the bridge on <paramref name="pipe"/> until shutdown or the pipe closes.</summary>
    /// <param name="pipe">The connected pipe.</param>
    /// <param name="cancellationToken">Stops the worker as a shutdown would.</param>
    /// <returns>The exit code.</returns>
    public async Task<int> RunAsync(Stream pipe, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        var log = _services.Log;
        await using var channel = new FramedChannel(pipe, leaveOpen: true);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var writer = WriteLoopAsync(channel, stop);

        _stopping = stop.Token;
        using var heartbeat = new JobHeartbeat(_services.Sta.Filter.Heartbeat, Post, _services.Time, _services.HeartbeatInterval);
        _heartbeat = heartbeat;
        _appliedSelection = _services.Selection.Current;
        using var scanner = _services.Scan is { } sources
            ? new InstanceScanner(sources, _services.Selection, _services.Probes, Post, log, _services.Time, _services.ScanInterval)
            : null;
        log.Event("worker.selection", $"slot={_services.Slot} {_services.Selection.Current}");
        _services.Connection.StateChanged += OnStateChanged;
        try
        {
            // The pipe is read from the start: a shutdown, or a bridge that goes away, during the
            // start's recovery (a hold can last 30 minutes) ends it at once.
            var reading = ReadLoopAsync(channel, stop.Token);
            var warm = WarmQueriesAsync();
            var recovery = new WorkerRecovery(_services, _replayer, Post).RunAsync(_services.Recovering, _services.RecoveringInstance, stop.Token);
            if (await Task.WhenAny(recovery, reading).ConfigureAwait(false) == reading)
            {
                var early = await reading.ConfigureAwait(false);
                log.Event("worker.recoveryStopped", "shutdown was asked, or the pipe closed, before ready: recovery stops");
                await stop.CancelAsync().ConfigureAwait(false);
                await ObserveAsync(recovery, "recovery").ConfigureAwait(false);
                return await ExitAsync(writer, early).ConfigureAwait(false);
            }
            try
            {
                await recovery.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                // A message could not be written: the bridge is gone, and there is no one to be ready for.
                log.Event("worker.recoveryStopped", "the bridge went away before ready");
                await ObserveAsync(reading, "the pipe reader").ConfigureAwait(false);
                return await ExitAsync(writer, ExitCodes.Ok).ConfigureAwait(false);
            }
            await WaitForWarmAsync(warm).ConfigureAwait(false);
            SendReady();
            // After ready, which it must not delay: a plain read, or a worker restarted after a kill, gains nothing from it.
            var scripts = WarmScriptsAsync(warm, stop.Token);
            scanner?.Start();
            var attachLoop = _services.Connection.RunAttachLoopAsync(_services.PollInterval, stop.Token);
            var statusLoop = StatusLoopAsync(stop.Token);

            var exitCode = await reading.ConfigureAwait(false);

            await StopJobAsync().ConfigureAwait(false);
            await stop.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(attachLoop, statusLoop).ConfigureAwait(false);
            Task later, selecting;
            lock (_gate)
                (later, selecting) = (_laterRecovery, _selectionApply);
            await ObserveAsync(scripts, "the script warm-up").ConfigureAwait(false);
            await ObserveAsync(selecting, "a selection change").ConfigureAwait(false);
            await ObserveAsync(later, "a later replay").ConfigureAwait(false);
            await DetachAsync().ConfigureAwait(false);
            _outbox.Writer.TryComplete();
            await FlushAsync(writer).ConfigureAwait(false);
            log.Event("worker.exit", $"code={exitCode}");
            return exitCode;
        }
        finally
        {
            _services.Connection.StateChanged -= OnStateChanged;
            _outbox.Writer.TryComplete();
        }
    }

    private async Task<int> ExitAsync(Task writer, int exitCode)
    {
        await DetachAsync().ConfigureAwait(false);
        _outbox.Writer.TryComplete();
        await FlushAsync(writer).ConfigureAwait(false);
        _services.Log.Event("worker.exit", $"code={exitCode} (before ready)");
        return exitCode;
    }

    // Waits for a task the stopping worker cancelled; what it ended with is logged, never thrown.
    private async Task ObserveAsync(Task task, string what)
    {
        try
        {
            await task.WaitAsync(_services.ShutdownJobWait).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // cancelled with the worker
        }
#pragma warning disable CA1031 // The worker is stopping: a failure here is logged, and the exit goes on.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _services.Log.Event("worker.stopFailed", $"{what}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // SPEC/01 §8.2: the compile server is started and Roslyn warmed at worker start, off the STA
    // thread (Compile refuses an STA caller), so the first query meets DESIGN.md §13.1's 1 s target.
    // A failed warm-up is logged; tools still work and each query reports its own compile failure.
    private Task WarmQueriesAsync()
    {
        if (_services.Queries is not { } queries)
            return Task.CompletedTask;
        return Task.Run(() =>
        {
            try
            {
                var elapsed = queries.Compiler.Warm();
                _services.Log.Event("query.warm", $"the query compiler is warm ({elapsed.TotalMilliseconds:0} ms, compile server pid {queries.Compiler.Server.ServerProcessId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-"})");
            }
#pragma warning disable CA1031 // A broken compiler must not stop the worker: tools still run, and each query says why it cannot compile.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _services.Log.Event("query.warmFailed", $"{ex.GetType().Name}: {ex.Message}");
            }
        });
    }

    // The script and call-timing path (DESIGN.md §13.1), after the query warm-up, off the STA thread like it.
    // A stopping worker gives both waits up: shutdown detaches from SolidWorks after this task, inside the bridge's limit.
    private async Task WarmScriptsAsync(Task queryWarm, CancellationToken stop)
    {
        if (_services.Queries is not { } queries)
            return;
        await queryWarm.WaitAsync(stop).ConfigureAwait(false);
        await Task.Run(() =>
        {
            try
            {
                queries.Compiler.WarmScripts(stop);
                _services.Log.Event("script.warm", "the script compiler is warm");
            }
#pragma warning disable CA1031 // As for queries: each script then reports its own compile failure.
            catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
#pragma warning restore CA1031
            {
                _services.Log.Event("script.warmFailed", $"{ex.GetType().Name}: {ex.Message}");
            }
        }, stop).ConfigureAwait(false);
    }

    private async Task WaitForWarmAsync(Task warm)
    {
        try
        {
            await warm.WaitAsync(_services.WarmWait).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _services.Log.Event("query.warmSlow", $"not warm within {_services.WarmWait.TotalSeconds:0} s; ready is sent now and the warm-up goes on");
        }
    }

    private void SendReady()
    {
        lock (_gate)
        {
            // The state that names the instance goes first (SPEC/02 §4.1 as built), so the bridge's ready always comes
            // with the SolidWorks it is attached to: a ready, attached slot that does not say which one is never seen.
            var state = _services.Connection.Describe();
            if (state.State != ConnectionState.NoSolidWorks)
                Post(state);
            Post(new ReadyMessage(_services.KitVersion, state.State, _services.WriteCapabilities) { SupportsJobClock = true });
            _ready = true;

            // A selection that came before ready (the start already ranked and bound by it) is checked
            // now against what the start attached to; in the same lock, so none is missed.
            StartSelectionApplyLocked();
        }
        _services.Log.Event("worker.ready", $"kit={_services.KitVersion}");
    }

    private void OnStateChanged(StateMessage message)
    {
        try
        {
            lock (_gate)
            {
                if (_ready)
                    Post(message);
            }
            bool ready;
            lock (_gate)
                ready = _ready;
            // The start's own attach is recovery's (it replays with the dialog hold); a later one replays here.
            if (ready && message.State == ConnectionState.Attached && _services.Connection.Instance is { } instance && _services.Sta.IsCurrentThread)
                ReplayAtAttach(instance);
        }
#pragma warning disable CA1031 // A failure here (an unreadable journal folder) must not undo the attach; the next job meets it again.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _services.Log.Event("state.handlerFailed", $"{message.State}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // Whether a replay started at a later attach still owns SolidWorks (jobs are refused meanwhile).
    private bool ReplayRunning()
    {
        lock (_gate)
            return !_laterRecovery.IsCompleted;
    }

    /// <summary>
    /// A SolidWorks attached after the start (one that was not running then, a reattach, or the
    /// attach a recovery's 30 minutes ran out on) whose journal entries are still there: they are
    /// replayed with the start's own rules, the dialog hold and the bounds included, and the stages
    /// are reported, so the bridge sends no job meanwhile and leaves <c>left_open</c> when it ends
    /// <c>done</c> (SPEC/01 §5.4, §6). Called on the STA thread, inside the attach; the replay runs
    /// off it and queues its passes behind the attach.
    /// </summary>
    private void ReplayAtAttach(AttachedInstance instance)
    {
        if (!_replayer.HasEntries(instance))
            return;
        lock (_gate)
        {
            if (!_laterRecovery.IsCompleted)
            {
                _services.Log.Event("attach.replayRunning", $"SolidWorks PID {instance.Pid}: a replay is already running");
                return;
            }
            _laterRecovery = RecoverLaterAsync(instance, "attached after ready has journal entries");
        }
    }

    // A replay after ready, through recovery (the dialog hold, the bounds, the stages reported); never throws.
    private Task RecoverLaterAsync(AttachedInstance instance, string why)
    {
        var recovery = new WorkerRecovery(_services, _replayer, Post);
        return Task.Run(async () =>
        {
            try
            {
                await recovery.ReplayAttachedAsync(instance, why, _stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _services.Log.Event("recovery.stopped", $"SolidWorks PID {instance.Pid}: the worker is stopping");
            }
#pragma warning disable CA1031 // A replay that fails is logged; the entries stay for the next attach or read.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _services.Log.Event("recovery.failed", $"SolidWorks PID {instance.Pid}: {ex.GetType().Name}: {ex.Message}");
            }
        }, CancellationToken.None);
    }

    private async Task<int> ReadLoopAsync(FramedChannel channel, CancellationToken stop)
    {
        while (true)
        {
            IpcMessage? message;
            try
            {
                message = await channel.ReceiveAsync(stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return ExitCodes.Ok;
            }
            catch (IpcProtocolException ex)
            {
                _services.Log.Event("pipe.protocolError", ex.Message);
                return ExitCodes.ProtocolError;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or IpcChannelFaultedException)
            {
                _services.Log.Event("pipe.closed", $"{ex.GetType().Name}: {ex.Message}");
                return ExitCodes.Ok;
            }

            switch (message)
            {
                case null:
                    _services.Log.Event("pipe.closed", "the bridge closed the pipe");
                    return ExitCodes.Ok;
                case RunMessage run:
                    StartJob(run);
                    break;
                case CancelMessage cancel:
                    CancelJob(cancel.JobId);
                    break;
                case JobClockMessage clock:
                    lock (_gate)
                        _active?.Clock?.Apply(clock);
                    break;
                case HoldOffEndMessage release:
                    lock (_gate)
                    {
                        if (_active is { } current && current.Id == release.JobId)
                            current.ReleaseInput.Cancel();
                    }
                    break;
                case WriteBoundaryAck ack:
                    if (!_writeBoundaries.Receive(ack))
                        _services.Log.Event("write.boundaryIgnored", $"{ack.ChangeId} {ack.Next}");
                    break;
                case SelectionMessage selection:
                    OnSelection(selection);
                    break;
                case ShutdownMessage:
                    _services.Log.Event("worker.shutdown", "asked by the bridge");
                    return ExitCodes.Ok;
                default:
                    _services.Log.Event("pipe.protocolError", $"the bridge sent '{message.GetType().Name}', which only the worker sends");
                    return ExitCodes.ProtocolError;
            }
        }
    }

    private void StartJob(RunMessage run)
    {
        lock (_gate)
        {
            if (!_ready)
            {
                // The bridge sends jobs only after ready; the pipe is read before it to see a shutdown.
                _services.Log.Event("job.refused", $"{run.JobId}: the worker is not ready");
                Post(Skipped(run, ErrorCode.SwBusy, "The worker is not ready yet; jobs go to it after ready."));
                return;
            }
            if (!_laterRecovery.IsCompleted)
            {
                // The bridge stops sending jobs on the replay's first stage; this one crossed it.
                _services.Log.Event("job.refused", $"{run.JobId}: a replay is running");
                Post(Skipped(run, ErrorCode.SwBusy, JobRunner.ReplayRunningMessage));
                return;
            }
            if (_active is { } busy)
            {
                _services.Log.Event("job.refused", $"{run.JobId}: {busy.Id} is still running");
                Post(Skipped(run, ErrorCode.SwBusy, $"The worker is running another job ({busy.Id}); jobs go to it one at a time."));
                return;
            }
            // A selection still to apply goes first (between jobs, SPEC/02 §9.2): the job waits until it is
            // decided, which is never longer than a switch; one that turns into a replay refuses the job.
            // Once a round's replay has ended, the job waits for the rest of that round (short STA work:
            // the switch itself), so it never runs beside the switch on an instance the slot let go.
            StartSelectionApplyLocked();
            var selecting = !_selectionApplying ? Task.CompletedTask
                : _selectionPastReplay ? _selectionRest.Task
                : _selectionDecided.Task;
            if (!selecting.IsCompleted)
                _services.Log.Event("job.waitsForSelection", $"{run.JobId}: a selection is being applied first");
            var cancel = new CancellationTokenSource();
            var clock = run.Deadlines.FollowBridgeClock
                ? new BridgeJobClock(run.JobId, run.OwnedStagePlan?.InitialAllowanceMs ?? run.Deadlines.ComputeMs, _services.Time)
                : null;
            var job = new ActiveJob(run.JobId, cancel) { Clock = clock };
            _active = job;
            _heartbeat?.Start(run.JobId);
            job.Task = RunJobAsync(run, job, selecting);
        }
    }

    private async Task RunJobAsync(RunMessage run, ActiveJob job, Task selecting)
    {
        await Task.Yield(); // off the read loop
        ResultMessage result;
        try
        {
            result = await AfterSelectionAsync(run, job, selecting).ConfigureAwait(false) ?? await RunJobCoreAsync(run, job).ConfigureAwait(false);
            if (run.Tool == WriteActRequest.Tool && result.Error is not null && !result.ExecutionSkipped)
            {
                await _services.Sta.RunAsync(() =>
                {
                    if (_services.Connection.Instance is { } instance &&
                        _services.States.For(instance).Journal.Entries.OfType<PendingNeutralImportEntry>().Any())
                        ReplayAtAttach(instance);
                }).ConfigureAwait(false);
            }
        }
#pragma warning disable CA1031 // A job failing outside its own code is still the job's result; the worker goes on.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _services.Log.Event("job.crashed", $"{run.JobId}: {ex}");
            result = ResultMessage.Failure(run.JobId, new JobError(ErrorCode.QueryFailed, $"The worker failed running the job: {ex.GetType().Name}: {ex.Message}"), JobTiming.Zero);
        }

        // Free the slot before the result goes out: a bridge that sends the next job as soon as it
        // reads this result must not be told the worker is still busy.
        lock (_gate)
        {
            if (ReferenceEquals(_active, job))
                _active = null;
        }
        _heartbeat?.Stop(run.JobId); // no heartbeat follows the result
        Post(result);

        // A selection that came while the job ran is applied now, after its result.
        lock (_gate)
            StartSelectionApplyLocked();
        job.Cancel.Dispose();
        job.ReleaseInput.Dispose();
        await SendStatusAsync().ConfigureAwait(false);
    }

    // Waits for a selection being applied until it is decided; the job's own cancel ends the wait. Null to
    // run the job; else its result: cancelled, or refused when the apply turned into a replay (a replay
    // can hold for a dialog for half an hour, and its left_open end must not be followed by this job).
    private async Task<ResultMessage?> AfterSelectionAsync(RunMessage run, ActiveJob job, Task selecting)
    {
        if (!selecting.IsCompleted)
        {
            try
            {
                await selecting.WaitAsync(job.Cancel.Token).ConfigureAwait(false); // the task itself never fails
            }
            catch (OperationCanceledException) when (job.Cancel.IsCancellationRequested)
            {
                _services.Log.Event("job.cancelled", $"{run.JobId}: cancelled while a selection was being applied");
                return Skipped(run, ErrorCode.Cancelled, "The call was cancelled before it ran (the worker was applying an instance selection).");
            }
        }
        if (ReplayRunning())
        {
            _services.Log.Event("job.refused", $"{run.JobId}: a replay is running");
            return Skipped(run, ErrorCode.SwBusy, JobRunner.ReplayRunningMessage);
        }
        return null;
    }

    private Task<ResultMessage> RunJobCoreAsync(RunMessage run, ActiveJob job)
    {
        var runner = new JobRunner(new JobRunnerServices(
            _services.Sta, _services.Connection, _services.States.For, _services.Tools, _services.Log, _services.Time, _services.DataRoot, Post, _services.TestDelayOpen)
        {
            Queries = _services.Queries,
            WorkerGeneration = _services.WorkerGeneration,
            AgentWriteGeneration = _services.WriteCapabilities?.Contains(AgentWriteRequest.Capability) == true
                ? _services.WorkerGeneration : null,
            Slot = _services.Slot,
            StudyCaptures = _services.WriteCapabilities?.Contains(StudyCaptureActRequest.Capability) == true,
            StudyVariants = _services.WriteCapabilities?.Contains(StudyVariantRequest.Capability) == true,
            LivePartWrites = _services.WriteCapabilities?.Contains(LivePartWriteScope.Capability) == true,
            PairedStandaloneWrites = _services.WriteCapabilities?.Contains(PairedStandaloneScope.Capability) == true,
            LoadedChildWrites = _services.WriteCapabilities?.Contains(LivePartWriteScope.LoadedChildCapability) == true,
            LoadedAssemblyRestores = _services.WriteCapabilities?.Contains(WriteCapabilities.LoadedAssemblyRestore) == true,
            LivePartSaves = _services.WriteCapabilities?.Contains(LivePartWriteScope.SaveCapability) == true,
            OpenPartVersionUpgrades = _services.WriteCapabilities?.Contains(OpenPartVersionUpgrade.Capability) == true,
            CreatedPartWrites = _services.WriteCapabilities?.Contains(CreatedPartWriteScope.Capability) == true,
            CreatedDocumentTypeWrites = _services.WriteCapabilities?.Contains(CreatedPartWriteScope.OtherTypesCapability) == true,
            QualifiedAssemblyWrites = _services.WriteCapabilities?.Contains(CreatedPartWriteScope.QualifiedAssemblyCapability) == true,
            QualifiedPartWrites = _services.WriteCapabilities?.Contains(CreatedPartWriteScope.QualifiedPartCapability) == true,
            QualifiedDrawingWrites = _services.WriteCapabilities?.Contains(CreatedPartWriteScope.QualifiedDrawingCapability) == true,
            ClosedRecipePorts = _services.WriteCapabilities?.Contains(ConfigurationSplitInspection.WriteCapability) == true,
            OpenConfigurationSplits = _services.WriteCapabilities?.Contains(ConfigurationSplitInspection.OpenWriteCapability) == true,
            ClosedPartUpgrades = _services.WriteCapabilities?.Contains(WriteCapabilities.PackagedNativeUpgrade) == true,
            FirstSaveWrites = _services.WriteCapabilities?.Contains(FirstSaveWriteScope.Capability) == true,
            FirstSaveOverwrites = _services.WriteCapabilities?.Contains(FirstSaveWriteScope.OverwriteCapability) == true,
            FirstSaveResumes = _services.WriteCapabilities?.Contains(FirstSaveWriteScope.ResumeCapability) == true,
            TestDelayWork = _services.TestDelayWork,
            ExtensionJobStarted = () => Interlocked.Increment(ref _extensionJobsStarted),
            ReplayRunning = ReplayRunning, // again on the STA: an attach queued ahead of the job may have started one
            TestJobsAllowed = _services.TestFeaturesAllowed,
            ReleaseInput = job.ReleaseInput.Token,
            BridgeClock = job.Clock,
            AcknowledgeWriteBoundary = (identity, expected, next, cancel) =>
                identity.JobId != run.JobId || _services.WorkerGeneration is not { } worker
                    ? Task.FromException(new InvalidOperationException("The active worker generation cannot acknowledge this change."))
                    : _writeBoundaries.CommitAsync(identity, worker, expected, next, _outbox.Writer.TryWrite, cancel, _stopping),
        });
        return runner.RunAsync(run, job.Cancel.Token);
    }

    private static ResultMessage Skipped(RunMessage run, ErrorCode code, string message) =>
        ResultMessage.Failure(run.JobId, new JobError(code, message), JobTiming.Zero) with { ExecutionSkipped = run.ReportExecutionStart };

    private void CancelJob(Core.Jobs.JobId id)
    {
        lock (_gate)
        {
            if (_active is { } job && job.Id == id)
            {
                _services.Log.Event("job.cancel", id.Value);
                job.Cancel.Cancel();
                return;
            }
        }
        _services.Log.Event("job.cancelIgnored", $"{id.Value} is not running");
    }

    private async Task StopJobAsync()
    {
        ActiveJob? job;
        lock (_gate)
        {
            job = _active;
            if (job is not null)
                job.Cancel.Cancel();
        }
        if (job?.Task is not { } task)
            return;
        try
        {
            await task.WaitAsync(_services.ShutdownJobWait).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _services.Log.Event("worker.shutdown", $"job {job.Id} did not end within {_services.ShutdownJobWait.TotalSeconds:0} s; exiting without it");
        }
    }

    private async Task StatusLoopAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(_services.StatusInterval, _services.Time);
        try
        {
            while (await timer.WaitForNextTickAsync(stop).ConfigureAwait(false))
            {
                bool idle;
                lock (_gate)
                    idle = _active is null;
                if (idle)
                    await SendStatusAsync(tick: true).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // stopping
        }
    }

    // After every job and every tick while attached: what SolidWorks shows, with the recycle inputs. While not
    // attached only the ticks send one (at most every 5 s, SPEC/02 §8): no documents, the recycle inputs alone,
    // so the bridge can recycle a worker by its memory whether or not a SolidWorks runs.
    private static readonly TimeSpan StatusProbeWait = TimeSpan.FromSeconds(5);

    private async Task SendStatusAsync(bool tick = false)
    {
        if (_services.Connection.Instance is not { } instance)
        {
            if (tick)
                PostUnattachedStatus();
            return;
        }
        try
        {
            var status = await _services.Sta.RunAsync(() =>
            {
                // Also the idle retry of a CommandInProgress restore that did not take (SPEC/12).
                // A short window: a SolidWorks that rejects calls (a dialog is up) costs this much and is tried again later.
                using (_services.Sta.Filter.Brief(CommandInProgressScope.IdleTryWindow))
                {
                    CommandInProgressScope.RetryAbandoned(_services.States.For, instance, i => new SldWorksSettings((ISldWorks)i.App), idle: _services.Time);
                    // And of an option that did not go back, with the same back-off.
                    PreferenceRestore.Retry(_services.States.For, instance, i => new SldWorksSettings((ISldWorks)i.App), idle: _services.Time);
                }
                return _services.ReadStatus is { } read ? read(instance) : StatusReader.Read((ISldWorks)instance.App, _services.Time);
            }).ConfigureAwait(false) with
            {
                PrivateBytes = _services.PrivateBytes(),
                ScriptsLoaded = Volatile.Read(ref _extensionJobsStarted),
            };
            // The check and the post under _gate, as the state of a change of instance is posted (after the instance is
            // set): a status read from the instance before is either posted ahead of that state, which the bridge then
            // drops it for, or not at all. Checked and posted apart, a switch between the two let it follow the new
            // instance's state (B6: sw_status showed the pinned SolidWorks with the other one's document).
            lock (_gate)
            {
                if (ReferenceEquals(_services.Connection.Instance, instance))
                    Post(status);
            }
        }
#pragma warning disable CA1031 // Status is best effort: a failed read is logged and the next one tried.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            // A document closed during the read disconnects its own objects, so SolidWorks is asked before it is let go.
            var survived = false;
            if (ComErrors.IsDisconnect(ex))
            {
                try
                {
                    survived = await _services.Sta.RunAsync(() => _services.Connection.SurvivedDisconnect(instance, ex))
                        .WaitAsync(StatusProbeWait).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // No answer in time is no answer.
                }
                catch (ObjectDisposedException)
                {
                    return; // stopping
                }
            }
            if (ComErrors.IsDisconnect(ex) && !survived)
                _services.Connection.ReportLost(instance, "a status read failed with a disconnect error");
            else
                _services.Log.Event("status.failed", $"{ex.GetType().Name} {ComErrors.Hex(ex.HResult)}: {ex.Message}");
        }
    }

    private async Task DetachAsync()
    {
        try
        {
            await _services.Sta.RunAsync(_services.Connection.Detach).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or ObjectDisposedException)
        {
            _services.Log.Event("worker.detachSkipped", ex.GetType().Name);
        }
    }

    // The last messages (the cancelled job's result) go out if the bridge still reads; a bridge
    // that stopped reading cannot hold the exit up: the process ends and the pipe with it.
    private async Task FlushAsync(Task writer)
    {
        try
        {
            await writer.WaitAsync(_services.FlushWait).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _services.Log.Event("pipe.flushTimedOut", $"messages still queued after {_services.FlushWait.TotalSeconds:0} s; exiting without them");
        }
    }

    private async Task WriteLoopAsync(FramedChannel channel, CancellationTokenSource stop)
    {
        try
        {
            await foreach (var message in _outbox.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
                await channel.SendAsync(message, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or IpcChannelFaultedException or IpcProtocolException)
        {
            // The bridge is gone (or a message could not be framed): stop the worker.
            _services.Log.Event("pipe.writeFailed", $"{ex.GetType().Name}: {ex.Message}");
            _outbox.Writer.TryComplete();
            await stop.CancelAsync().ConfigureAwait(false);
        }
    }

    private void Post(IpcMessage message)
    {
        if (message is PhaseMessage phase)
            _heartbeat?.OnPhase(phase);
        _outbox.Writer.TryWrite(message);
    }

    // Under _gate, so an attach's state (posted under it too, after the instance is set) cannot be overtaken:
    // a status sent here always reaches the bridge while it still thinks the worker is not attached.
    private void PostUnattachedStatus()
    {
        var bytes = _services.PrivateBytes();
        lock (_gate)
        {
            if (_ready && _services.Connection.Instance is null)
                Post(new StatusMessage(0, _services.Time.GetUtcNow(), PrivateBytes: bytes, ScriptsLoaded: Volatile.Read(ref _extensionJobsStarted)));
        }
    }

    /// <summary>
    /// A change of the slot's instance choice (SPEC/02 §3.3, §9.2): kept at once (the next attach ranks
    /// by it), and applied to the attached instance between jobs: after the running job's result and
    /// after any replay at a later attach. A job sent while it is being applied waits until it is
    /// decided (and can be cancelled meanwhile); when it turns into a replay the job is refused as
    /// during any replay. Each <c>selection</c> gets one <c>selectionResult</c>, with its <c>seq</c>. A Release worker
    /// refuses an allow list.
    /// </summary>
    private void OnSelection(SelectionMessage message)
    {
        if (_services.Slot == SlotId.Study)
        {
            Post(new SelectionResultMessage(false, "The study worker has a fixed owned process generation.") { Seq = message.Seq });
            return;
        }
        if (message.AllowedOnly is not null && !_services.TestFeaturesAllowed)
        {
            _services.Log.Event("selection.refused", "an allow list (allowedOnly) is accepted by Debug builds only; the selection is ignored");
            Post(new SelectionResultMessage(false, "An allow list (allowedOnly) is accepted by Debug builds only.") { Seq = message.Seq });
            return;
        }
        var next = new InstanceSelection(message);
        _services.Selection.Set(next);
        _services.Log.Event("selection.changed", next.ToString());
        lock (_gate)
        {
            _selectionsPending.Add(message.Seq);
            if (_ready)
                StartSelectionApplyLocked(); // before ready, SendReady starts it
        }
    }

    // Under _gate: starts applying the selections not yet answered, unless a job runs (its end starts
    // it), one is already being applied, or there is none.
    private void StartSelectionApplyLocked()
    {
        if (_selectionsPending.Count == 0 || _selectionApplying || _active is not null)
            return;
        _selectionApplying = true;
        _selectionDecided = Decided();
        _selectionApply = Task.Run(ApplySelectionsAsync, CancellationToken.None);
    }

    private static TaskCompletionSource Decided() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Applies the latest choice for every selection not yet answered, one at a time; never throws. Selections
    // a newer one replaced before they were applied are answered as such, the newest with the outcome.
    // Each round completes its "decided" signal when it is answered or turns into a replay: a job sent
    // meanwhile waits for that, never for the replay (AfterSelectionAsync refuses it then).
    private async Task ApplySelectionsAsync()
    {
        for (var first = true; ; first = false)
        {
            long[] answering;
            TaskCompletionSource decided;
            lock (_gate)
            {
                // A job sent after this apply began waits for this round; it runs before any later selection.
                if (_selectionsPending.Count == 0 || (!first && _active is not null) || _stopping.IsCancellationRequested)
                {
                    _selectionApplying = false;
                    _selectionDecided.TrySetResult();
                    EndRoundLocked();
                    return;
                }
                answering = [.. _selectionsPending];
                _selectionsPending.Clear();
                if (_selectionDecided.Task.IsCompleted)
                    _selectionDecided = Decided();
                decided = _selectionDecided;
            }
            var previous = _appliedSelection;
            var next = _services.Selection.Current;
            SelectionResultMessage outcome;
            try
            {
                outcome = await ApplySelectionAsync(previous, next, decided).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                lock (_gate)
                {
                    _selectionApplying = false;
                    EndRoundLocked();
                }
                decided.TrySetResult();
                return; // stopping
            }
#pragma warning disable CA1031 // A switch that fails is answered as not applied; the old choice stays.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _services.Log.Event("selection.failed", $"{ex.GetType().Name}: {ex.Message}");
                outcome = Refused(previous, next, $"The worker failed applying the selection: {ex.GetType().Name}: {ex.Message}");
            }
            // Each selection is answered under its own seq: the replaced ones, then the newest with the outcome.
            foreach (var replaced in answering[..^1])
                Post(new SelectionResultMessage(false, "A newer selection replaced it before it was applied.") { Seq = replaced });
            lock (_gate)
            {
                Post(outcome with { Seq = answering[^1] });
                EndRoundLocked(); // a job that waited for the rest of the round runs after the answer
            }
            decided.TrySetResult();
        }
    }

    // Under _gate: a round's decided signal fires early because a replay runs (or starts) first. Jobs sent
    // from now on wait for the rest of the round once the replay has ended; one waiting already is let go,
    // to be refused while the new replay runs.
    private void PastReplayLocked(TaskCompletionSource decided)
    {
        decided.TrySetResult();
        _selectionRest.TrySetResult();
        _selectionRest = Decided();
        _selectionPastReplay = true;
    }

    // Under _gate: the round is answered (or stopped); jobs waiting for its rest go on.
    private void EndRoundLocked()
    {
        _selectionPastReplay = false;
        _selectionRest.TrySetResult();
    }

    // One selection: the attached instance is let go when the new choice asks it, after its journal
    // entries are replayed through recovery (the dialog hold, the bounds, the stages reported); the
    // switch is decided once that replay ends, and refused while entries remain.
    // A job waiting for this selection is let go (and refused) as soon as a replay must run first.
    private async Task<SelectionResultMessage> ApplySelectionAsync(InstanceSelection previous, InstanceSelection next, TaskCompletionSource decided)
    {
        while (true)
        {
            Task later;
            lock (_gate)
            {
                later = _laterRecovery;
                if (!later.IsCompleted)
                    PastReplayLocked(decided);
            }
            await later.WaitAsync(_stopping).ConfigureAwait(false); // a replay at a later attach ends first
            var (answer, instance, why) = await _services.Sta.RunAsync(() => DecideSelection(previous, next)).ConfigureAwait(false);
            if (answer is not null)
                return answer;

            Task replay;
            lock (_gate)
            {
                if (!_laterRecovery.IsCompleted)
                    continue; // an attach started a replay meanwhile: wait for it, then decide again
                replay = _laterRecovery = RecoverLaterAsync(instance!, $"has journal entries and the slot's selection lets it go ({why})");
                PastReplayLocked(decided);
            }
            _services.Log.Event("selection.replay", $"SolidWorks PID {instance!.Pid} has journal entries: replayed through recovery before the switch");
            await replay.WaitAsync(_stopping).ConfigureAwait(false);
            return await _services.Sta.RunAsync(() => SwitchAfterReplay(instance, why!, previous, next)).ConfigureAwait(false);
        }
    }

    // On the STA thread: the answer when the selection is settled here, or the instance whose entries
    // must be replayed first and why it is let go.
    private (SelectionResultMessage? Answer, AttachedInstance? Instance, string? Why) DecideSelection(InstanceSelection previous, InstanceSelection next)
    {
        if (_services.Connection.Instance is not { } instance)
        {
            _services.Connection.TryAttach();
            return (Applied(next), null, null);
        }
        if (SwitchReason(instance, previous, next) is not { } why)
            return (Applied(next), null, null);
        if (_replayer.HasEntries(instance))
            return (null, instance, why);
        _services.Connection.Reattach(why);
        return (Applied(next), null, null);
    }

    // On the STA thread, once the replay before a switch has ended.
    private SelectionResultMessage SwitchAfterReplay(AttachedInstance instance, string why, InstanceSelection previous, InstanceSelection next)
    {
        if (!ReferenceEquals(_services.Connection.Instance, instance))
        {
            // It went away meanwhile: nothing is left open in it, and the attach works by the new choice.
            _services.Connection.TryAttach();
            return Applied(next);
        }
        if (_replayer.HasEntries(instance))
        {
            return Refused(previous, next,
                $"SolidWorks PID {instance.Pid} still has journal entries its replay could not undo (left open, or a dialog held the replay past its wait); they belong to it, so the worker stays attached to it.");
        }
        _services.Connection.Reattach(why);
        return Applied(next);
    }

    private SelectionResultMessage Applied(InstanceSelection next)
    {
        _appliedSelection = next;
        _services.Log.Event("selection.applied", $"attached to {(_services.Connection.Instance is { } now ? $"SolidWorks PID {now.Pid}" : "no SolidWorks")}");
        return new SelectionResultMessage(true, Attached: AttachedRef());
    }

    // Refused: the worker keeps the pin and allow list it had (the tray keeps its own, §9.2), unless a newer
    // choice came meanwhile; the new exclusions stay (they are other slots' instances, §3.3).
    private SelectionResultMessage Refused(InstanceSelection previous, InstanceSelection next, string reason)
    {
        var restored = _services.Selection.Restore(next, previous);
        _services.Log.Event("selection.switchRefused", $"{reason}{(restored ? " The previous pin and allow list are kept; the new exclusions stay." : "")}");
        return new SelectionResultMessage(false, reason, AttachedRef());
    }

    private InstanceRef? AttachedRef() =>
        _services.Connection.Instance is { } instance ? new InstanceRef(instance.Pid, instance.Started) : null;

    // Why the attached instance must be let go under the new choice, or null to stay.
    private string? SwitchReason(AttachedInstance instance, InstanceSelection previous, InstanceSelection next)
    {
        if (!next.Admits(instance.Pid, instance.Started))
            return "the slot's selection no longer admits it (another slot owns it, or the allow list leaves it out)";
        if (_services.PinnedPid is not null)
            return null; // --sw-pid wins over a pin
        if (next.Pinned is { } pin && (pin.Pid != instance.Pid || pin.Start != instance.Started) && _services.IsRunning(pin.Pid, pin.Start) != false)
            return $"pinned to SolidWorks PID {pin.Pid}";
        if (next.Pinned is null && previous.Pinned is not null)
            return "the pin was cleared: ranking again";
        return null;
    }

    private sealed class ActiveJob(Core.Jobs.JobId id, CancellationTokenSource cancel)
    {
        public Core.Jobs.JobId Id { get; } = id;

        public CancellationTokenSource Cancel { get; } = cancel;

        public CancellationTokenSource ReleaseInput { get; } = new();

        public BridgeJobClock? Clock { get; init; }

        public Task? Task { get; set; }
    }
}
