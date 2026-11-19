using System.Globalization;
using System.Threading.Channels;
using SwAgent.Bridge.Jobs;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;

namespace SwAgent.Bridge.Worker;

/// <summary>
/// GATE (SPEC/01, top): the code that kills workers merged disabled behind this switch and was to be
/// enabled once DESIGN.md §7.3–§7.5 stated spike 1's outcome and the gate-enabling change had
/// landed: the refusal of documents on the WSL file system, replay holding while a SolidWorks dialog
/// is up, and a recovering worker reporting <c>waiting</c> before its bind. All three are in, so the
/// bridge kills a worker past a job's deadline, one that misses its start timeout, and one that will
/// not stop when asked (Retry in left_open, Quit), as SPEC/01 §5.4 says; the next worker waits and
/// replays (<c>--recovering</c>). With the switch off (tests only, through
/// <see cref="SupervisorOptions.KillEnabled"/>) the bridge never kills a worker that has connected:
/// a job past its deadline is sent <c>cancel</c>, and a worker that does not stop is left to end by
/// itself or with the bridge, through the kill-on-close job object. The one kill outside the switch
/// is at start, in <see cref="WorkerProcess.Start"/>: a process that cannot be put in the job object
/// is ended before it can connect or do anything.
/// </summary>
internal static class KillGate
{
    /// <summary>Spike 1 is settled and the gate-enabling change has landed (SPEC/01 gate): workers may be killed.</summary>
    public const bool Spike1Settled = true;
}

/// <summary>The supervisor's settings (SPEC/01 §5.4); tests shorten the times.</summary>
/// <param name="Launch">How to start a worker.</param>
/// <param name="KillEnabled">Whether a live worker may be killed (deadline, start timeout, a worker that will not stop); <see cref="KillGate.Spike1Settled"/> in the product.</param>
internal sealed record SupervisorOptions(WorkerLaunch Launch, bool KillEnabled)
{
    /// <summary>How long a started worker has to connect to its pipe.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a started worker has to send <c>ready</c>, not counting recovery <c>waiting</c> and <c>replaying</c> (nor <c>left_open</c>, which lasts until Retry or another SolidWorks).</summary>
    public TimeSpan ReadyTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>How long a worker asked to shut down has to exit.</summary>
    public TimeSpan ShutdownWait { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The waits before each restart; their count is the restart cap.</summary>
    public IReadOnlyList<TimeSpan> RestartBackoff { get; init; } = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];

    /// <summary>A worker that ends idle (no job in flight, not killed for a deadline) sooner than this after <c>ready</c> counts as a failed start.</summary>
    public TimeSpan StableUptime { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>A start that is not recovering and has sent nothing this long after it started is reported <c>starting</c>, "SolidWorks is not answering" (SPEC/01 §5.4).</summary>
    public TimeSpan NotAnsweringAfter { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>For this long after waiting for SolidWorks begins, a call waits (its 5 s) instead of being answered <c>sw_busy</c> at once: most waits end in milliseconds.</summary>
    public TimeSpan WaitingWaitableFor { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>What the bridge knows of the worker, for <c>sw_status</c> and the tray.</summary>
/// <param name="State">The bridge state.</param>
/// <param name="Since">Since when.</param>
/// <param name="Problem">The last start failure or why the worker ended, when it matters.</param>
/// <param name="Notice">Something the user should know while the state lasts (a deadline the switched-off kill could not enforce).</param>
/// <param name="WorkerPid">The worker's process id.</param>
/// <param name="KitVersion">The worker's Kit version, from <c>ready</c>.</param>
/// <param name="ConnectionState">The SolidWorks connection state: from the last <c>state</c>, else from <c>ready</c>; null before either.</param>
/// <param name="Connection">The last <c>state</c>, with the SolidWorks process and revision.</param>
/// <param name="Status">The last <c>status</c>.</param>
/// <param name="Dialog">While waiting for SolidWorks: the dialog replay is holding for, as the worker saw it.</param>
/// <param name="RecoveryReport">What the last recovery found and left alone on purpose (documents that look stray, entries too old), for the user; null when nothing.</param>
internal sealed record SupervisorSnapshot(
    BridgeState State,
    DateTimeOffset Since,
    string? Problem,
    string? Notice,
    int? WorkerPid,
    string? KitVersion,
    ConnectionState? ConnectionState,
    StateMessage? Connection,
    StatusMessage? Status,
    string? Dialog = null,
    string? RecoveryReport = null)
{
    /// <summary>What the state means for the agent and the tray: the <c>what</c> of <c>sw_busy</c>, naming the dialog replay holds for.</summary>
    public string What => WhatOf(State, Dialog);

    /// <summary>The <c>what</c> of a state; while waiting for SolidWorks with a dialog up, "a SolidWorks dialog is waiting: &lt;title&gt;" (SPEC/01 §5.4).</summary>
    /// <param name="state">The state.</param>
    /// <param name="dialog">The dialog's title, while waiting.</param>
    /// <returns>The text.</returns>
    public static string WhatOf(BridgeState state, string? dialog) =>
        state == BridgeState.WaitingForSolidWorks && dialog is not null ? "a SolidWorks dialog is waiting: " + dialog : state.What();
}

/// <summary>
/// The worker's lifecycle (SPEC/01 §5.1, §5.4; DESIGN.md §4.1, §7.4): starts the worker in the
/// kill-on-close job with its private pipe, waits for <c>ready</c> (60 s, not counting recovery
/// <c>waiting</c> and <c>replaying</c>), mirrors its <c>state</c>, <c>status</c> and <c>recovery</c>
/// messages, restarts it when it ends (restart cap: 2 s, 10 s, 30 s, then <c>start_failed</c> until
/// tray Retry), replaces it on tray Retry in <c>left_open</c>, and stops it when the bridge quits. It is the
/// scheduler's <see cref="IWorkerPort"/>. Worker kills are behind <see cref="KillGate"/>.
/// </summary>
internal sealed class WorkerSupervisor : IWorkerPort, IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly SupervisorOptions _options;
    private readonly IProcessJob? _job;
    private readonly IBridgeLog _log;
    private readonly TimeProvider _time;
    private readonly Channel<Command> _commands = Channel.CreateUnbounded<Command>();
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;

    // Guarded by _gate.
    private BridgeState _state = BridgeState.Starting;
    private DateTimeOffset _since;
    private string? _problem;
    private string? _notice;
    private WorkerProcess? _worker;
    private bool _ready;
    private DateTimeOffset? _readyAt;
    private TaskCompletionSource _readyReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private StartClock? _startClock;
    private string? _kitVersion;
    private ConnectionState? _readyConnectionState;
    private StateMessage? _connection;
    private StatusMessage? _status;
    private JobId? _jobInFlight;
    private bool _leftOpen;
    private (int Pid, DateTimeOffset Start)? _leftOpenInstance;
    private DateTimeOffset _startedAt;
    private RecoveryStage? _recoveryStage;
    private string? _waitingDialog;
    private string? _recoveryReport;
    private (int Pid, DateTimeOffset Start)? _lastAttached;
    private volatile bool _killedAtStop;

    /// <summary>A supervisor; <see cref="Start"/> starts the first worker.</summary>
    /// <param name="options">The settings.</param>
    /// <param name="job">The kill-on-close job workers go into (null only in tests).</param>
    /// <param name="log">The bridge log.</param>
    /// <param name="time">The clock.</param>
    public WorkerSupervisor(SupervisorOptions options, IProcessJob? job, IBridgeLog log, TimeProvider time)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _job = job;
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _since = time.GetUtcNow();
    }

    /// <inheritdoc/>
    public event Action? AvailabilityChanged;

    /// <inheritdoc/>
    public event Action<PhaseMessage>? PhaseReceived;

    /// <inheritdoc/>
    public event Action<ResultMessage>? ResultReceived;

    /// <inheritdoc/>
    public event Action<WorkerEnd>? WorkerEnded;

    /// <summary>Raised when the state, the connection or the status changes (for the tray).</summary>
    public event Action? Changed;

    /// <inheritdoc/>
    public WorkerAvailability Availability
    {
        get
        {
            lock (_gate)
            {
                var state = EffectiveStateLocked();
                if (state == BridgeState.Ready)
                    return WorkerAvailability.ReadyNow(_since);
                var waitable = state.IsWaitable()
                    || (state == BridgeState.WaitingForSolidWorks && _waitingDialog is null && _time.GetUtcNow() - _since < _options.WaitingWaitableFor);
                return new WorkerAvailability(false, waitable, SupervisorSnapshot.WhatOf(state, _waitingDialog), _since);
            }
        }
    }

    /// <summary>What the bridge knows now.</summary>
    /// <returns>The snapshot.</returns>
    public SupervisorSnapshot Snapshot()
    {
        lock (_gate)
        {
            var state = EffectiveStateLocked();
            return new(state, _since, _problem, _notice, _worker?.Pid, _kitVersion, _connection?.State ?? _readyConnectionState, _connection, _status,
                state == BridgeState.WaitingForSolidWorks ? _waitingDialog : null, _recoveryReport);
        }
    }

    /// <summary>Starts the first worker.</summary>
    public void Start()
    {
        if (_loop is not null)
            throw new InvalidOperationException("The supervisor is already started.");
        _loop = Task.Run(RunAsync);
    }

    /// <summary>Whether Quit had to kill the worker (it did not exit when asked): a quit report may be due (SPEC/01 §6).</summary>
    public bool KilledAtStop => _killedAtStop;

    /// <summary>Tray Retry (SPEC/01 §5.1): in <c>start_failed</c>, start again; in <c>left_open</c>, replace the worker, which waits and replays again.</summary>
    public void Retry() => _commands.Writer.TryWrite(Command.Retry);

    /// <summary>Asks the worker to shut down and waits for the supervisor to end (the bridge is quitting).</summary>
    /// <returns>A task that completes when the worker is gone or the wait is over.</returns>
    public async Task StopAsync()
    {
        _commands.Writer.TryWrite(Command.Stop);
        if (_loop is { } loop)
        {
            try
            {
                await loop.WaitAsync(_options.ShutdownWait + TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _log.Event("worker.stopTimedOut", "the supervisor did not end in time; the job object ends the worker with the bridge");
            }
        }
        await _stop.CancelAsync().ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _stop.Dispose();
    }

    /// <inheritdoc/>
    public async Task<bool> TrySendAsync(RunMessage run)
    {
        ArgumentNullException.ThrowIfNull(run);
        WorkerProcess worker;
        lock (_gate)
        {
            if (EffectiveStateLocked() != BridgeState.Ready || _worker is null || _jobInFlight is not null)
                return false;
            worker = _worker;
            _jobInFlight = run.JobId;
        }
        if (await worker.SendAsync(run).ConfigureAwait(false))
            return true;
        lock (_gate)
        {
            if (_jobInFlight == run.JobId)
                _jobInFlight = null;
        }
        return false;
    }

    /// <inheritdoc/>
    public async Task CancelAsync(JobId jobId)
    {
        WorkerProcess? worker;
        lock (_gate)
            worker = _jobInFlight == jobId ? _worker : null;
        if (worker is not null && !await worker.SendAsync(new CancelMessage(jobId)).ConfigureAwait(false))
            _log.Event("job.cancelNotSent", $"{jobId}: the pipe is closed");
    }

    /// <inheritdoc/>
    public void DeadlinePassed(JobId jobId, string what)
    {
        if (_options.KillEnabled)
        {
            _commands.Writer.TryWrite(Command.KillFor(jobId));
            return;
        }
        // The kill switched off (tests): ask the job to stop; a job that ignores it runs on.
        _log.Event("deadline.killGated", $"{jobId}: {what}; cancel sent instead of a kill (the kill is switched off)");
        lock (_gate)
            _notice = $"A call ({jobId}) passed its deadline and was asked to stop. If it does not stop, Quit SW-Agent to end it (stopping the worker by force is switched off).";
        RaiseChanged();
        _ = CancelAsync(jobId);
    }

    private async Task RunAsync()
    {
        var failures = 0;
        var recovering = false; // the bridge shows "recovering" while the next worker starts
        var recoverNext = false; // the next worker gets --recovering: it waits and replays (SPEC/01 §5.4)
        var cap = _options.RestartBackoff.Count;
        while (true)
        {
            if (failures > 0)
            {
                var delay = _options.RestartBackoff[failures - 1];
                SetState(recovering ? BridgeState.Recovering : BridgeState.Starting, keepProblem: true);
                _log.Event("worker.restartWait", string.Create(CultureInfo.InvariantCulture, $"restart {failures} of {cap} in {delay.TotalSeconds:0.#} s"));
                var wait = await WaitAsync(delay).ConfigureAwait(false);
                if (wait == Command.Stop)
                    break;
            }
            else
            {
                SetState(recovering ? BridgeState.Recovering : BridgeState.Starting, keepProblem: recovering);
            }

            Outcome outcome;
            try
            {
                outcome = await RunWorkerAsync(recoverNext).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // The supervisor must outlive anything a worker start throws: it is a failed start.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _log.Event("worker.supervisorError", ex.ToString());
                outcome = FailedStart($"starting the worker failed: {ex.GetType().Name}: {ex.Message}");
            }

            // Any end is reported, so a job in flight is never left running (a worker that ended
            // before ready cannot hold one, but the scheduler is the judge of that).
            if (outcome.End is { } end)
                WorkerEnded?.Invoke(end);
            switch (outcome.Kind)
            {
                case OutcomeKind.Stopped:
                    _log.Event("worker.supervisorStopped");
                    return;
                case OutcomeKind.Replaced:
                    // Retry in left_open: the new worker waits and replays again (SPEC/01 §5.1).
                    failures = 0;
                    recovering = false;
                    recoverNext = true;
                    continue;
                case OutcomeKind.Ended:
                    recovering = true;
                    // Killed or crashed while running a job: its call may still keep SolidWorks busy,
                    // and whatever it changed is in the journal. An idle end is not recovery (entries
                    // it left are found by the next worker's journal check).
                    recoverNext = outcome.End!.Kind == WorkerEndKind.DeadlineKill || outcome.HadJob
                        || outcome.Stage is RecoveryStage.Waiting or RecoveryStage.Replaying or RecoveryStage.LeftOpen; // a replay after ready (a later attach) or one left open
                    // A crash with a job in flight (a query that overflowed the stack, say) or a kill
                    // for a deadline is the job's doing, not a failed start; only an idle worker that
                    // keeps dying soon after ready counts towards the cap.
                    failures = outcome.End!.Kind == WorkerEndKind.DeadlineKill || outcome.HadJob || outcome.Uptime >= _options.StableUptime ? 0 : failures + 1;
                    break;
                case OutcomeKind.FailedStart:
                    failures++;
                    // A worker that ended while waiting or replaying leaves the recovery to the next;
                    // one that finished replaying settled it; a kill for a failed start changes nothing.
                    recoverNext = outcome.Stage switch
                    {
                        RecoveryStage.Waiting or RecoveryStage.Replaying or RecoveryStage.LeftOpen => true,
                        RecoveryStage.Done => false,
                        _ => recoverNext,
                    };
                    break;
            }

            if (failures > cap)
            {
                SetState(BridgeState.StartFailed, keepProblem: true);
                _log.Event("worker.startFailed", $"{failures} failed starts in a row; waiting for Retry. Last: {Snapshot().Problem}");
                if (await WaitForRetryAsync().ConfigureAwait(false) == Command.Stop)
                    break;
                _log.Event("worker.retry", "tray Retry");
                failures = 0;
                recovering = false;
                lock (_gate)
                    _problem = null;
            }
        }
        _log.Event("worker.supervisorStopped");
    }

    private async Task<Outcome> RunWorkerAsync(bool recovering)
    {
        (int Pid, DateTimeOffset Start)? predecessor;
        lock (_gate)
            predecessor = _lastAttached;
        WorkerProcess worker;
        try
        {
            worker = WorkerProcess.Start(_options.Launch, _job, recovering, recovering ? predecessor : null);
        }
        catch (WorkerStartException ex)
        {
            return FailedStart(ex.Message);
        }

        lock (_gate)
        {
            _worker = worker;
            _ready = false;
            _readyAt = null;
            _readyReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _startedAt = _time.GetUtcNow();
            _startClock = new StartClock(_startedAt);
            _recoveryStage = null;
            _waitingDialog = null;
            _jobInFlight = null;
            _kitVersion = null;
            _readyConnectionState = null;
            _connection = null;
            _status = null;
        }
        _log.Event("worker.started", $"pid={worker.Pid} recovering={recovering}{(recovering && predecessor is { } p ? $" for SolidWorks PID {p.Pid}" : "")} exe={_options.Launch.ExePath}");
        try
        {
            var outcome = await ServeAsync(worker, recovering).ConfigureAwait(false);
            lock (_gate)
                return outcome with { Stage = _recoveryStage };
        }
        finally
        {
            lock (_gate)
            {
                _worker = null;
                _waitingDialog = null;
                _ready = false;
                _jobInFlight = null;
                _startClock = null;
                if (_state == BridgeState.Ready)
                    SetStateLocked(BridgeState.Recovering); // until the loop says what comes next
            }
            await worker.DisposeAsync().ConfigureAwait(false);
            RaiseChanged();
            RaiseAvailability();
        }
    }

    /// <summary>Serves one started worker until it ends: its connection, ready, the start timeout, the not-answering report, and the supervisor's commands.</summary>
    /// <param name="worker">The started worker.</param>
    /// <param name="recovering">The bridge started it with <c>--recovering</c>: it is never reported as not answering (SPEC/01 §5.4).</param>
    private async Task<Outcome> ServeAsync(WorkerProcess worker, bool recovering)
    {
        if (await worker.WaitForConnectionAsync(_options.ConnectTimeout, _stop.Token).ConfigureAwait(false) is { } notConnected)
        {
            if (worker.Exited.IsCompleted)
                return FailedStart($"the worker exited with code {ExitText(await worker.Exited.ConfigureAwait(false))} before connecting to its pipe");
            await StopWorkerAsync(worker, notConnected).ConfigureAwait(false);
            return FailedStart(notConnected);
        }

        var reader = worker.ReadAsync(OnMessage);
        while (true)
        {
            // Each pass waits on fresh tasks; the ones that did not finish are cancelled with the pass.
            using var pass = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            Task readyWait;
            Task readyTimeout;
            Task notAnswering;
            lock (_gate)
            {
                // _readyAt is set where ready is read (OnMessage), so a ready that arrives while this loop
                // handles something else is never missed.
                readyWait = _readyAt is not null ? Task.Delay(Timeout.Infinite, pass.Token) : _readyReceived.Task;
                var now = _time.GetUtcNow();
                var remaining = _ready ? null : _startClock!.Remaining(now, _options.ReadyTimeout);
                readyTimeout = remaining is { } r ? Task.Delay(r, _time, pass.Token) : Task.Delay(Timeout.Infinite, pass.Token);
                // A start that reports nothing (not recovering) and is not ready 20 s in: SolidWorks is
                // not answering its attach (SPEC/01 §5.4). A start the bridge made recovering is never
                // one: its worker says waiting before it binds, however late its process gets there.
                notAnswering = recovering || _ready || _recoveryStage is not null || _state == BridgeState.NotAnswering
                    ? Task.Delay(Timeout.Infinite, pass.Token)
                    : Task.Delay(Max(_options.NotAnsweringAfter - (now - _startedAt), TimeSpan.Zero), _time, pass.Token);
            }
            var command = _commands.Reader.WaitToReadAsync(pass.Token).AsTask();
            var first = await Task.WhenAny(worker.Exited, reader, readyWait, readyTimeout, notAnswering, command).ConfigureAwait(false);
            await pass.CancelAsync().ConfigureAwait(false);

            if (first == worker.Exited)
            {
                // What the worker wrote before it exited (a recovery stage, a result) is read before the
                // end is judged: the exit can be seen before the reader has caught up, and a stage it
                // missed would make the next start not recovering. The pipe closed with the process, so
                // the reader ends as soon as it has read what is there.
                await Task.WhenAny(reader, Task.Delay(TimeSpan.FromSeconds(2), _time)).ConfigureAwait(false);
                return await EndedAsync(worker, WorkerEndKind.Exited, "it exited").ConfigureAwait(false);
            }

            if (first == reader)
            {
                var why = await reader.ConfigureAwait(false);
                // The pipe closed: usually the worker is exiting; give it a moment before stopping it.
                if (await Task.WhenAny(worker.Exited, Task.Delay(TimeSpan.FromSeconds(2), _time)).ConfigureAwait(false) == worker.Exited)
                    return await EndedAsync(worker, WorkerEndKind.Exited, why ?? "it closed its pipe and exited").ConfigureAwait(false);
                _log.Event("worker.pipeClosed", why ?? "the worker closed its pipe but is still running");
                await StopWorkerAsync(worker, why ?? "it closed its pipe").ConfigureAwait(false);
                return await EndedAsync(worker, WorkerEndKind.Stopped, why ?? "it closed its pipe").ConfigureAwait(false);
            }

            if (first == readyWait)
                continue; // OnMessage has recorded ready; the next pass stops waiting for it

            if (first == notAnswering && notAnswering.IsCompletedSuccessfully)
            {
                bool silent;
                lock (_gate)
                {
                    silent = !_ready && _recoveryStage is null;
                    if (silent)
                        SetStateLocked(BridgeState.NotAnswering);
                }
                if (silent)
                {
                    _log.Event("worker.notAnswering", string.Create(CultureInfo.InvariantCulture, $"pid={worker.Pid}: no ready {_options.NotAnsweringAfter.TotalSeconds:0} s after the start; SolidWorks is not answering (the {_options.ReadyTimeout.TotalSeconds:0} s start timeout still applies)"));
                    RaiseChanged();
                    RaiseAvailability();
                }
                continue;
            }

            if (first == readyTimeout && readyTimeout.IsCompletedSuccessfully)
            {
                // The timer was armed for this pass; ready, or a recovery stage that paused the start
                // clock, may have come in since, its wake not handled yet (the wake is listed after the
                // timer). Only a start clock that has really run out stops the worker.
                bool expired;
                lock (_gate)
                    expired = !_ready && _startClock?.Remaining(_time.GetUtcNow(), _options.ReadyTimeout) == TimeSpan.Zero;
                if (!expired)
                    continue;
                var why = string.Create(CultureInfo.InvariantCulture, $"the worker did not send ready within {_options.ReadyTimeout.TotalSeconds:0} s");
                _log.Event("worker.readyTimeout", why);
                await StopWorkerAsync(worker, why).ConfigureAwait(false);
                return FailedStart(why);
            }

            if (first == command && command.IsCompletedSuccessfully)
            {
                while (_commands.Reader.TryRead(out var next))
                {
                    var outcome = await HandleCommandAsync(worker, next).ConfigureAwait(false);
                    if (outcome is not null)
                        return outcome;
                }
            }

            if (_stop.IsCancellationRequested)
                return new Outcome(OutcomeKind.Stopped);
        }
    }

    private async Task<Outcome?> HandleCommandAsync(WorkerProcess worker, Command command)
    {
        switch (command.Kind)
        {
            case CommandKind.Stop:
                SetState(BridgeState.Stopping);
                _log.Event("worker.shutdown", "the bridge is quitting");
                if (!await worker.SendAsync(new ShutdownMessage()).ConfigureAwait(false))
                    _log.Event("worker.shutdownNotSent", "the pipe is closed");
                if (await WaitForExitAsync(worker, _options.ShutdownWait).ConfigureAwait(false))
                    _log.Event("worker.exited", $"code={ExitText(await worker.Exited.ConfigureAwait(false))}");
                else if (_options.KillEnabled)
                {
                    _log.Event("worker.kill", $"pid={worker.Pid}: it did not exit within {_options.ShutdownWait.TotalSeconds:0} s of shutdown");
                    _killedAtStop = true;
                    worker.Kill();
                }
                else
                    _log.Event("worker.killGated", "the worker did not exit after shutdown; it ends with the bridge (kill-on-close job)");
                return new Outcome(OutcomeKind.Stopped);

            case CommandKind.Retry:
                bool leftOpen;
                lock (_gate)
                    leftOpen = _leftOpen;
                if (!leftOpen)
                    return null; // Retry only means something in left_open here (start_failed has no worker)
                _log.Event("worker.retry", "tray Retry in left_open: replacing the worker");
                await StopWorkerAsync(worker, "tray Retry in left_open").ConfigureAwait(false);
                lock (_gate)
                {
                    _leftOpen = false;
                    _leftOpenInstance = null;
                }
                return new Outcome(OutcomeKind.Replaced);

            case CommandKind.Kill:
                bool current;
                lock (_gate)
                    current = _jobInFlight == command.JobId;
                if (!current || !_options.KillEnabled)
                    return null;
                _log.Event("worker.deadlineKill", $"pid={worker.Pid} job={command.JobId}");
                worker.Kill();
                await worker.Exited.ConfigureAwait(false);
                return await EndedAsync(worker, WorkerEndKind.DeadlineKill, $"killed: job {command.JobId} passed its deadline").ConfigureAwait(false);

            default:
                return null; // Wake: re-evaluate the ready clock
        }
    }

    // Graceful first: shutdown, the pipe closed, then the exit awaited. A worker that does not exit is
    // killed (with the kill switched off, the supervisor waits for it, or for the bridge to quit).
    private async Task StopWorkerAsync(WorkerProcess worker, string why)
    {
        _ = await worker.SendAsync(new ShutdownMessage()).ConfigureAwait(false);
        worker.ClosePipe();
        if (await WaitForExitAsync(worker, _options.ShutdownWait).ConfigureAwait(false))
            return;
        if (_options.KillEnabled)
        {
            _log.Event("worker.kill", $"pid={worker.Pid}: {why}; it did not exit within {_options.ShutdownWait.TotalSeconds:0} s");
            worker.Kill();
            await worker.Exited.ConfigureAwait(false);
            return;
        }
        _log.Event("worker.killGated", $"pid={worker.Pid}: {why}; it did not exit and the kill is switched off. Waiting for it to end.");
        lock (_gate)
            _notice = "The previous SolidWorks worker has not exited. Quit SW-Agent to end it (stopping it by force is switched off).";
        RaiseChanged();
        try
        {
            await worker.Exited.WaitAsync(_stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The bridge is quitting: the job object ends the worker.
        }
    }

    private async Task<bool> WaitForExitAsync(WorkerProcess worker, TimeSpan timeout)
    {
        try
        {
            await worker.Exited.WaitAsync(timeout, _time).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private async Task<Outcome> EndedAsync(WorkerProcess worker, WorkerEndKind kind, string why)
    {
        int? exitCode = worker.Exited.IsCompleted ? await worker.Exited.ConfigureAwait(false) : null;
        DateTimeOffset? readyAt;
        bool hadJob;
        lock (_gate)
        {
            readyAt = _readyAt;
            hadJob = _jobInFlight is not null;
        }
        var end = new WorkerEnd(kind, exitCode, why);
        var text = $"the worker (pid {worker.Pid}) ended: {why}, exit code {(exitCode is { } c ? ExitText(c) : "unknown")}"
            + (end.IsStackOverflow ? " (STATUS_STACK_OVERFLOW: a query probably recursed without end)" : "");
        _log.Event("worker.ended", text);
        lock (_gate)
            _problem = text;
        if (readyAt is null)
            return FailedStart(text) with { End = end };
        return new Outcome(OutcomeKind.Ended, end, _time.GetUtcNow() - readyAt.Value, hadJob);
    }

    private Outcome FailedStart(string why)
    {
        _log.Event("worker.startFailed", why);
        lock (_gate)
            _problem = why;
        return new Outcome(OutcomeKind.FailedStart);
    }

    private void OnMessage(IpcMessage message)
    {
        switch (message)
        {
            case ReadyMessage ready:
                TaskCompletionSource readyReceived;
                lock (_gate)
                {
                    _ready = true;
                    _readyAt ??= _time.GetUtcNow();
                    _problem = null;
                    _kitVersion = ready.KitVersion;
                    _readyConnectionState = ready.State;
                    _notice = null;
                    _waitingDialog = null;
                    SetStateLocked(BridgeState.Ready);
                    readyReceived = _readyReceived;
                }
                _log.Event("worker.ready", $"kit={ready.KitVersion} state={ready.State}");
                readyReceived.TrySetResult();
                RaiseChanged();
                RaiseAvailability();
                break;

            case StateMessage state:
                bool cleared;
                lock (_gate)
                {
                    _connection = state;
                    if (state is { State: ConnectionState.Attached, SwPid: { } attachedPid, SwStart: { } attachedStart })
                        _lastAttached = (attachedPid, attachedStart);
                    if (state.State != ConnectionState.Attached)
                        _status = null;
                    cleared = UpdateLeftOpenLocked(state);
                }
                _log.Event("worker.state", $"{state.State} pid={state.SwPid?.ToString(CultureInfo.InvariantCulture) ?? "-"} revision={state.Revision ?? "-"}");
                RaiseChanged();
                if (cleared)
                    RaiseAvailability();
                break;

            case StatusMessage status:
                lock (_gate)
                    _status = status;
                RaiseChanged();
                break;

            case RecoveryMessage recovery:
                OnRecovery(recovery);
                break;

            case PhaseMessage phase:
                PhaseReceived?.Invoke(phase);
                break;

            case ResultMessage result:
                bool noticeCleared;
                lock (_gate)
                {
                    if (_jobInFlight == result.JobId)
                        _jobInFlight = null;
                    noticeCleared = _notice is not null;
                    _notice = null;
                }
                if (noticeCleared)
                    RaiseChanged(); // the tray drops the "past its deadline" notice
                ResultReceived?.Invoke(result);
                break;

            case HeartbeatMessage or ProgressMessage or InstancesMessage:
                // Phase B's worker messages (SPEC/02 §4.1): the watchdog and deadlines (batch B4), progress
                // notifications (B4) and the instance menu and pins (B3) consume them; until then they are
                // read and set aside, every second while a job runs, so they are not logged.
                break;

            case SelectionResultMessage selected:
                // The tray and the Debug pin/allow commands wait for it (B3); until then it is logged.
                _log.Event("worker.selectionResult", selected.Applied
                    ? $"applied; attached to {(selected.Attached is { } on ? $"PID {on.Pid}" : "no SolidWorks")}"
                    : $"refused: {selected.Reason}");
                break;

            default:
                _log.Event("worker.unexpectedMessage", message.GetType().Name);
                break;
        }
    }

    private void OnRecovery(RecoveryMessage recovery)
    {
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            switch (recovery.Stage)
            {
                case RecoveryStage.Waiting:
                    _startClock?.Pause(now);
                    SetStateLocked(BridgeState.WaitingForSolidWorks, recovery.Since);
                    break;
                case RecoveryStage.Replaying:
                    _startClock?.Pause(now);
                    SetStateLocked(BridgeState.Recovering, recovery.Since);
                    break;
                case RecoveryStage.LeftOpen:
                    // left_open lasts until another SolidWorks attaches or Retry: not a slow start.
                    _startClock?.Pause(now);
                    _leftOpen = true;
                    _leftOpenInstance = _connection is { State: ConnectionState.Attached, SwPid: { } pid, SwStart: { } start } ? (pid, start) : null;
                    SetStateLocked(BridgeState.LeftOpen, recovery.Since);
                    break;
                case RecoveryStage.Done:
                    _startClock?.Resume(now);
                    // Recovered: nothing is left open, whatever an earlier recovery left (SPEC/01 §5.4).
                    // Before ready, ready follows (the compiler's warm-up may still be going on); after
                    // it (a replay at a later attach), the worker takes jobs again.
                    if (_leftOpen)
                        _log.Event("worker.leftOpenCleared", "a replay finished: nothing is left open");
                    _leftOpen = false;
                    _leftOpenInstance = null;
                    if (_ready)
                        SetStateLocked(BridgeState.Ready, recovery.Since);
                    else if (_state == BridgeState.WaitingForSolidWorks)
                        SetStateLocked(BridgeState.Recovering, recovery.Since);
                    break;
            }
            if (recovery.Stage is RecoveryStage.Done or RecoveryStage.LeftOpen)
                _recoveryReport = recovery.Report; // each recovery's own report, none included
            _recoveryStage = recovery.Stage;
            _waitingDialog = recovery.Stage == RecoveryStage.Waiting ? recovery.Dialog : null;
        }
        _log.Event("worker.recovery", $"{recovery.Stage} since {recovery.Since:O}{(recovery.Dialog is { } dialog ? $"; a SolidWorks dialog is up: '{dialog}'" : "")}{(recovery.Report is { } said ? $"; reported: {said}" : "")}");
        RaiseChanged();
        RaiseAvailability();
        _commands.Writer.TryWrite(Command.Wake); // the ready clock changed
    }

    // Holds _gate. left_open lasts until a SolidWorks other than the one left open attaches (SPEC/01 §5.4).
    private bool UpdateLeftOpenLocked(StateMessage state)
    {
        if (!_leftOpen || state is not { State: ConnectionState.Attached, SwPid: { } pid, SwStart: { } start })
            return false;
        if (_leftOpenInstance is null)
        {
            _leftOpenInstance = (pid, start); // the instance the worker was left open on
            return false;
        }
        if (_leftOpenInstance == (pid, start))
            return false;
        _leftOpen = false;
        _leftOpenInstance = null;
        if (_ready)
            SetStateLocked(BridgeState.Ready);
        _log.Event("worker.leftOpenCleared", $"another SolidWorks attached (pid {pid})");
        return true;
    }

    // Holds _gate. The state the outside sees: left_open holds over a ready worker.
    private BridgeState EffectiveStateLocked() =>
        _state == BridgeState.Ready && _leftOpen ? BridgeState.LeftOpen : _state;

    private void SetState(BridgeState state, bool keepProblem = true)
    {
        lock (_gate)
        {
            SetStateLocked(state);
            if (!keepProblem)
                _problem = null;
        }
        RaiseChanged();
        RaiseAvailability();
    }

    // Holds _gate.
    private void SetStateLocked(BridgeState state, DateTimeOffset? since = null)
    {
        if (_state == state && since is null)
            return;
        _state = state;
        _since = since ?? _time.GetUtcNow();
    }

    private async Task<Command> WaitAsync(TimeSpan delay)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        timeout.CancelAfter(delay);
        try
        {
            while (await _commands.Reader.WaitToReadAsync(timeout.Token).ConfigureAwait(false))
            {
                while (_commands.Reader.TryRead(out var command))
                {
                    if (command.Kind is CommandKind.Stop or CommandKind.Retry)
                        return command;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // the delay is over
        }
        return Command.Wake;
    }

    private async Task<Command> WaitForRetryAsync()
    {
        while (true)
        {
            try
            {
                var command = await _commands.Reader.ReadAsync(_stop.Token).ConfigureAwait(false);
                if (command.Kind is CommandKind.Stop or CommandKind.Retry)
                    return command;
            }
            catch (OperationCanceledException)
            {
                return Command.Stop;
            }
        }
    }

    private void RaiseAvailability() => Raise(AvailabilityChanged, "availability");

    private void RaiseChanged() => Raise(Changed, "changed");

    private void Raise(Action? handler, string what)
    {
        try
        {
            handler?.Invoke();
        }
#pragma warning disable CA1031 // A listener must not break the supervisor.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _log.Event("worker.listenerFailed", $"{what}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private static string ExitText(int code) => string.Create(CultureInfo.InvariantCulture, $"{code} (0x{code:X8})");

    private enum OutcomeKind
    {
        FailedStart,
        Ended,
        Replaced,
        Stopped,
    }

    /// <param name="Kind">How the worker's run ended.</param>
    /// <param name="End">How the process ended, when it did.</param>
    /// <param name="Uptime">How long it had been ready.</param>
    /// <param name="HadJob">Whether a job was in flight when it ended.</param>
    /// <param name="Stage">The last recovery stage it reported, if any.</param>
    private sealed record Outcome(OutcomeKind Kind, WorkerEnd? End = null, TimeSpan Uptime = default, bool HadJob = false, RecoveryStage? Stage = null);

    private enum CommandKind
    {
        Wake,
        Stop,
        Retry,
        Kill,
    }

    private sealed record Command(CommandKind Kind, JobId? JobId = null)
    {
        public static Command Wake { get; } = new(CommandKind.Wake);

        public static Command Stop { get; } = new(CommandKind.Stop);

        public static Command Retry { get; } = new(CommandKind.Retry);

        public static Command KillFor(JobId jobId) => new(CommandKind.Kill, jobId);
    }

    /// <summary>The ready clock: time since start, not counting recovery waiting and replaying.</summary>
    private sealed class StartClock(DateTimeOffset start)
    {
        private TimeSpan _paused;
        private DateTimeOffset? _pausedSince;

        public void Pause(DateTimeOffset now) => _pausedSince ??= now;

        public void Resume(DateTimeOffset now)
        {
            if (_pausedSince is { } since)
                _paused += now - since;
            _pausedSince = null;
        }

        /// <summary>Time left before the ready timeout; null while paused.</summary>
        public TimeSpan? Remaining(DateTimeOffset now, TimeSpan timeout)
        {
            if (_pausedSince is not null)
                return null;
            var left = timeout - (now - start - _paused);
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }
}
