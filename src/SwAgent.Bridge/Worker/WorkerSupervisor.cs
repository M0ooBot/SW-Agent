using System.IO;
using SwAgent.Core.Errors;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Slots;
using SwAgent.Bridge.Watchdog;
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
    public Func<string?>? PrerequisiteProblem { get; init; }

    /// <summary>How long a started worker has to connect to its pipe.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a started worker has to send <c>ready</c>, not counting recovery <c>waiting</c> and <c>replaying</c> (nor <c>left_open</c>, which lasts until Retry or another SolidWorks).</summary>
    public TimeSpan ReadyTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>How long a worker asked to shut down has to exit.</summary>
    public TimeSpan ShutdownWait { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a stop with a job in flight waits for the job's result after its <c>cancel</c> (SPEC/02 §6), not counting
    /// time a dialog holds the call (after a hold ends, this long again), before it kills the worker.
    /// </summary>
    public TimeSpan StopJobWait { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a stop waits for the supervisor's loop to take the Stop command (it may be finishing a step first: a
    /// connect, a kill's grace, the stop of a worker), not counting time a dialog holds a call; null: the longest such
    /// step (<see cref="ConnectTimeout"/>, <see cref="StopJobWait"/> and <see cref="ShutdownWait"/>, with 5 s to spare).
    /// Once the loop has taken it, the stop is awaited with no limit.
    /// </summary>
    public TimeSpan? StopPickupWait { get; init; }

    /// <summary>How long a kill has to end the worker before SW-Agent gives up on it, the worker taken to be running still.</summary>
    public TimeSpan KillExitWait { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The waits before each restart; their count is the restart cap.</summary>
    public IReadOnlyList<TimeSpan> RestartBackoff { get; init; } = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];

    /// <summary>A worker that ends idle (no job in flight, not killed for a deadline) sooner than this after <c>ready</c> counts as a failed start.</summary>
    public TimeSpan StableUptime { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// After a dialog that held the call closes, how long a deadline kill still waits (SPEC/02 §5.3's grace): a kill decided
    /// just before the call was found held gets the same 30 s the scheduler gives a hold that ends past a deadline.
    /// </summary>
    public TimeSpan HoldGrace { get; init; } = Job.HoldGrace;

#if DEBUG
    /// <summary>
    /// Tests only (Debug builds): awaited after a job is marked in flight and before its run is written, to hold the moment
    /// a stop or a cancel can come between the two. Null in the product; a Release build has no such hook.
    /// </summary>
    public Func<JobId, Task>? BeforeRunSent { get; init; }

    /// <summary>Tests only: simulates a transport failure after a run frame might have reached the worker.</summary>
    public Func<JobId, bool>? ForceRunWriteFailure { get; init; }

    /// <summary>Tests only: thrown from the kill of a worker, after its processes were ended.</summary>
    public Action? AfterKill { get; init; }

    /// <summary>Tests only: true for a kill that Windows accepts and that ends nothing.</summary>
    public Func<bool>? SpareOnKill { get; init; }
#endif

    /// <summary>A start that is not recovering and has sent nothing this long after it started is reported <c>starting</c>, "SolidWorks is not answering" (SPEC/01 §5.4).</summary>
    public TimeSpan NotAnsweringAfter { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>For this long after waiting for SolidWorks begins, a call waits (its 5 s) instead of being answered <c>sw_busy</c> at once: most waits end in milliseconds.</summary>
    public TimeSpan WaitingWaitableFor { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>What the bridge knows of the slot's worker, for <c>sw_status</c>, <c>status.json</c> and the tray.</summary>
/// <param name="State">The bridge state.</param>
/// <param name="Since">Since when.</param>
/// <param name="Problem">The last start failure or why the worker ended, when it matters.</param>
/// <param name="Notice">Something the user should know while the state lasts (a deadline the switched-off kill could not enforce).</param>
/// <param name="WorkerPid">The worker's process id.</param>
/// <param name="KitVersion">The worker's Kit version, from <c>ready</c>.</param>
/// <param name="ConnectionState">The worker's SolidWorks connection state: from the last <c>state</c>, else from <c>ready</c>; null before either.</param>
/// <param name="Connection">The last <c>state</c>, with the SolidWorks process and revision.</param>
/// <param name="Status">The last <c>status</c> read while attached (documents); null while not attached.</param>
/// <param name="Answer">The slot's row of SPEC/02 §5.1's table: its connection state and what a call gets.</param>
/// <param name="Dialog">While waiting for SolidWorks: the dialog replay is holding for, as the worker saw it.</param>
/// <param name="RecoveryReport">What the last recovery found and left alone on purpose (documents that look stray, entries too old), for the user; null when nothing.</param>
/// <param name="Selection">The slot's instance choice as the worker has it or will get it (pin, exclusions, Debug allow list).</param>
/// <param name="PinWaitingFor">The pinned instance the slot waits for while it is not usable (SPEC/02 §9.2), or null.</param>
/// <param name="Instances">The worker's last <c>instances</c> report; it outlives the worker that sent it.</param>
/// <param name="PrivateBytes">The worker's private bytes from its last <c>status</c> (attached or not), a recycle input (SPEC/02 §8).</param>
/// <param name="ScriptsLoaded">The packaged scripts the worker has loaded, from its last <c>status</c>.</param>
/// <param name="SelectionPending">A change of the instance choice has not been answered by a worker yet (on its way, or, in <c>start_failed</c>, kept for the next start).</param>
/// <param name="ReadyAt">When the current worker sent <c>ready</c>, or null while it has not.</param>
/// <param name="UserDialog">A dialog the user opened is up and no call is held (SPEC/02 §5.1); it changes no row.</param>
/// <param name="NotResponding">The attached SolidWorks' main window is hung (SPEC/02 §5.2); it changes no row.</param>
/// <param name="RunningJob">The job the worker runs, or null (tray Stop now is shown while there is one).</param>
/// <param name="KillWaitsFor">A kill waits for this dialog to close first (SPEC/02 §6), or null.</param>
/// <param name="WriteCapabilities">Executable write routes from the current worker's ready message.</param>
/// <param name="WorkerGeneration">The current worker's unique private pipe generation.</param>
/// <param name="HoldOffStage">The stage governing the current input-hold deadline.</param>
/// <param name="HoldOffDeadline">The reported expiry of the active input hold.</param>
/// <param name="Health">The health history of the attached (or last attached) SolidWorks (issue #12); null reads as nothing seen.</param>
/// <param name="HoldOffPausedRemaining">The time remaining when the active hold's clock is paused.</param>
/// <param name="StopNowPending">An owned-document act is waiting to finish after cooperative cancellation.</param>
/// <param name="CanForceStop">The current guarded act can accept confirmation for Force stop.</param>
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
    SlotAnswer Answer,
    string? Dialog = null,
    string? RecoveryReport = null,
    SelectionMessage? Selection = null,
    InstanceRef? PinWaitingFor = null,
    InstancesMessage? Instances = null,
    long PrivateBytes = 0,
    int ScriptsLoaded = 0,
    bool SelectionPending = false,
    DateTimeOffset? ReadyAt = null,
    SeenDialog? UserDialog = null,
    bool NotResponding = false,
    JobId? RunningJob = null,
    SeenDialog? KillWaitsFor = null,
    IReadOnlyList<string>? WriteCapabilities = null,
    string? WorkerGeneration = null,
    DateTimeOffset? HoldOffDeadline = null,
    HealthReport? Health = null,
    TimeSpan? HoldOffPausedRemaining = null,
    bool StopNowPending = false,
    bool CanForceStop = false,
    string? HoldOffStage = null)
{
    /// <summary>The dialog of SPEC/02 §5.1 rows 4 and 10 (connection <c>modal_dialog</c>): holding recovery or the running call, or (row 1) the one a stop waits for; else null.</summary>
    public SeenDialog? ModalDialog => Answer.Dialog;

    /// <summary>What the state means for the agent and the tray: the <c>what</c> of <c>sw_busy</c> (SPEC/02 §5.1).</summary>
    public string What => Answer.What;

    /// <summary>The instance the user pinned, or null.</summary>
    public InstanceRef? Pinned => Selection?.Pinned;

    /// <summary>The SolidWorks the worker is attached to, or null.</summary>
    public InstanceRef? Attached => Connection is { State: Core.Ipc.ConnectionState.Attached, SwPid: { } pid, SwStart: { } start } ? new InstanceRef(pid, start) : null;
}

/// <summary>The outcome of a change of the slot's instance choice (<see cref="WorkerSupervisor.ChangeSelectionAsync"/>).</summary>
/// <param name="Applied">The worker works by the new choice, or (with <paramref name="AtNextStart"/>) the choice is kept for the next worker.</param>
/// <param name="Reason">Why it was not applied, or what <paramref name="AtNextStart"/> means for the user.</param>
/// <param name="Attached">The SolidWorks the worker is attached to afterwards, when it said.</param>
/// <param name="AtNextStart">No worker runs to apply it (<c>start_failed</c>): it is kept and goes to the next worker on its command line.</param>
internal sealed record SelectionOutcome(bool Applied, string? Reason = null, InstanceRef? Attached = null, bool AtNextStart = false)
{
    /// <summary>The choice is kept for the next start (SPEC/02 §9.2): no worker runs to take it now.</summary>
    public static SelectionOutcome NextStart { get; } = new(true, "the SolidWorks worker failed to start; the choice applies at the next start (tray Retry)", AtNextStart: true);

    /// <summary>The worker's answer.</summary>
    /// <param name="result">The worker's <c>selectionResult</c>.</param>
    /// <returns>The outcome.</returns>
    public static SelectionOutcome From(SelectionResultMessage result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return new(result.Applied, result.Reason, result.Attached);
    }
}

/// <summary>
/// The worker's lifecycle (SPEC/01 §5.1, §5.4; DESIGN.md §4.1, §7.4): starts the worker in the
/// kill-on-close job with its private pipe, waits for <c>ready</c> (60 s, not counting recovery
/// <c>waiting</c> and <c>replaying</c>), mirrors its <c>state</c>, <c>status</c> and <c>recovery</c>
/// messages, restarts it when it ends (restart cap: 2 s, 10 s, 30 s, then <c>start_failed</c> until
/// tray Retry), replaces it on tray Retry in <c>left_open</c>, and stops it when the bridge quits. It is the
/// scheduler's <see cref="IWorkerPort"/>. Worker kills are behind <see cref="KillGate"/>. It takes the slot watchdog's
/// findings (<see cref="OnWatchdog"/>) and the running job's heartbeats, and from them knows whether a dialog holds the
/// call (SPEC/02 §5.3): every kill (a deadline, tray Stop now, a worker that will not shut down, Quit) waits for such a
/// dialog to close first (SPEC/02 §6), telling the user which one.
/// </summary>
internal sealed class WorkerSupervisor : IWorkerPort, IAsyncDisposable
{
    private const string ShuttingDown = "SW-Agent is shutting down";
    private readonly Lock _gate = new();
    private readonly SupervisorOptions _options;
    private readonly IProcessJob? _job;
    private readonly IBridgeLog _log;
    private readonly TimeProvider _time;
    private readonly Channel<Command> _commands = Channel.CreateUnbounded<Command>();
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _stopGate = new();
    private Task? _loop;
    private Task? _stopTask; // guarded by _stopGate: every caller of StopAsync awaits the one stop
    private volatile bool _loopEnded; // commands written from now on are answered by their writer
    private long _holdWaitEnded; // Stopwatch timestamp: when a stop or a kill last stopped waiting for a dialog (0: never)
    private readonly TaskCompletionSource _stopTaken = new(TaskCreationOptions.RunContinuationsAsynchronously); // the loop works on the Stop

    // Guarded by _gate.
    private BridgeState _state = BridgeState.Starting;
    private DateTimeOffset _since;
    private string? _problem;
    private string? _notice;
    private WorkerProcess? _worker;
    private DateTimeOffset? _holdOffDeadline;
    private bool _workerSupportsJobClock;
    private bool _jobFollowsBridgeClock;
    private bool _jobClockRenewalStopped;
    private JobClockMessage? _schedulerClock;
    private JobClockMessage? _sentClock;
    private Task<bool>? _clockSend;
    private (DateTimeOffset Deadline, bool Paused)? _lateClock;
    private long _clockRevision;

    private static readonly TimeSpan ClockRenewal = TimeSpan.FromSeconds(2);

    // Task.Delay drops fractions of a millisecond: a shorter wait is over before it begins, and a loop that waits for a moment
    // still ahead would turn without ever yielding.
    private static readonly TimeSpan ShortestWait = TimeSpan.FromMilliseconds(1);

    private const string KillFailedText = "SW-Agent could not stop its worker process";

    // How long a kill that reported a failure is given to show that the worker ended all the same.
    private static readonly TimeSpan KillCheck = TimeSpan.FromSeconds(5);
    private IReadOnlyList<string>? _writeCapabilities;
    private bool _ready;
    private DateTimeOffset? _readyAt;
    private TaskCompletionSource _readyReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private StartClock? _startClock;
    private string? _kitVersion;
    private ConnectionState? _readyConnectionState;
    private StateMessage? _connection;
    private StatusMessage? _status;
    private JobId? _jobInFlight;
    private TrayStopMode _trayStopMode;
    private ActStop? _actStop;
    private JobId? _killingActJob;
    private bool _inputHeldAtActKill;
    private bool _inputMayHaveBeenReleased;
    private DateTimeOffset? _holdObservedAt;
    private DateTimeOffset? _observedHoldDeadline;
    private bool _leftOpen;
    private (int Pid, DateTimeOffset Start)? _leftOpenInstance;
    private RunDispatch? _runSent; // the last run sent or being sent; Sent completes once it is written or failed
    private RecoveryMessage? _leftOpenBy; // the worker's left_open message: why (row 3's text follows from it)
    private DateTimeOffset _startedAt;
    private RecoveryStage? _recoveryStage;
    private string? _waitingDialog;
    private string? _recoveryReport;
    private (int Pid, DateTimeOffset Start)? _lastAttached;
    private volatile bool _killedAtStop;
    private volatile bool _lostJobAtStop;
    private (JobId Job, WorkerEndKind Kind, bool InputHeld)? _kill; // the kill of this worker with that job in flight
    private ResultMessage? _resultDuringKill; // a result set aside because a kill had claimed its job
    private string? _killFailure; // why the last kill left the worker running; read by the loop that asked for it
    private ConnectionState? _lastKnownConnection;
    private SelectionMessage _selection;
    private long _selectionVersion;
    private long _launchedVersion;
    private long _sentVersion;
    private long _answeredVersion;
    private readonly SelectionPairing _pairing = new(); // the seqs sent to the current worker and not answered yet
    private readonly List<(long Version, TaskCompletionSource<SelectionOutcome> Done)> _selectionWaiters = [];
    private bool _connected;
    private InstancesMessage? _instances;
    private long _privateBytes;
    private int _scriptsLoaded;
    private string? _recycleRequested;
    private bool _recycleQueued; // a Recycle command is in the queue: at most one at a time
    private volatile bool _stopRequested;
    private readonly List<(WorkerProcess? Of, TaskCompletionSource<string?> Done)> _recycleWaiters = []; // each with the worker it asked to recycle
    private WorkerProcess? _previous;
    private JobId? _markerJob;
    private Heartbeat? _heartbeat; // the running job's last
    private WatchdogReport _watch;
    // Issue #12: what the watchdog and job results said about each SolidWorks; a process that no longer runs is dropped.
    // The worker's reason (SPEC/02 §9.1) for a SolidWorks that is not usable because it is still starting (InstanceScanner).
    private const string StillStarting = "still starting";
    private readonly HashSet<(nint Hwnd, int Pid)> _toldDialogs = []; // SPEC/11 §14: the tray tells each window once
    private readonly Queue<(nint Hwnd, int Pid)> _toldOrder = new();
    private readonly HealthHistory _health = new(instance => Core.Processes.ProcessIdentity.IsRunning(instance.Pid, instance.Start) != false);
    private (JobId Job, InstanceRef Instance)? _jobRanOn; // the SolidWorks attached when the last job was sent, for its fault
    private bool _heldReported;
    private (nint Hwnd, DateTimeOffset Since)? _holdAnnounced;
    private JobId? _deadlineKill; // a kill decided for this job (§5.1 row 11) until the worker ends
    private bool _unresponsiveAfterKill; // a deadline kill ended the last worker; until the next one's recovery stage or ready
    private SeenDialog? _killWaitsFor;
    private TaskCompletionSource _holdChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource<string?>? _stopNowDone;

    private readonly InflightMarker? _inflight;
    private readonly SemaphoreSlim _selectionSend = new(1, 1);

    /// <summary>A supervisor; <see cref="Start"/> starts the first worker.</summary>
    /// <param name="options">The settings.</param>
    /// <param name="job">The kill-on-close job workers go into (null only in tests).</param>
    /// <param name="log">The bridge log.</param>
    /// <param name="time">The clock.</param>
    /// <param name="selection">The slot's instance choice at start (the first worker's <c>--selection</c>); none when null.</param>
    /// <param name="inflight">The slot's in-flight marker (SPEC/02 §4.1), or null for none (tests).</param>
    public WorkerSupervisor(SupervisorOptions options, IProcessJob? job, IBridgeLog log, TimeProvider time, SelectionMessage? selection = null, InflightMarker? inflight = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _job = job;
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _since = time.GetUtcNow();
        _selection = selection ?? SelectionMessage.None;
        _selection.Validate();
        _inflight = inflight;
        _watch = WatchdogReport.None(_since);
    }

    /// <summary>The slot this supervisor's workers serve.</summary>
    public Core.SlotId Slot => _options.Launch.Slot;

    /// <summary>Raised for each <c>instances</c> report (SPEC/02 §9.1), on the reading thread.</summary>
    public event Action<InstancesMessage>? InstancesReceived;

    /// <summary>Raised for each <c>status</c> (the recycle inputs, SPEC/02 §8), on the reading thread.</summary>
    public event Action<StatusMessage>? StatusReceived;

    /// <summary>Raised for each <c>state</c> (the exclusions between slots, SPEC/02 §3.3), on the reading thread.</summary>
    public event Action<StateMessage>? StateReceived;

    /// <inheritdoc/>
    public event Action? AvailabilityChanged;

    /// <inheritdoc/>
    public event Action<PhaseMessage>? PhaseReceived;

    /// <inheritdoc/>
    public event Action<StageMessage>? StageReceived;
    public event Action<RunStartedMessage>? RunStarted;

    /// <inheritdoc/>
    public event Action<ResultMessage>? ResultReceived;

    /// <inheritdoc/>
    public event Action<WorkerEnd>? WorkerEnded;

    /// <summary>Raised when the state, connection, status or running job changes (for the tray).</summary>
    public event Action? Changed;

    /// <inheritdoc/>
    public event Action<ProgressMessage>? ProgressReceived;

    /// <inheritdoc/>
    public event Action<FindingMessage>? FindingReceived;

    /// <summary>Raised with a line for the user's tray balloon: a dialog holding a call, a kill waiting for a dialog (SPEC/02 §5.3, §6).</summary>
    public event Action<string>? Notice;

    /// <summary>Raised when what the watchdog should watch, or how often, may have changed (a job sent or ended, an attach, a recovery stage).</summary>
    public event Action? WatchTargetChanged;

    /// <summary>
    /// Decides a requested boundary for the reserved job by its deadline, returning a refusal, or null once the stage is durable
    /// (DESIGN.md §12.3).
    /// </summary>
    public Func<WriteBoundaryRequest, WriteBoundaryDeadline, string?>? CommitWriteBoundary { get; set; }
    internal Action<RunMessage, string>? RunDispatching { get; set; }

    /// <inheritdoc/>
    public string? NotRunningReason
    {
        get
        {
            lock (_gate)
            {
                // SPEC/02 §9.3: every SolidWorks the worker sees is unreachable for elevation.
                return ElevationNotes.EveryoneMismatched(_instances) ? Win32.Processes.ElevationClassifier.ElevationMismatch : null;
            }
        }
    }

    /// <summary>The newest instance choice sent to the connected worker (tests wait for a send before the next change).</summary>
    internal long SentSelectionVersion
    {
        get
        {
            lock (_gate)
                return _sentVersion;
        }
    }

    /// <summary>Whether a kill waits for a SolidWorks dialog to close (SPEC/02 §6).</summary>
    public bool KillWaitsForDialog
    {
        get
        {
            lock (_gate)
                return _killWaitsFor is not null;
        }
    }

    /// <summary>
    /// What the slot's watchdog should watch now (SPEC/02 §5.2): the SolidWorks the worker reports attached, else the one
    /// recovery waits for; fast while a job runs or recovery holds. Null when there is none.
    /// </summary>
    /// <returns>The target.</returns>
    public WatchTarget? WatchTarget()
    {
        lock (_gate)
        {
            var state = EffectiveStateLocked();
            var recovering = state is BridgeState.Recovering or BridgeState.WaitingForSolidWorks;
            if (_connection is { State: ConnectionState.Attached, SwPid: { } pid, SwStart: { } start })
                return new WatchTarget(pid, start, _jobInFlight is not null || recovering);
            return recovering && _lastAttached is { } last ? new WatchTarget(last.Pid, last.Start, true) : null;
        }
    }

    /// <summary>
    /// The SolidWorks processes starting that the slot's watchdog looks at (SPEC/11 §14): each process in the worker's last
    /// <c>instances</c> report (which holds only what the slot's choice allows) that is still starting (not registered yet,
    /// or registered with its start-up not completed), with its start time; not the attached one. A process that has
    /// started but refused the attach is not one: a box over its frame is the user's. While a pin is set, only the pinned
    /// process is reported; the others are watched beside it, for known messages only.
    /// </summary>
    /// <returns>The processes.</returns>
    public StartingTargets StartingTargets()
    {
        lock (_gate)
        {
            if (_instances is not { } instances)
                return Watchdog.StartingTargets.None;
            var attached = _connection is { State: ConnectionState.Attached, SwPid: { } pid } ? pid : (int?)null;
            List<InstanceRef> starting = [.. instances.List
                .Where(i => !i.Usable && i.Pid != attached && i.Start is not null && i.Reason == StillStarting)
                .Select(i => new InstanceRef(i.Pid, i.Start!.Value))];
            if (_selection.Pinned is not { } pin)
                return new(starting, []);
            return new([.. starting.Where(i => i == pin)], [.. starting.Where(i => i != pin)]);
        }
    }

    /// <summary>
    /// What the acknowledger did with a dialog of a watched SolidWorks (SPEC/11 §14): a known informational dialog pressed is
    /// recorded in that SolidWorks' health history and told in the tray; a dialog that holds a starting SolidWorks the slot
    /// reports and was left alone is told in the tray, as the user is the one to answer it. Each window is told once.
    /// </summary>
    /// <param name="done">The outcome.</param>
    public void OnDialogAcknowledged(DialogAcknowledgement done)
    {
        ArgumentNullException.ThrowIfNull(done);
        HealthWarning? recorded = null;
        bool first;
        lock (_gate)
        {
            if (done.Acknowledged)
                recorded = _health.RecordAcknowledged(new InstanceRef(done.Pid, done.Start), done);
            first = _toldDialogs.Add((done.Hwnd, done.Pid));
            if (first)
            {
                _toldOrder.Enqueue((done.Hwnd, done.Pid));
                while (_toldOrder.Count > 64)
                    _toldDialogs.Remove(_toldOrder.Dequeue());
            }
        }
        var text = done.Text is { } said ? $" It said: {said}" : "";
        if (recorded is not null)
        {
            LogHealth(recorded);
            if (first)
            {
                var notice = done.Entry?.Notice is { } note ? $" {note}" : "";
                Tell(string.Create(CultureInfo.InvariantCulture, $"SW-Agent clicked {done.Pressed} on “{done.Title}” (SolidWorks PID {done.Pid}, a known informational message).{notice}{text}"));
            }
            RaiseChanged();
        }
        else if (first && done.Starting && !done.Reason.StartsWith("the dialog is gone", StringComparison.Ordinal))
        {
            Tell(string.Create(CultureInfo.InvariantCulture,
                $"SolidWorks (PID {done.Pid}) is waiting for an answer to “{done.Title}” before it can finish starting. SW-Agent answers only known informational messages: please answer it in SolidWorks.{text}"));
        }
    }

    /// <summary>The slot watchdog's findings (SPEC/02 §5.2), when they change.</summary>
    /// <param name="report">What it saw.</param>
    public void OnWatchdog(WatchdogReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        bool changed;
        IReadOnlyList<HealthWarning> health;
        lock (_gate)
        {
            changed = !report.SameAs(_watch);
            _watch = report;
            if (changed)
                PulseHoldLocked();
            health = _health.Observe(report);
        }
        foreach (var warning in health)
            LogHealth(warning);
        RefreshHold();
        if (!changed && health.Count == 0)
            return;
        RaiseChanged();
        RaiseAvailability(); // rows 4 and 10 carry the dialog
    }

    /// <summary>
    /// The crash and hang reports Windows logged for the watched SolidWorks (issue #12): kept in the health history; a
    /// crash report is also told to the user, who is the one to save and restart.
    /// </summary>
    /// <param name="reports">The new reports, from the slot's event-log watch.</param>
    public void OnAppEvents(IReadOnlyList<AppEvent> reports)
    {
        ArgumentNullException.ThrowIfNull(reports);
        var recorded = new List<HealthWarning>();
        HealthWarning? crash = null;
        lock (_gate)
        {
            foreach (var report in reports)
            {
                if (_health.RecordAppEvent(report) is { } warning)
                    recorded.Add(warning);
            }
            // One incident, one notice: a fault told already for the same moment is the same crash.
            crash = recorded.FirstOrDefault(w => w.Kind == HealthKind.Crash && !(_health.Instance is { } shown && _health.HasNear(shown, HealthKind.Fault, w.At, SameIncident)));
        }
        if (recorded.Count == 0)
            return;
        foreach (var warning in recorded)
            LogHealth(warning);
        if (crash is not null)
            Tell(string.Create(CultureInfo.InvariantCulture, $"Windows logged a crash of SolidWorks (PID {crash.Pid}); it may keep running damaged. Save your work and restart SolidWorks."));
        RaiseChanged();
    }

    /// <inheritdoc/>
    public HoldState HoldOf(JobId jobId)
    {
        RefreshHold();
        lock (_gate)
        {
            var hold = HoldLocked();
            return _jobInFlight == jobId ? hold : hold with { Held = false };
        }
    }

    /// <summary>
    /// Tray Stop now asks owned-document acts to cancel cooperatively before stopping the worker.
    /// Other jobs retain the immediate-stop behavior in SPEC/02 §6. A dialog holding the call delays a kill.
    /// </summary>
    /// <param name="jobId">The running job.</param>
    /// <param name="workerGeneration">The generation displayed with the tray action, when available.</param>
    /// <returns>Null once the worker has been stopped (or the job ended by itself meanwhile); else why not.</returns>
    public Task<string?> StopNowAsync(JobId jobId, string? workerGeneration = null) =>
        RequestTrayStop(jobId, workerGeneration, force: false);

    /// <summary>Forces the exact confirmed act to stop, subject to the SolidWorks dialog hold.</summary>
    public Task<string?> ForceStopAsync(JobId jobId, string workerGeneration)
    {
        ArgumentException.ThrowIfNullOrEmpty(workerGeneration);
        return RequestTrayStop(jobId, workerGeneration, force: true);
    }

    private Task<string?> RequestTrayStop(JobId jobId, string? generation, bool force)
    {
        if (!_options.KillEnabled)
            return Task.FromResult<string?>("stopping the worker by force is switched off");
        if (_stopRequested)
            return Task.FromResult<string?>(ShuttingDown); // the stop sees to the worker: a Stop now behind it would never be read
        TaskCompletionSource<string?> done;
        lock (_gate)
        {
            if (_jobInFlight != jobId || _worker is null || generation is not null && generation != _worker.PipeName)
                return Task.FromResult<string?>("no call is running");
            if (force && _trayStopMode == TrayStopMode.Legacy)
                return Task.FromResult<string?>("no write act is running");
            if (_actStop is { } pending)
            {
                done = pending.Done;
                if (force && pending.Force.TrySetResult())
                    PulseHoldLocked();
            }
            else
            {
                done = new(TaskCreationOptions.RunContinuationsAsynchronously);
                if (_trayStopMode != TrayStopMode.Legacy)
                {
                    _actStop = new ActStop(done, _trayStopMode == TrayStopMode.OwnedDocumentAct);
                    if (force)
                    {
                        _actStop.Force.TrySetResult();
                        PulseHoldLocked(); // a deadline kill may already be waiting on this dialog
                    }
                }
                _commands.Writer.TryWrite(Command.StopNowFor(jobId, _worker, done, _actStop));
            }
        }
        RaiseChanged();
        if (_loopEnded)
            AnswerQueuedCommands(ShuttingDown); // the loop ended between the check and the write: nobody reads it
        return done.Task;
    }

    /// <inheritdoc/>
    public WorkerAvailability Availability
    {
        get
        {
            lock (_gate)
                return AnswerLocked().ToAvailability(_since);
        }
    }

    /// <summary>What the bridge knows now.</summary>
    /// <returns>The snapshot.</returns>
    public SupervisorSnapshot Snapshot()
    {
        lock (_gate)
        {
            var state = EffectiveStateLocked();
            var answer = AnswerLocked();
            var userDialog = _watch is { Starting: false, Dialog: { } up } && answer.Dialog is null ? up : null; // up, holding no call (SPEC/02 §5.1)
            var activeHold = _jobInFlight is not null && _worker is not null ? _holdOffDeadline : null;
            var clock = activeHold is not null && _jobFollowsBridgeClock ? _sentClock : null;
            return new(state, _since, _problem, _notice, _worker?.Pid, _kitVersion, _connection?.State ?? _readyConnectionState, _connection, _status,
                answer, state == BridgeState.WaitingForSolidWorks ? _waitingDialog : null, _recoveryReport, _selection, PinWaitLocked(), _instances,
                _privateBytes, _scriptsLoaded, _selectionVersion > _answeredVersion, _readyAt, userDialog, _watch.Hung && _watch.Pid is not null,
                _jobInFlight, _killWaitsFor, _writeCapabilities, _worker?.PipeName,
                clock?.EffectiveDeadline ?? activeHold, _health.Report(_time.GetUtcNow()),
                clock is { Paused: true } ? clock.EffectiveDeadline - clock.SampledAt : null,
                _jobInFlight is not null && _actStop is { Cooperative: true } pending && !pending.Force.Task.IsCompleted,
                _options.KillEnabled && !_stopRequested && _jobInFlight is not null && _trayStopMode != TrayStopMode.Legacy &&
                    _actStop?.Force.Task.IsCompleted != true, clock?.StageName);
        }
    }

    /// <summary>Starts the first worker.</summary>
    /// <param name="recoverFirst">
    /// The SolidWorks a job of the previous bridge was running in when that bridge ended (its in-flight marker,
    /// SPEC/02 §4.1): the first worker starts recovering, waiting for it; null for a plain start.
    /// </param>
    public void Start((int Pid, DateTimeOffset Start)? recoverFirst = null)
    {
        if (_loop is not null)
            throw new InvalidOperationException("The supervisor is already started.");
        if (recoverFirst is { } instance)
        {
            lock (_gate)
                _lastAttached = instance;
        }
        _loop = Task.Run(async () =>
        {
            try
            {
                await RunAsync(recoverFirst is not null).ConfigureAwait(false);
            }
            finally
            {
                // Whoever still waits on a command (a Stop now queued behind the stop) is answered: nothing reads them now.
                _loopEnded = true;
                AnswerQueuedCommands(ShuttingDown);
            }
        });
    }

    /// <summary>The slot's instance choice now (what the worker has, or gets at its next start).</summary>
    public SelectionMessage Selection
    {
        get
        {
            lock (_gate)
                return _selection;
        }
    }

    /// <summary>
    /// A change of the slot's instance choice (SPEC/02 §9): kept at once (a worker started from now on gets it on
    /// its command line) and sent to the connected worker, which applies it between jobs.
    /// </summary>
    /// <param name="selection">The new choice.</param>
    /// <returns>
    /// The outcome: the worker's <c>selectionResult</c> for it (or for a newer choice that replaced it); or, when it
    /// reached the worker on its command line instead, applied once that worker is ready; or, in <c>start_failed</c>
    /// (no worker until Retry), <see cref="SelectionOutcome.NextStart"/> at once.
    /// </returns>
    public Task<SelectionOutcome> ChangeSelectionAsync(SelectionMessage selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        selection.Validate();
        var done = new TaskCompletionSource<SelectionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        WorkerProcess? worker;
        bool deferred;
        lock (_gate)
        {
            _selection = selection;
            var version = ++_selectionVersion;
            deferred = _state == BridgeState.StartFailed && _worker is null;
            if (!deferred)
                _selectionWaiters.Add((version, done));
            worker = _connected ? _worker : null;
        }
        _log.Event("slot.selection", $"{Slot}: {Describe(selection)}{(deferred ? " (start_failed: applies at the next start)" : "")}");
        RaiseChanged();
        RaiseAvailability();
        if (deferred)
            return Task.FromResult(SelectionOutcome.NextStart);
        if (worker is not null)
            _ = SendLatestSelectionAsync(worker);
        return done.Task;
    }

    /// <summary>
    /// After the worker refused a change (it keeps the pin and allow list it had, SPEC/02 §9.2): the slot's choice
    /// becomes <paramref name="kept"/> again without sending it, unless a newer choice came meanwhile.
    /// </summary>
    /// <param name="refused">The choice the worker refused.</param>
    /// <param name="kept">The choice the worker kept.</param>
    public void KeepSelection(SelectionMessage refused, SelectionMessage kept)
    {
        ArgumentNullException.ThrowIfNull(kept);
        lock (_gate)
        {
            if (!ReferenceEquals(_selection, refused))
                return;
            _selection = kept;
            _answeredVersion = _selectionVersion; // the worker has the choice it kept: nothing is on its way
        }
        RaiseChanged();
        RaiseAvailability();
    }

    /// <summary>
    /// Recycles the worker (SPEC/02 §8): no job is sent from now on (<c>recycling</c>); once the running job's
    /// result is in, the worker is asked to shut down, waited for (30 s, then killed: the next one recovers), and
    /// only after its process has exited is the new one started. Not counted against the restart cap.
    /// </summary>
    /// <param name="why">Why, for the log (its memory, tray Restart worker).</param>
    /// <returns>Null once the new worker is ready; else why not (the worker was not ready, the new one did not start, the bridge stopped).</returns>
    public Task<string?> RecycleAsync(string why)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(why);
        var done = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        WorkerProcess? worker;
        lock (_gate)
        {
            // As StopNowAsync: once a stop is asked, nothing will answer a recycle waiter (the loop ends, or has ended, its
            // waiters). Checked under the gate the loop's EndWaiters takes, so a waiter added before the stop is always ended.
            if (_stopRequested)
                return Task.FromResult<string?>(ShuttingDown);
            var state = EffectiveStateLocked();
            // Once the old worker has gone, the recycle's request is cleared when the new worker is launched, but the
            // recycle is under way until that worker is ready (the state stays recycling): a caller then joins it too,
            // and is answered at that ready (a waiter of no worker), as one who asked while the old worker exited is.
            var starting = _recycleRequested is null && !_recycleQueued && state == BridgeState.Recycling;
            var underWay = _recycleRequested is not null || _recycleQueued || starting;
            if (!underWay && (state != BridgeState.Ready || _worker is null))
                return Task.FromResult<string?>($"the worker is not running and ready ({state.ToWire()}): {state.What()}");
            _recycleWaiters.Add((starting ? null : _worker, done));
            if (underWay)
                return done.Task; // one recycle at a time: this caller is answered with the one under way
            _recycleQueued = true;
            worker = _worker;
        }
        _commands.Writer.TryWrite(Command.RecycleFor(why, worker));
        return done.Task;
    }

    /// <summary>Whether Quit had to kill the worker (it did not exit when asked): a quit report may be due (SPEC/01 §6).</summary>
    public bool KilledAtStop => _killedAtStop;

    /// <summary>A quit ended with a job's result unread, however its worker ended.</summary>
    public bool LostJobAtStop => _lostJobAtStop;

    /// <summary>Tray Retry (SPEC/01 §5.1): in <c>start_failed</c>, start again; in <c>left_open</c>, replace the worker, which waits and replays again.</summary>
    public void Retry() => _commands.Writer.TryWrite(Command.Retry);

    /// <summary>
    /// Stops the worker and waits for the supervisor to end (the bridge is quitting): while a dialog holds the running
    /// call, after it closes (SPEC/02 §6, §11.3); then shutdown, the exit awaited, a kill if it does not exit. Every
    /// caller gets the same stop.
    /// </summary>
    /// <returns>A task that completes when the worker is gone or the wait is over.</returns>
    public Task StopAsync()
    {
        lock (_stopGate)
        {
            if (_stopTask is null)
            {
                // At once, before this returns: no worker is launched from now on, whatever the loop is doing (a recycle,
                // a restart wait), and a Stop now asked from now on is answered at once.
                _stopRequested = true;
                _commands.Writer.TryWrite(Command.Stop);
                _stopTask = Task.Run(StopCoreAsync);
            }
            return _stopTask;
        }
    }

    // Until the loop takes the Stop command, a limit: the longest step it may be finishing first (a connect, a deadline
    // kill's grace, the stop of a worker), extended while a kill waits for a dialog or has just stopped waiting for one.
    // Once the loop has taken it, the stop (its cancel and job wait, a dialog that holds the call, shutdown, the exit
    // wait, the kill) is awaited with no limit, so DisposeAsync, and the bridge's end after it, never run beside it.
    private async Task StopCoreAsync()
    {
        if (_loop is { } loop)
        {
            var budget = _options.StopPickupWait ?? _options.ConnectTimeout + _options.StopJobWait + _options.ShutdownWait + TimeSpan.FromSeconds(5);
            var pickedUp = Task.WhenAny(loop, _stopTaken.Task);
            var taken = true;
            while (true)
            {
                try
                {
                    await pickedUp.WaitAsync(budget).ConfigureAwait(false);
                    break;
                }
                catch (TimeoutException)
                {
                    // A kill queued ahead of the Stop waits for its dialog with no limit (SPEC/02 §6), then its grace.
                    var ended = Interlocked.Read(ref _holdWaitEnded);
                    if (KillWaitsForDialog || (ended != 0 && Stopwatch.GetElapsedTime(ended) < budget))
                        continue;
                    _log.Event("worker.stopTimedOut", "the supervisor did not take the stop in time; the job object ends the worker with the bridge");
                    taken = false;
                    break;
                }
            }
            if (taken)
                await loop.ConfigureAwait(false);
            else
            {
                // The loop will not judge the job in flight in time: report it lost, or the quit would wait for it for ever.
                WorkerProcess? worker;
                lock (_gate)
                    worker = _worker;
                if (worker is not null && LostJob(worker) is { } end)
                    WorkerEnded?.Invoke(end);
            }
        }
        await _stop.CancelAsync().ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        EndWaiters(ShuttingDown);
        if (_loop is { IsCompleted: false })
            return; // it never took the Stop (worker.stopTimedOut): what it still uses is left to it, and to the GC
        _stop.Dispose();
        _selectionSend.Dispose();
    }

    /// <inheritdoc/>
    public async Task<bool> TrySendAsync(RunMessage run, Action sending, TrayStopMode stopMode = TrayStopMode.Legacy)
    {
        ArgumentNullException.ThrowIfNull(run);
        WorkerProcess worker;
        InstanceRef? attached;
        var dispatch = new RunDispatch(run.JobId);
        lock (_gate)
        {
            if (AnswerLocked().Call != CallAnswer.Run || _worker is null || _jobInFlight is not null)
                return false;
            worker = _worker;
            _jobInFlight = run.JobId;
            _trayStopMode = stopMode;
            _actStop = null;
            _killingActJob = null;
            _inputMayHaveBeenReleased = false;
            _holdObservedAt = _observedHoldDeadline = null;
            _holdOffDeadline = null;
            _jobFollowsBridgeClock = run.Deadlines.FollowBridgeClock && _workerSupportsJobClock;
            if (run.Deadlines.FollowBridgeClock && !_jobFollowsBridgeClock && run.OwnedStagePlan is null)
                run = run with { Deadlines = run.Deadlines with { FollowBridgeClock = false } };
            _schedulerClock = _sentClock = null;
            _clockSend = null;
            _lateClock = null;
            _clockRevision = 0;
            _jobClockRenewalStopped = false;
            _heartbeat = null;
            _deadlineKill = null;
            attached = _connection is { State: ConnectionState.Attached, SwPid: { } pid, SwStart: { } start } ? new InstanceRef(pid, start) : null;
            _jobRanOn = attached is null ? null : (run.JobId, attached);
            if (attached is not null && _inflight is not null)
                _markerJob = run.JobId;
            _runSent = dispatch;
        }
        // Written before the run goes out, while the slot is attached (SPEC/02 §4.1): a bridge that dies during the
        // job leaves it, and the next bridge's first worker for the slot starts recovering for that SolidWorks.
        var attempted = false;
        var written = false;
        try
        {
            if (attached is not null)
                _inflight?.Write(run.JobId, attached, _time.GetUtcNow());
            RaiseChanged(); // the tray can offer Stop now even if the job sends no status
            Raise(WatchTargetChanged, "watchTarget"); // the watchdog looks every 500 ms while a job runs
#if DEBUG
            if (_options.BeforeRunSent is { } beforeSent)
                await beforeSent(run.JobId).ConfigureAwait(false);
#endif
            lock (_gate)
            {
                if (ReferenceEquals(_worker, worker) && _jobInFlight == run.JobId &&
                    !dispatch.EndedByActKill && !worker.Exited.IsCompleted)
                {
                    sending();
                    attempted = true;
                }
            }
            if (attempted)
            {
                RunDispatching?.Invoke(run, worker.PipeName);
                written = await worker.SendAsync(run).ConfigureAwait(false);
            }
#if DEBUG
            if (written && _options.ForceRunWriteFailure?.Invoke(run.JobId) == true)
                written = false;
#endif
            if (attempted && !written)
            {
                lock (_gate)
                {
                    // A frame may have reached the worker. Keep the in-flight identity until its
                    // result or teardown so EndedAsync restarts the worker in recovery mode.
                    if (_jobInFlight == run.JobId && _state == BridgeState.Ready)
                        SetStateLocked(BridgeState.Recovering);
                }
                worker.ClosePipe(); // a failed write can leave a partial frame or an unread result
            }
        }
        finally
        {
            dispatch.Sent.TrySetResult(); // a cancel for this job may go out now: after its run, or (not written) never needed
        }
        if (written || dispatch.EndedByActKill)
            return true; // an early Force stop ends the job via WorkerEnded, without requeueing its unsent run
        RaiseChanged();
        if (!attempted)
            DeleteMarkerFor(run.JobId);
        else
            RaiseAvailability();
        return false;
    }

    // A cancel for a job goes out only once the job's run has (B4 verification): the worker ignores a cancel for a job it
    // does not know, so a cancel written in the moment between the job being marked in flight and its run being written
    // would be lost and the job run on to its end. Returns when the run is written or has failed, or the worker exited.
    private async Task WhenRunSentAsync(JobId job, WorkerProcess worker)
    {
        Task sent;
        lock (_gate)
            sent = _runSent is { } pending && pending.Job == job ? pending.Sent.Task : Task.CompletedTask;
        if (!sent.IsCompleted)
            await Task.WhenAny(sent, worker.Exited).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task CancelAsync(JobId jobId)
    {
        WorkerProcess? worker;
        lock (_gate)
            worker = _jobInFlight == jobId ? _worker : null;
        if (worker is null)
            return;
        await WhenRunSentAsync(jobId, worker).ConfigureAwait(false);
        lock (_gate)
        {
            if (_jobInFlight != jobId || !ReferenceEquals(worker, _worker))
                return; // its run could not be written: nothing to cancel
            // The worker releases its input shield when it observes cancellation, before
            // the STA necessarily returns. Do not trust an earlier hold heartbeat after this.
            _inputMayHaveBeenReleased = true;
        }
        if (!await worker.SendAsync(new CancelMessage(jobId)).ConfigureAwait(false))
            _log.Event("job.cancelNotSent", $"{jobId}: the pipe is closed");
    }

    /// <inheritdoc/>
    public void UpdateJobClock(JobClockMessage clock)
    {
        bool changed;
        lock (_gate)
        {
            if (!_jobFollowsBridgeClock || _jobInFlight != clock.JobId ||
                (_schedulerClock is { } previous && previous.Revision >= clock.Revision))
                return;
            _schedulerClock = clock;
            changed = PublishJobClockLocked();
        }
        if (changed)
            RaiseChanged();
    }

    // Scheduler owns the normal deadline. If a dialog is only recognized after it has handed
    // the kill off to the supervisor, the kill's wait and grace own the clock from that point.
    private void SetLateJobClock(JobId job, DateTimeOffset deadline, bool paused)
    {
        bool changed;
        lock (_gate)
        {
            if (!_jobFollowsBridgeClock || _jobInFlight != job)
                return;
            _lateClock = (deadline, paused);
            changed = PublishJobClockLocked();
        }
        if (changed)
            RaiseChanged();
    }

    // Called with _gate held. Keep at most one clock frame pending, so control traffic
    // does not accumulate behind a stopped pipe or delay an explicit release.
    private bool PublishJobClockLocked()
    {
        if (_jobClockRenewalStopped || _worker is not { } worker || _schedulerClock is not { } clock ||
            _clockSend is { IsCompleted: false } || (_runSent is { } sending && !sending.Sent.Task.IsCompleted))
            return false;
        var now = _time.GetUtcNow();
        if (_deadlineKill == clock.JobId && (_lateClock is not { } pending || (!pending.Paused && pending.Deadline <= now)))
            return false;
        var paused = _lateClock?.Paused ?? clock.Paused;
        var deadline = _lateClock is { } late
            ? (late.Paused ? now + _options.HoldGrace : late.Deadline)
            : (paused ? clock.EffectiveDeadline + (now - clock.SampledAt) : clock.EffectiveDeadline);
        var changed = _sentClock is not { } sent || sent.Paused != paused || sent.StageSeq != clock.StageSeq ||
            (paused ? sent.EffectiveDeadline - sent.SampledAt != deadline - now : sent.EffectiveDeadline != deadline);
        if (!changed && _sentClock is { } prior && now - prior.SampledAt < ClockRenewal)
            return false;
        var sample = clock with
        {
            Revision = ++_clockRevision,
            SampledAt = now,
            EffectiveDeadline = deadline,
            Paused = paused,
        };
        _sentClock = sample;
        // When the pipe comes back after a stall, the worker rejects stale frames and
        // cannot revive an expired lease or reinstall a released hold.
        _clockSend = worker.SendAsync(sample);
        return changed && _holdOffDeadline is not null;
    }

    /// <summary>Releases input for the exact worker generation and job shown by the tray.</summary>
    internal async Task<bool> ReleaseInputAsync(JobId jobId, string generation)
    {
        WorkerProcess worker;
        lock (_gate)
        {
            if (_worker is not { } current || current.PipeName != generation || _jobInFlight != jobId ||
                _holdOffDeadline is null)
                return false;
            worker = current;
            _inputMayHaveBeenReleased = true;
        }
        return await worker.SendAsync(new HoldOffEndMessage(jobId)).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public void DeadlinePassed(JobId jobId, string what)
    {
        if (_options.KillEnabled)
        {
            lock (_gate)
            {
                if (_jobInFlight == jobId)
                {
                    _deadlineKill = jobId; // §5.1 row 11 until the kill ends
                    PulseHoldLocked();
                }
            }
            RaiseChanged();
            RaiseAvailability();
            _commands.Writer.TryWrite(Command.KillFor(jobId));
            return;
        }
        // The kill switched off (tests): ask the job to stop; a job that ignores it runs on.
        _log.Event("deadline.killGated", $"{jobId}: {what}; cancel sent instead of a kill (the kill is switched off)");
        lock (_gate)
        {
            if (_jobInFlight == jobId)
                _jobClockRenewalStopped = true;
            _notice = $"A call ({jobId}) passed its deadline and was asked to stop. If it does not stop, Quit SW-Agent to end it (stopping the worker by force is switched off).";
        }
        RaiseChanged();
        _ = CancelAsync(jobId);
    }

    private async Task RunAsync(bool recoverFirst)
    {
        var failures = 0;
        var recovering = recoverFirst; // the bridge shows "recovering" while the next worker starts
        var recoverNext = recoverFirst; // the next worker gets --recovering: it waits and replays (SPEC/01 §5.4)
        var recycling = false; // the bridge shows "recycling" until the new worker is ready (SPEC/02 §8)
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
                {
                    EndWaiters(ShuttingDown);
                    break;
                }
            }
            else
            {
                SetState(recycling ? BridgeState.Recycling : recovering ? BridgeState.Recovering : BridgeState.Starting, keepProblem: recovering);
            }
            recycling = false;
            if (_stopRequested)
            {
                // A Stop that came while the last worker was being stopped (a recycle, a Retry in left_open) is still
                // queued: no new worker is started only to be stopped again.
                EndWaiters(ShuttingDown);
                break;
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
            TaskCompletionSource<string?>? stopped;
            bool stillRunning;
            lock (_gate)
            {
                stopped = _stopNowDone;
                _stopNowDone = null;
                stillRunning = _previous is { Exited.IsCompleted: false };
                if (outcome.End?.Kind == WorkerEndKind.DeadlineKill)
                    _unresponsiveAfterKill = true; // SPEC/02 §6: until the next worker's recovery stage or ready
            }
            stopped?.TrySetResult(outcome.End?.Kind is WorkerEndKind.StoppedFromTray or WorkerEndKind.DeadlineKill ? null
                : stillRunning ? KillFailedText : "the worker ended before it was stopped");
            switch (outcome.Kind)
            {
                case OutcomeKind.Stopped:
                    _log.Event("worker.supervisorStopped");
                    EndWaiters(ShuttingDown);
                    return;
                case OutcomeKind.Recycled:
                    // Not a failure: the cap is untouched. A worker that had to be killed leaves the next one recovering.
                    failures = 0;
                    recovering = false;
                    recoverNext = outcome.Killed;
                    recycling = true;
                    continue;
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
                    var killedForJob = outcome.End!.Kind is WorkerEndKind.DeadlineKill or WorkerEndKind.StoppedFromTray;
                    recoverNext = killedForJob || outcome.HadJob
                        || outcome.Stage is RecoveryStage.Waiting or RecoveryStage.Replaying or RecoveryStage.LeftOpen; // a replay after ready (a later attach) or one left open
                    // A crash with a job in flight (a query that overflowed the stack, say) or a kill
                    // for a deadline is the job's doing, not a failed start; only an idle worker that
                    // keeps dying soon after ready counts towards the cap.
                    failures = killedForJob || outcome.HadJob || outcome.Uptime >= _options.StableUptime ? 0 : failures + 1;
                    break;
                case OutcomeKind.FailedStart:
                    failures++;
                    // A worker that ended while waiting or replaying leaves the recovery to the next;
                    // one that finished replaying settled it; a kill for a failed start changes nothing.
                    recoverNext = outcome.HadJob || outcome.Stage switch
                    {
                        RecoveryStage.Waiting or RecoveryStage.Replaying or RecoveryStage.LeftOpen => true,
                        RecoveryStage.Done => false,
                        _ => recoverNext,
                    };
                    break;
            }

            if (failures > cap)
            {
                lock (_gate)
                    _unresponsiveAfterKill = false;
                SetState(BridgeState.StartFailed, keepProblem: true);
                FailRecycleWaiters("the new worker failed to start");
                DeferSelectionWaiters();
                _log.Event("worker.startFailed", $"{failures} failed starts in a row; waiting for Retry. Last: {Snapshot().Problem}");
                if (await WaitForRetryAsync().ConfigureAwait(false) == Command.Stop)
                {
                    EndWaiters(ShuttingDown);
                    break;
                }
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
        SelectionMessage selection;
        long version;
        lock (_gate)
        {
            predecessor = _lastAttached;
            selection = _selection;
            version = _selectionVersion;
            EnsureNoWorkerBeside(_previous);
        }
        if (_options.PrerequisiteProblem?.Invoke() is { } prerequisite)
            return FailedStart(prerequisite);

        WorkerProcess worker;
        try
        {
            worker = WorkerProcess.Start(_options.Launch with { Selection = selection with { Seq = version } }, _job, recovering, recovering ? predecessor : null);
        }
        catch (WorkerStartException ex)
        {
            return FailedStart(ex.Message);
        }

        lock (_gate)
        {
            _previous = worker;
            _launchedVersion = version;
            _sentVersion = version;
            _pairing.Clear();
            _connected = false;
            _recycleRequested = null;
            _recycleQueued = false; // a Recycle still queued was asked of an earlier worker: dropped when read
            _worker = worker;
            _ready = false;
            _readyAt = null;
            _readyReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _startedAt = _time.GetUtcNow();
            _startClock = new StartClock(_startedAt);
            _recoveryStage = null;
            _waitingDialog = null;
            _jobInFlight = null;
            _kill = null;
            _holdOffDeadline = null;
            _kitVersion = null;
            _writeCapabilities = null;
            _workerSupportsJobClock = false;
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
#pragma warning disable CA1031 // With a job in flight the failure must still name the job; without one it goes on up.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            // Serving failed with a job in flight: end the job, or it never would, and recover what it may have left.
            if (_kill is not null)
                await WaitForExitAsync(worker, KillCheck).ConfigureAwait(false);
            if (LostJob(worker) is not { } end)
                throw;
            _log.Event("worker.supervisorError", ex.ToString());
            return FailedStart($"serving the worker failed: {ex.GetType().Name}: {ex.Message}") with { End = end, HadJob = true };
        }
        finally
        {
            lock (_gate)
            {
                _worker = null;
                _connected = false;
                _pairing.Clear();
                _waitingDialog = null;
                _ready = false;
                _jobInFlight = null;
                _killingActJob = null;
                _holdOffDeadline = null;
                _heartbeat = null;
                _deadlineKill = null;
                _startClock = null;
                if (_state == BridgeState.Ready)
                    SetStateLocked(BridgeState.Recovering); // until the loop says what comes next
            }
            await worker.DisposeAsync().ConfigureAwait(false);
            RefreshHold();
            RaiseChanged();
            RaiseAvailability();
            Raise(WatchTargetChanged, "watchTarget");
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

        bool sendSelection;
        lock (_gate)
        {
            _connected = true;
            sendSelection = _selectionVersion > _launchedVersion; // changed after the launch: the command line has an older one
        }
        if (sendSelection)
            _ = SendLatestSelectionAsync(worker);

        var reader = worker.ReadAsync(message => OnMessage(worker, message));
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
                readyTimeout = remaining is { } r
                    ? Task.Delay(Max(r, ShortestWait), _time, pass.Token) : Task.Delay(Timeout.Infinite, pass.Token);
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
                if (!worker.Exited.IsCompleted)
                {
                    // It outlived its kill, so it has not ended. No result can come from it now: its job is reported lost.
                    var lost = LostJob(worker);
                    return FailedStart($"the worker (pid {worker.Pid}) closed its pipe and could not be stopped") with { End = lost, HadJob = true };
                }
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
                        return outcome.Kind == OutcomeKind.Stopped ? await AtQuitAsync(worker, reader, outcome).ConfigureAwait(false) : outcome;
                }
            }

            if (_stop.IsCancellationRequested)
                return await AtQuitAsync(worker, reader, new Outcome(OutcomeKind.Stopped)).ConfigureAwait(false);
        }
    }

    // A quit can end this loop with the job still unanswered: the worker killed, exited, or left running. Nothing reads its result
    // after this, so the job is reported lost here; the quit waits for it (a change records what its stage allows, as after a crash).
    private async Task<Outcome> AtQuitAsync(WorkerProcess worker, Task reader, Outcome outcome)
    {
        if (worker.Exited.IsCompleted)
            await Task.WhenAny(reader, Task.Delay(TimeSpan.FromSeconds(2), _time)).ConfigureAwait(false); // its result may still be in the pipe
        return outcome with { End = LostJob(worker) };
    }

    // The end to report for a job in flight that this supervisor will read no result for; null without one.
    private WorkerEnd? LostJob(WorkerProcess worker)
    {
        int? exitCode = worker.Exited.IsCompletedSuccessfully ? worker.Exited.Result : null;
        JobId job;
        bool inputHeld;
        InstanceRef? ranOn;
        lock (_gate)
        {
            if (_jobInFlight is not { } inFlight)
                return null;
            job = inFlight;
            inputHeld = _killingActJob is not null && _inputHeldAtActKill;
            ranOn = FaultedInstance(_jobRanOn, job, _connection, _lastAttached);
        }
        var solidWorksExited = ranOn is { } sw && Core.Processes.ProcessIdentity.IsRunning(sw.Pid, sw.Start) == false;
        // A kill counts only once the worker has in fact ended.
        var killedBy = _kill is { } made && made.Job == job && worker.Exited.IsCompleted ? made.Kind : (WorkerEndKind?)null;
        var (kind, why) = _killedAtStop ? (WorkerEndKind.Stopped, "its worker was stopped by force")
            : killedBy is { } by ? (by, "its worker was stopped by force")
            : exitCode is not null ? (WorkerEndKind.Exited, "its worker exited")
            : (WorkerEndKind.Stopped, worker.Exited.IsCompleted ? "its worker had not finished" : "its worker had not ended and may still be running");
        if (_kill is { } stopped && stopped.Job == job)
            inputHeld |= stopped.InputHeld;
        _log.Event("worker.jobLost", $"pid={worker.Pid} job={job}: {why}");
        if (_stopRequested)
            _lostJobAtStop = true;
        return new WorkerEnd(kind, exitCode, why, worker.Pid, solidWorksExited, inputHeld, worker.PipeName)
        {
            Quitting = _stopRequested,
            Killed = _killedAtStop || killedBy is not null,
            StillRunning = !worker.Exited.IsCompleted,
        };
    }

    private async Task<Outcome?> HandleCommandAsync(WorkerProcess worker, Command command)
    {
        switch (command.Kind)
        {
            case CommandKind.Stop:
                _stopTaken.TrySetResult(); // the stop awaits this loop with no limit from now on
                SetState(BridgeState.Stopping);
                // A job in flight is cancelled and its result waited for (a held call's dialog with no limit) before
                // shutdown (SPEC/02 §6, §11.3).
                if (await StopWorkerAsync(worker, "the bridge is quitting", quitting: true).ConfigureAwait(false))
                    _killedAtStop = true;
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
                    _leftOpenBy = null;
                    _leftOpenInstance = null;
                }
                return new Outcome(OutcomeKind.Replaced);

            case CommandKind.Recycle:
                bool stale;
                bool busy;
                lock (_gate)
                {
                    _recycleQueued = false;
                    // Asked of a worker that has gone (recycled, crashed): this one is not recycled for it. Its callers
                    // are answered at this worker's ready, which is the fresh worker they asked for.
                    stale = !ReferenceEquals(command.Worker, worker);
                    if (!stale && _recycleRequested is null)
                    {
                        _recycleRequested = command.Why;
                        SetStateLocked(BridgeState.Recycling);
                    }
                    busy = _jobInFlight is not null;
                }
                if (stale)
                {
                    _log.Event("worker.recycleStale", $"pid={worker.Pid}: a recycle asked of the previous worker ({command.Why}) is dropped");
                    return null;
                }
                RaiseChanged();
                RaiseAvailability();
                if (busy)
                {
                    _log.Event("worker.recycleAfterJob", $"pid={worker.Pid}: {command.Why}; after the running job");
                    return null; // its result wakes this loop again
                }
                return await RecycleWorkerAsync(worker).ConfigureAwait(false);

            case CommandKind.Kill:
                return command.JobId is { } deadlineJob && _options.KillEnabled
                    ? await KillForDeadlineAsync(worker, deadlineJob).ConfigureAwait(false)
                    : null;

            case CommandKind.StopNow:
                if (!ReferenceEquals(command.Worker, worker) || !JobInFlight(command.JobId))
                {
                    command.Done?.TrySetResult("the call had finished");
                    return null;
                }
                if (command.Act is { } act && command.JobId is { } actJob)
                    return await StopActAsync(worker, actJob, act).ConfigureAwait(false);
                _log.Event("worker.stopNow", $"pid={worker.Pid} job={command.JobId}: tray Stop now");
                try
                {
                    if (!await KillWhenNoHoldAsync(worker, $"tray Stop now for job {command.JobId}", () => JobInFlight(command.JobId),
                        TimeSpan.Zero, kind: WorkerEndKind.StoppedFromTray).ConfigureAwait(false))
                    {
                        command.Done?.TrySetResult(worker.Exited.IsCompleted ? "the worker ended before it was stopped"
                            : _killFailure ?? "the call finished while SW-Agent waited for the SolidWorks dialog");
                        return null;
                    }
                }
                catch
                {
                    lock (_gate)
                        _stopNowDone = command.Done; // answered once the job has ended (RunAsync), as after a kill
                    throw;
                }
                lock (_gate)
                    _stopNowDone = command.Done; // answered once the job has ended (RunAsync)
                return await EndedAsync(worker, WorkerEndKind.StoppedFromTray, $"killed: tray Stop now for job {command.JobId}").ConfigureAwait(false);

            default:
                // Wake: re-evaluate the ready clock; a recycle that waited for the running job goes now.
                bool due;
                lock (_gate)
                    due = _recycleRequested is not null && _jobInFlight is null && _state == BridgeState.Recycling;
                return due ? await RecycleWorkerAsync(worker).ConfigureAwait(false) : null;
        }
    }

    private async Task<Outcome?> KillForDeadlineAsync(WorkerProcess worker, JobId job)
    {
        if (!DeadlineKillDue(job))
            return null;
        var why = $"job {job} passed its deadline";
        _log.Event("worker.deadlineKill", $"pid={worker.Pid} job={job}");
        // A dialog found after the scheduler hands off the deadline gets the normal post-dialog grace.
        if (!await KillWhenNoHoldAsync(worker, why, () => DeadlineKillDue(job), _options.HoldGrace, job,
            onKill: () =>
            {
                if (_trayStopMode != TrayStopMode.Legacy)
                    ClaimActKillLocked(job);
            }, kind: WorkerEndKind.DeadlineKill).ConfigureAwait(false))
            return null;
        return await EndedAsync(worker, WorkerEndKind.DeadlineKill, $"killed: {why}").ConfigureAwait(false);
    }

    private async Task<Outcome?> StopActAsync(WorkerProcess worker, JobId job, ActStop act)
    {
        var why = $"tray Stop now for job {job}";
        _killFailure = null;
        bool Current() => JobInFlight(job);
        bool WaitingForCancel()
        {
            lock (_gate)
                return _jobInFlight == job && _deadlineKill != job && !act.Force.Task.IsCompleted;
        }
        try
        {
            if (act.Cooperative && WaitingForCancel())
            {
                _log.Event("worker.stopCancelsJob", $"pid={worker.Pid}: {why}; cancelling the owned-document act");
                var asked = _time.GetTimestamp();
                // The same clock bounds waiting for the run, the cancel write, and the job's response.
                _ = SendActCancelAsync(job, worker, act);
                while (await HeldAgainWithinAsync(worker, WaitingForCancel, _options.StopJobWait, asked).ConfigureAwait(false))
                {
                    await WaitWhileHeldAsync(worker, why, WaitingForCancel, "worker.stopWaitsForDialog").ConfigureAwait(false);
                    asked = _time.GetTimestamp();
                }
            }

            var killed = WaitingForCancel() && await KillWhenNoHoldAsync(worker, why, WaitingForCancel,
                act.Cooperative ? _options.StopJobWait : TimeSpan.Zero,
                onKill: () => ClaimActKillLocked(job), kind: WorkerEndKind.StoppedFromTray).ConfigureAwait(false);
            if (!killed && await KillForDeadlineAsync(worker, job).ConfigureAwait(false) is { } deadline)
            {
                lock (_gate)
                    _stopNowDone = act.Done;
                return deadline;
            }
            if (!killed && act.Force.Task.IsCompleted)
            {
                why = $"tray Force stop for job {job}";
                killed = await KillWhenNoHoldAsync(worker, why, Current, TimeSpan.Zero,
                    onKill: () => ClaimActKillLocked(job), kind: WorkerEndKind.StoppedFromTray).ConfigureAwait(false);
            }
            if (!killed)
            {
                act.Done.TrySetResult(worker.Exited.IsCompleted ? "the worker ended before it was stopped" : _killFailure);
                return null;
            }

            lock (_gate)
                _stopNowDone = act.Done; // answer after WorkerEnded is published
            return await EndedAsync(worker, WorkerEndKind.StoppedFromTray, $"killed: {why}").ConfigureAwait(false);
        }
        catch
        {
            lock (_gate)
                _stopNowDone = act.Done; // the Stop is answered however this ends, once the job has (RunAsync)
            throw;
        }
        finally
        {
            lock (_gate)
                if (ReferenceEquals(_actStop, act))
                    _actStop = null;
            RaiseChanged();
        }
    }

    private async Task SendActCancelAsync(JobId job, WorkerProcess worker, ActStop act)
    {
        await WhenRunSentAsync(job, worker).ConfigureAwait(false);
        lock (_gate)
        {
            if (_jobInFlight != job || !ReferenceEquals(_worker, worker) ||
                _killingActJob == job || act.Force.Task.IsCompleted)
                return;
            // Compete with the force kill under the same lock, before the cancel can reach the
            // worker. The worker may release input before its next hold report reaches us.
            _inputMayHaveBeenReleased = true;
        }
        if (await worker.SendAsync(new CancelMessage(job)).ConfigureAwait(false))
            _log.Event("job.cancelSent", $"{job}: cooperative Stop now");
        else
            _log.Event("job.cancelNotSent", $"{job}: the pipe is closed");
    }

    private bool DeadlineKillDue(JobId job)
    {
        lock (_gate)
            return _jobInFlight == job && _deadlineKill == job && _actStop?.Force.Task.IsCompleted != true;
    }

    private void ClaimActKillLocked(JobId job)
    {
        _killingActJob = job;
        _inputHeldAtActKill = HasFreshInputHold(_time.GetUtcNow(), _holdObservedAt, _observedHoldDeadline, _inputMayHaveBeenReleased,
            _jobFollowsBridgeClock, _sentClock, _clockSend is { IsCompletedSuccessfully: true, Result: true });
        if (_runSent is { } dispatch && dispatch.Job == job)
            dispatch.EndedByActKill = true;
    }

    internal static bool HasFreshInputHold(DateTimeOffset now, DateTimeOffset? observedAt, DateTimeOffset? holdDeadline,
        bool inputMayHaveBeenReleased, bool followsBridgeClock, JobClockMessage? clock, bool clockSent) =>
        !inputMayHaveBeenReleased && observedAt is { } observed && observed <= now && now - observed < TimeSpan.FromSeconds(4) && holdDeadline > now &&
        (!followsBridgeClock || clockSent && clock is { } sample &&
            sample.SampledAt <= now && now - sample.SampledAt < JobClockMessage.Lease && sample.EffectiveDeadline > now);

    // SPEC/02 §8: shutdown, the exit waited for (then the kill); the new worker starts only after this returns.
    private async Task<Outcome> RecycleWorkerAsync(WorkerProcess worker)
    {
        string why;
        lock (_gate)
            why = _recycleRequested ?? "recycle";
        _log.Event("worker.recycle", $"pid={worker.Pid}: {why}");
        var killed = await StopWorkerAsync(worker, "recycling: " + why).ConfigureAwait(false);
        if (!worker.Exited.IsCompleted)
        {
            if (_stopRequested)
                return new Outcome(OutcomeKind.Stopped); // the bridge is stopping while a worker that cannot be killed runs on
            // It outlived its kill: a failed start, so that Retry works. No worker starts beside it, and the one that
            // starts once it has ended recovers.
            return FailedStart($"the worker (pid {worker.Pid}) could not be stopped to recycle it") with { HadJob = true };
        }
        _log.Event("worker.recycled", $"pid={worker.Pid} exited with code {ExitText(await worker.Exited.ConfigureAwait(false))}{(killed ? " after a kill: the next worker recovers" : "")}; starting the new worker");
        return new Outcome(OutcomeKind.Recycled, Killed: killed);
    }

    // Graceful first. Shutdown goes out only once no job is in flight (SPEC/02 §6, §11.3): the real worker, asked to shut
    // down, exits by itself once its own wait for the job runs out (WorkerHost.ShutdownJobWait), call or no call, and a
    // dialog SolidWorks shows in the call would be left answering nobody. So a job in flight is sent cancel and its result
    // waited for (EndJobBeforeShutdownAsync). Then shutdown (and, unless the bridge is quitting, the pipe closed) and the
    // exit awaited. A worker that does not exit is killed after the shutdown wait (with the kill switched off, the
    // supervisor waits for it, or, quitting, leaves it to the job object). True when killed.
    private async Task<bool> StopWorkerAsync(WorkerProcess worker, string why, bool quitting = false)
    {
        if (await EndJobBeforeShutdownAsync(worker, why).ConfigureAwait(false))
            return true;
        if (worker.Exited.IsCompleted)
        {
            _log.Event("worker.exited", $"code={ExitText(await worker.Exited.ConfigureAwait(false))}, before it was asked to shut down");
            return false;
        }
        _log.Event("worker.shutdown", $"pid={worker.Pid}: {why}");
        if (!await worker.SendAsync(new ShutdownMessage()).ConfigureAwait(false))
            _log.Event("worker.shutdownNotSent", "the pipe is closed");
        if (!quitting)
            worker.ClosePipe();
        if (await WaitForExitAsync(worker, _options.ShutdownWait).ConfigureAwait(false))
        {
            _log.Event("worker.exited", $"code={ExitText(await worker.Exited.ConfigureAwait(false))}");
            return false;
        }
        if (_options.KillEnabled)
            return await KillWhenNoHoldAsync(worker, $"{why}; it did not exit within {_options.ShutdownWait.TotalSeconds:0} s of shutdown", static () => true, _options.ShutdownWait).ConfigureAwait(false);
        if (quitting)
        {
            _log.Event("worker.killGated", "the worker did not exit after shutdown; it ends with the bridge (kill-on-close job)");
            return false;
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
        return false;
    }

    // SPEC/02 §6: a stop of a worker with a job in flight sends cancel, not shutdown, and waits for the job's result. A
    // dialog that holds the call meanwhile, there when the stop began or shown later (a "missing references" box of the
    // open being cancelled, say), is waited out with no limit, the user told which, and its time does not count: the job
    // is killed only once it has not ended StopJobWait after the cancel or after the last hold ended (the kill, too, waits
    // for a dialog that holds the call). True when it killed; false when no job was in flight, the job ended, or the
    // worker exited. With the kill switched off, a job that outlives the wait is left in flight for the shutdown.
    private async Task<bool> EndJobBeforeShutdownAsync(WorkerProcess worker, string why)
    {
        JobId? inFlight;
        lock (_gate)
            inFlight = _jobInFlight;
        if (inFlight is not { } job || worker.Exited.IsCompleted)
            return false;
        _log.Event("worker.stopCancelsJob", $"pid={worker.Pid}: {why}; job {job} is in flight: cancel, and shutdown once it has ended");
        await WhenRunSentAsync(job, worker).ConfigureAwait(false);
        if (!JobInFlight(job))
        {
            _log.Event("worker.stopJobEnded", $"pid={worker.Pid}: job {job} {(worker.Exited.IsCompleted ? "ended with the worker" : "was never sent")}");
            return false;
        }
        if (!await worker.SendAsync(new CancelMessage(job)).ConfigureAwait(false))
        {
            _log.Event("job.cancelNotSent", $"{job}: the pipe is closed; its result cannot come either");
            return false;
        }
        bool Due() => JobInFlight(job);
        while (await HeldAgainWithinAsync(worker, Due, _options.StopJobWait).ConfigureAwait(false))
            await WaitWhileHeldAsync(worker, why, Due, "worker.shutdownWaitsForDialog").ConfigureAwait(false);
        if (worker.Exited.IsCompleted || !Due())
        {
            _log.Event("worker.stopJobEnded", $"pid={worker.Pid}: job {job} {(worker.Exited.IsCompleted ? "ended with the worker" : "has ended")}");
            return false;
        }
        var late = string.Create(CultureInfo.InvariantCulture, $"{why}; job {job} did not end within {_options.StopJobWait.TotalSeconds:0.#} s of cancel");
        if (!_options.KillEnabled)
        {
            _log.Event("worker.stopJobOutlivedCancel", $"pid={worker.Pid}: {late} and the kill is switched off: shutdown goes out with it in flight");
            return false;
        }
        return await KillWhenNoHoldAsync(worker, late, Due, _options.StopJobWait).ConfigureAwait(false);
    }

    // SPEC/02 §6 step 2: a kill that falls due while a dialog holds the job's call waits for the dialog to close first
    // (killing first would leave the box answering nobody while the user's answer still takes effect), telling the user
    // which. Once a dialog it waited for has closed, the worker still has afterHold before the kill: a worker asked to
    // shut down is exiting by itself once its call returns (the shutdown wait again), a deadline kill gives the job the
    // grace of §5.3; zero kills at once (Stop now). True when it killed; false when the worker exited, or the kill
    // stopped being due (the job finished), meanwhile.
    private async Task<bool> KillWhenNoHoldAsync(WorkerProcess worker, string why, Func<bool> due, TimeSpan afterHold,
        JobId? deadlineJob = null, Action? onKill = null, WorkerEndKind kind = WorkerEndKind.Stopped)
    {
        _killFailure = null;
        _resultDuringKill = null;
        string? incomplete = null;
        Action? held = deadlineJob is { } job
            ? () => SetLateJobClock(job, _time.GetUtcNow() + afterHold, paused: true)
            : null;
        while (true)
        {
            var waited = await WaitWhileHeldAsync(worker, why, due, "worker.killWaitsForDialog", held).ConfigureAwait(false);
            if (waited && afterHold > TimeSpan.Zero && !worker.Exited.IsCompleted && due())
            {
                var closed = _time.GetTimestamp();
                if (deadlineJob is { } jobId)
                    SetLateJobClock(jobId, _time.GetUtcNow() + afterHold, paused: false);
                _log.Event("worker.killAfterDialog", string.Create(CultureInfo.InvariantCulture, $"pid={worker.Pid}: {why}; the dialog closed: the kill waits {afterHold.TotalSeconds:0.#} s more"));
                if (await HeldAgainWithinAsync(worker, due, afterHold, closed).ConfigureAwait(false))
                    continue;
            }
            lock (_gate)
            {
                if (worker.Exited.IsCompleted || !due())
                {
                    _log.Event("worker.killNotNeeded", $"pid={worker.Pid}: {why}; {(worker.Exited.IsCompleted ? "it exited" : "the call finished")} before the kill");
                    return false;
                }
                if (HoldLocked().Held)
                    continue;
                _log.Event("worker.kill", $"pid={worker.Pid}: {why}");
                onKill?.Invoke();
                // Kept should anything below throw: the end of the job in flight then still says this kill ended it.
                _kill = _jobInFlight is { } ended ? (ended, kind, _killingActJob is not null && _inputHeldAtActKill) : null;
                Action? failure = null;
                var spare = false;
#if DEBUG
                failure = _options.AfterKill;
                spare = _options.SpareOnKill?.Invoke() == true;
#endif
                if (!spare)
                    incomplete = worker.Kill(failure);
                break;
            }
        }
        if (incomplete is not null)
            _log.Event("worker.killIncomplete", $"pid={worker.Pid}: {incomplete}");
        // Never without a limit: Windows can take a kill and still leave the process (stuck in a driver, say).
        if (await WaitForExitAsync(worker, incomplete is null ? _options.KillExitWait : KillCheck).ConfigureAwait(false))
            return true;
        KillFailed(worker, why);
        return false;
    }

    // The worker outlived its kill. It is not reported ended: its job stays in flight, its result is taken, and a stop can be
    // asked again. _kill stays, so that the job still ends as stopped by this kill should the worker end later.
    private void KillFailed(WorkerProcess worker, string why)
    {
        ResultMessage? late;
        lock (_gate)
        {
            _killingActJob = null;
            _deadlineKill = null;
            if (_runSent is { } dispatch)
                dispatch.EndedByActKill = false;
            late = _resultDuringKill;
            _resultDuringKill = null;
            PulseHoldLocked();
        }
        _killFailure = KillFailedText;
        _log.Event("worker.killFailed", $"pid={worker.Pid}: {why}");
        if (late is not null)
            OnMessage(worker, late);
        bool finished;
        lock (_gate)
            finished = _kill is { } made && _jobInFlight != made.Job;
        if (finished)
        {
            // The job finished while the kill was given its time: there is nothing left to stop, or to tell.
            _killFailure = "the call had finished";
            RaiseChanged();
            RaiseAvailability();
            return;
        }
        if (_stopRequested)
            return;
        string notice;
        lock (_gate)
        {
            notice = _jobInFlight is null
                ? KillFailedText + ". Quit SW-Agent to end it."
                : KillFailedText + ". Press Stop now to try again, or quit SW-Agent to end it.";
            _notice = notice;
        }
        Tell(notice);
        RaiseChanged();
        RaiseAvailability();
    }

    // SPEC/02 §6: while a dialog holds the running job's call, waits for it to close, with no limit, telling the user at
    // once (the tray's notice and status line through KillWaitsFor; the connection is modal_dialog meanwhile, §5.1 rows 1
    // and 10). Returns when no dialog holds the call, the worker has exited, or what waits is no longer due; true when it
    // waited for a dialog.
    private async Task<bool> WaitWhileHeldAsync(WorkerProcess worker, string why, Func<bool> due, string logEvent,
        Action? onHeld = null)
    {
        SeenDialog? announced = null;
        try
        {
            while (!worker.Exited.IsCompleted && due())
            {
                SeenDialog? held;
                Task changed;
                lock (_gate)
                {
                    if (!due())
                        break;
                    var hold = HoldLocked();
                    held = hold.Held ? hold.Dialog : null;
                    _killWaitsFor = held;
                    changed = _holdChanged.Task;
                }
                if (held is null)
                    break;
                if (announced?.Hwnd != held.Hwnd)
                {
                    announced = held;
                    onHeld?.Invoke();
                    _log.Event(logEvent, $"pid={worker.Pid}: {why}; SolidWorks shows “{held.Title}”, which holds the call: SW-Agent waits for it to close");
                    Tell($"SW-Agent will stop its call when you answer “{held.Title}” in SolidWorks");
                    RaiseChanged();
                }
                await Task.WhenAny(worker.Exited, changed, Task.Delay(TimeSpan.FromMilliseconds(250), _time)).ConfigureAwait(false);
                RefreshHold();
            }
        }
        finally
        {
            lock (_gate)
                _killWaitsFor = null;
            if (announced is not null)
            {
                Interlocked.Exchange(ref _holdWaitEnded, Stopwatch.GetTimestamp());
                RaiseChanged();
            }
        }
        return announced is not null;
    }

    // The time a worker still has once a hold has ended (SPEC/02 §5.3's grace, §6's shutdown wait): true when a dialog
    // holds the call again before it is over; false when it is over, the worker has exited, or the kill is not due.
    // Measured by timestamps from "since" (now when not given): Windows setting its clock back would lengthen a wait for a
    // wall-clock time.
    private async Task<bool> HeldAgainWithinAsync(WorkerProcess worker, Func<bool> due, TimeSpan within, long? since = null)
    {
        var start = since ?? _time.GetTimestamp();
        while (true)
        {
            if (worker.Exited.IsCompleted || !due())
                return false;
            Task changed;
            lock (_gate)
            {
                if (!due())
                    return false;
                if (HoldLocked().Held)
                    return true;
                if (_time.GetElapsedTime(start) >= within)
                    return false;
                changed = _holdChanged.Task;
            }
            var step = Max(within - _time.GetElapsedTime(start), ShortestWait);
            if (step > TimeSpan.FromMilliseconds(250))
                step = TimeSpan.FromMilliseconds(250);
            await Task.WhenAny(worker.Exited, changed, Task.Delay(step, _time)).ConfigureAwait(false);
            RefreshHold();
        }
    }

    private bool JobInFlight(JobId? jobId)
    {
        lock (_gate)
            return jobId is not null && _jobInFlight == jobId;
    }

    // Holds _gate. SPEC/02 §5.3: the dialog the watchdog sees, and whether it holds the running job's call.
    private HoldState HoldLocked()
    {
        if (_watch.Starting || _watch.Dialog is not { } dialog)
            return HoldState.None; // a starting SolidWorks's dialog holds no call (SPEC/11 §14)
        return new HoldState(dialog, _jobInFlight is { } job && _heartbeat is { } beat && HoldRule.IsHeld(job, beat, _time.GetElapsedTime(beat.Received)));
    }

    // Holds _gate: whoever waits on a hold (a kill) looks again.
    private void PulseHoldLocked()
    {
        var previous = _holdChanged;
        _holdChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        previous.TrySetResult();
    }

    // Re-reads the hold (it changes with heartbeats, the watchdog and time): on a change, the log, the tray's one
    // notification per dialog, and the table's rows (row 10).
    private void RefreshHold()
    {
        bool transition;
        bool held;
        SeenDialog? dialog;
        string? notice = null;
        lock (_gate)
        {
            var hold = HoldLocked();
            held = hold.Held;
            dialog = hold.Dialog;
            transition = held != _heldReported;
            _heldReported = held;
            if (held && dialog is not null && _holdAnnounced != (dialog.Hwnd, dialog.Since))
            {
                _holdAnnounced = (dialog.Hwnd, dialog.Since);
                notice = $"SolidWorks is showing “{dialog.Title}”. SW-Agent's call waits for your answer.";
            }
            if (transition)
                PulseHoldLocked();
        }
        if (!transition)
            return;
        _log.Event(held ? "worker.heldByDialog" : "worker.holdEnded", held ? $"{Slot}: “{dialog!.Title}” holds the running call" : $"{Slot}: no dialog holds the call any more");
        if (notice is not null)
            Tell(notice);
        RaiseChanged();
        RaiseAvailability();
    }

    private void Tell(string line) => Raise(Notice, line, "notice");

    private readonly OncePerInstance _commandFlagNotice = new();

    // A job's fault and Windows' crash report this close together are one incident, told to the user once.
    private static readonly TimeSpan SameIncident = TimeSpan.FromMinutes(2);

    /// <summary>The SolidWorks a job's result is about: the one attached when it was sent; else the attached one, else the last one attached.</summary>
    /// <param name="ranOn">The job last sent and the SolidWorks attached then, or null.</param>
    /// <param name="job">The job whose result arrived.</param>
    /// <param name="connection">The worker's last state.</param>
    /// <param name="lastAttached">The SolidWorks last attached, or null.</param>
    /// <returns>The SolidWorks, or null when none is known.</returns>
    internal static InstanceRef? FaultedInstance((JobId Job, InstanceRef Instance)? ranOn, JobId job, StateMessage? connection, (int Pid, DateTimeOffset Start)? lastAttached) =>
        ranOn is { } ran && ran.Job == job ? ran.Instance
        : connection is { State: ConnectionState.Attached, SwPid: { } pid, SwStart: { } start } ? new InstanceRef(pid, start)
        : lastAttached is { } last ? new InstanceRef(last.Pid, last.Start)
        : null;

    private void LogHealth(HealthWarning warning) =>
        _log.Event("health.warning", string.Create(CultureInfo.InvariantCulture,
            $"{warning.Kind} PID {warning.Pid} at {warning.At:O}{(warning.Until is { } until ? $" until {until:O}" : "")}: {warning.Message}"));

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
        bool inputHeld;
        InstanceRef? ranOn;
        lock (_gate)
        {
            readyAt = _readyAt;
            hadJob = _jobInFlight is not null;
            inputHeld = _killingActJob is not null && _inputHeldAtActKill;
            // A worker that ends after outliving a kill still ends as that kill meant.
            if (_kill is { } made && made.Job == _jobInFlight && worker.Exited.IsCompleted)
                (kind, inputHeld) = (made.Kind, inputHeld || made.InputHeld);
            ranOn = _jobInFlight is { } job ? FaultedInstance(_jobRanOn, job, _connection, _lastAttached) : null;
        }
        var solidWorksExited = ranOn is { } sw && Core.Processes.ProcessIdentity.IsRunning(sw.Pid, sw.Start) == false;
        var end = new WorkerEnd(kind, exitCode, why, worker.Pid, solidWorksExited, inputHeld, worker.PipeName)
        {
            Quitting = _stopRequested,
        };
        if (_stopRequested && hadJob)
            _lostJobAtStop = true;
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

    private void OnReady(ReadyMessage ready)
    {
        // A fresh worker has no job: any in-flight marker's job has been recovered (SPEC/02 §4.1). Deleted before
        // ready shows, so the marker of a job sent the moment the worker is ready is never the one deleted.
        _inflight?.Delete();
        TaskCompletionSource readyReceived;
        lock (_gate)
        {
            _ready = true;
            _readyAt ??= _time.GetUtcNow();
            _problem = null;
            _kitVersion = ready.KitVersion;
            _writeCapabilities = ready.WriteCapabilities?.ToArray();
            _workerSupportsJobClock = ready.SupportsJobClock;
            _readyConnectionState = ready.State;
            _notice = null;
            _waitingDialog = null;
            _unresponsiveAfterKill = false;
            SetStateLocked(BridgeState.Ready);
            readyReceived = _readyReceived;
        }
        _log.Event("worker.ready", $"kit={ready.KitVersion} state={ready.State}");
        readyReceived.TrySetResult();
        AnswerAtReady();
        RaiseChanged();
        RaiseAvailability();
        Raise(WatchTargetChanged, "watchTarget");
    }

    private void OnMessage(WorkerProcess sender, IpcMessage message)
    {
        switch (message)
        {
            case ReadyMessage ready:
                // When attached (or lost), the state that names the instance came just before (SPEC/02 §4.1 as built), so
                // nothing sees a ready, attached slot that does not say which SolidWorks (B6: sw_status said "SolidWorks
                // is attached." with no PID, and a job sent at that moment had no in-flight marker).
                OnReady(ready);
                break;

            case StateMessage state:
                bool cleared;
                IReadOnlyList<HealthWarning> seenAtAttach = [];
                lock (_gate)
                {
                    var previous = _connection;
                    _connection = state;
                    _lastKnownConnection = state.State;
                    if (state is { State: ConnectionState.Attached, SwPid: { } attachedPid, SwStart: { } attachedStart })
                        _lastAttached = (attachedPid, attachedStart);
                    // Documents are the attached SolidWorks's: none while not attached, and none of the last one's once
                    // another is attached (a pin's switch; B6 found sw_status naming the old instance's document until the
                    // next status).
                    if (state.State != ConnectionState.Attached || previous?.SwPid != state.SwPid || previous?.SwStart != state.SwStart)
                        _status = null;
                    cleared = UpdateLeftOpenLocked(state);
                    if (state is { State: ConnectionState.Attached, SwPid: { } healthPid, SwStart: { } healthStart })
                    {
                        if (_health.Attach(new InstanceRef(healthPid, healthStart), _time.GetUtcNow()))
                            _log.Event("health.switched", string.Create(CultureInfo.InvariantCulture, $"SolidWorks PID {healthPid} is attached: its own health history is shown"));
                        seenAtAttach = _health.Observe(_watch); // what the watchdog reported before this attach (it reports only changes)
                    }
                }
                foreach (var warning in seenAtAttach)
                    LogHealth(warning);
                _log.Event("worker.state", $"{state.State} pid={state.SwPid?.ToString(CultureInfo.InvariantCulture) ?? "-"} revision={state.Revision ?? "-"}");
                RaiseChanged();
                RaiseAvailability(); // the connection is a row of the table, and the pin's wait ends with an attach
                Raise(StateReceived, state, "state");
                Raise(WatchTargetChanged, "watchTarget");
                break;

            case StatusMessage status:
                lock (_gate)
                {
                    // The recycle inputs always; documents only while attached (a worker with no SolidWorks
                    // sends the recycle inputs alone, SPEC/02 §8).
                    _privateBytes = status.PrivateBytes;
                    _scriptsLoaded = status.ScriptsLoaded;
                    if (_connection is { State: ConnectionState.Attached })
                        _status = status;
                }
                RaiseChanged();
                Raise(StatusReceived, status, "status");
                break;

            case RecoveryMessage recovery:
                OnRecovery(recovery);
                break;

            case PhaseMessage phase:
                PhaseReceived?.Invoke(phase);
                break;

            case StageMessage stage:
                lock (_gate)
                    if (!ReferenceEquals(sender, _worker) || _jobInFlight != stage.JobId ||
                        _actStop is not null || _deadlineKill == stage.JobId)
                        break;
                StageReceived?.Invoke(stage);
                break;

            case RunStartedMessage started:
                RunStarted?.Invoke(started);
                break;

            case HoldOffStateMessage holdOff:
                bool holdChanged;
                lock (_gate)
                {
                    if (!ReferenceEquals(sender, _worker) || _jobInFlight != holdOff.JobId)
                        break;
                    var now = _time.GetUtcNow();
                    var on = holdOff.State == "on";
                    holdChanged = (_holdOffDeadline is not null) != on || !on;
                    _holdObservedAt = on && holdOff.ObservedAt <= now ? holdOff.ObservedAt : null;
                    // The worker reports whole seconds rounded up. Keep the lower bound as proof of a live hold.
                    _observedHoldDeadline = _holdObservedAt?.AddSeconds(holdOff.SecondsLeft - 1);
                    _holdOffDeadline = on ? now.AddSeconds(holdOff.SecondsLeft) : null;
                }
                if (holdChanged)
                {
                    _log.Event("holdoff.state", $"{holdOff.JobId}: {holdOff.State} {holdOff.Reason}");
                    RaiseChanged();
                }
                break;

            case ResultMessage result:
                bool noticeCleared;
                bool jobCompleted;
                bool recycleDue;
                HealthWarning? fault = null;
                var faultUnrecorded = false;
                var tellFault = false;
                lock (_gate)
                {
                    // The act kill and result compete under this gate. Once the kill wins, the worker-end
                    // result must carry ownership reconciliation, even if a result was already buffered.
                    if (!ReferenceEquals(sender, _worker))
                        return;
                    if (_killingActJob == result.JobId)
                    {
                        _resultDuringKill = result;
                        return;
                    }
                    // Issue #12: SolidWorks failed inside the job's call and kept running. Sticky for that SolidWorks when the
                    // job failed of it; a warning when the job caught it and carried on.
                    var failedOfFault = result.Error is { Code: ErrorCode.SwFaulted } || result.Findings?.Any(f => f.Kind == JobFinding.ServerFault) == true;
                    var caughtFault = !failedOfFault && result.Findings?.Any(f => f.Kind == JobFinding.ServerFaultCaught) == true;
                    if (failedOfFault || caughtFault)
                    {
                        if (FaultedInstance(_jobRanOn, result.JobId, _connection, _lastAttached) is { } faulted)
                        {
                            var now = _time.GetUtcNow();
                            tellFault = failedOfFault && !_health.HasNear(faulted, HealthKind.Crash, now, SameIncident);
                            fault = failedOfFault ? _health.RecordFault(faulted, now, result.JobId.Value) : _health.RecordIgnoredFault(faulted, now, result.JobId.Value);
                        }
                        faultUnrecorded = fault is null;
                    }
                    jobCompleted = _jobInFlight == result.JobId;
                    if (jobCompleted)
                    {
                        _jobInFlight = null;
                        _holdOffDeadline = null;
                        _heartbeat = null;
                        _deadlineKill = null;
                        PulseHoldLocked(); // a kill waiting on this job (its dialog, its grace) is no longer due
                    }
                    noticeCleared = _notice is not null;
                    _notice = null;
                    recycleDue = _recycleRequested is not null && _jobInFlight is null;
                }
                DeleteMarkerFor(result.JobId);
                if (faultUnrecorded)
                    _log.Event("health.faultUnrecorded", $"{result.JobId}: SolidWorks failed inside the call, but SW-Agent knows no SolidWorks the job could have run in");
                if (fault is not null)
                    LogHealth(fault);
                if (tellFault && fault is not null)
                {
                    Tell(string.Create(CultureInfo.InvariantCulture, $"SolidWorks (PID {fault.Pid}) failed inside SW-Agent's call and may keep running damaged. Save your work and restart SolidWorks."));
                }
                if (jobCompleted || noticeCleared || fault is not null)
                    RaiseChanged(); // the tray drops Stop now and any deadline notice; sw_status shows the fault
                ResultReceived?.Invoke(result);
                if (result.Findings is { Count: > 0 } findings)
                {
                    // The scheduler sends a dedicated, per-document notice for a read-only handoff.
                    var tellFlag = false;
                    if (findings.Any(finding => finding.Kind == JobFinding.CommandInProgressOn))
                    {
                        lock (_gate)
                            tellFlag = _commandFlagNotice.First(FaultedInstance(_jobRanOn, result.JobId, _connection, _lastAttached));
                    }
                    var summary = string.Join(Environment.NewLine, findings
                        .Where(finding => finding.Kind is not ("leftReadOnly" or JobFinding.ServerFault or JobFinding.ServerFaultCaught)) // a fault is told on its own
                        .Where(finding => tellFlag || finding.Kind != JobFinding.CommandInProgressOn) // said once for each SolidWorks
                        .Select(finding => $"{(finding.Path.Length == 0 ? "" : Path.GetFileName(finding.Path) + ": ")}{finding.Detail}"));
                    if (summary.Length != 0)
                        Tell(summary);
                }
                else if (result.Error is { Code: ErrorCode.UserBusy } busy)
                    Tell(busy.Message);
                if (recycleDue)
                    _commands.Writer.TryWrite(Command.Wake); // the recycle waited for this job
                RefreshHold(); // no call, no hold
                Raise(WatchTargetChanged, "watchTarget");
                break;

            case InstancesMessage instances:
                lock (_gate)
                    _instances = instances;
                RaiseChanged();
                RaiseAvailability(); // a pinned instance may have become usable (§5.1 row 7a)
                Raise(InstancesReceived, instances, "instances");
                break;

            case HeartbeatMessage heartbeat:
                // Every second while a job runs (not logged): with the watchdog's dialog, whether the call is held (SPEC/02 §5.3).
                lock (_gate)
                {
                    if (_jobInFlight == heartbeat.JobId)
                        _heartbeat = Heartbeat.Next(_heartbeat, heartbeat.JobId, heartbeat.InComCallSince, _time);
                }
                RefreshHold();
                break;

            case FindingMessage finding:
                Raise(FindingReceived, finding, "finding");
                break;

            case ProgressMessage progress:
                Raise(ProgressReceived, progress, "progress");
                break;

            case SelectionResultMessage selected:
                OnSelectionResult(selected);
                break;

            case WriteBoundaryRequest transition:
                // Durable I/O cannot run on the private reader, and the worker STA waits for this decision: its own thread, so
                // a busy thread pool cannot delay it. Its deadline runs from here.
                var deadline = WriteBoundaryDeadline.Start(_time, transition);
                _ = Task.Factory.StartNew(() => ReplyWriteBoundaryAsync(sender, transition, deadline), CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
                break;

            default:
                _log.Event("worker.unexpectedMessage", message.GetType().Name);
                break;
        }
    }

    // Every request gets one final decision, and a reply is always attempted. A reply that cannot be delivered changes nothing:
    // the worker that asked is gone, and the durable record decides the interrupted change (DESIGN.md §12.10).
    private async Task ReplyWriteBoundaryAsync(WorkerProcess sender, WriteBoundaryRequest transition, WriteBoundaryDeadline deadline)
    {
        string? refusal;
        try
        {
            refusal = DecideWriteBoundary(sender, transition, deadline);
        }
#pragma warning disable CA1031 // A damaged or unavailable store must fail closed at the boundary, not fault the worker reader.
        catch (Exception error)
#pragma warning restore CA1031
        {
            // WriteAdmission.CommitBoundary answers committed itself once the stage is durable, so this failure came before it.
            refusal = "The bridge could not commit the requested durable stage.";
            _log.Event("write.boundaryFailed", $"{transition.Identity.ChangeId}: {error.Message}");
        }

        var ack = new WriteBoundaryAck(transition.Identity.JobId, transition.Identity.ChangeId,
            transition.WorkerGeneration, transition.Nonce, transition.Next, refusal is null, refusal);
        _log.Event("write.boundary", string.Create(CultureInfo.InvariantCulture,
            $"{transition.Identity.ChangeId} {transition.Next} {(refusal is null ? "committed" : "refused")} after {deadline.Time.GetElapsedTime(deadline.ReceivedAt).TotalMilliseconds:0} ms of {transition.DeadlineMs} ms"));
        if (!await sender.SendAsync(ack).ConfigureAwait(false))
            _log.Event("write.boundaryReplyLost", $"{transition.Identity.ChangeId}: {transition.Next}");
    }

    private string? DecideWriteBoundary(WorkerProcess sender, WriteBoundaryRequest transition, WriteBoundaryDeadline deadline)
    {
        if (!_gate.TryEnter(deadline.LockWait))
            return deadline.Refusal(transition.Next);
        try
        {
            var identity = transition.Identity;
            if (!(ReferenceEquals(_worker, sender) && _connected && !_loopEnded && _jobInFlight == identity.JobId &&
                sender.PipeName == transition.WorkerGeneration &&
                _connection is { State: ConnectionState.Attached, SwPid: var pid, SwStart: var started } &&
                pid == identity.Instance.Pid && started == identity.Instance.Start))
                return "The requesting worker generation, job or attached SolidWorks no longer matches.";
        }
        finally
        {
            _gate.Exit();
        }
        return CommitWriteBoundary is { } commit ? commit(transition, deadline) : "No approved write is bound to this worker.";
    }

    // At ready: the choice the worker was launched with holds; a recycle that asked for this worker is done.
    private void AnswerAtReady()
    {
        List<TaskCompletionSource<SelectionOutcome>> applied;
        List<TaskCompletionSource<string?>> recycled;
        lock (_gate)
        {
            applied = TakeSelectionWaitersLocked(_launchedVersion);
            _answeredVersion = Math.Max(_answeredVersion, _launchedVersion);
            // Only callers who asked an earlier worker: one who asked this worker the moment it became ready waits for the
            // one after it.
            recycled = [.. _recycleWaiters.Where(w => !ReferenceEquals(w.Of, _worker)).Select(w => w.Done)];
            _recycleWaiters.RemoveAll(w => !ReferenceEquals(w.Of, _worker));
        }
        var result = new SelectionOutcome(true);
        foreach (var waiter in applied)
            waiter.TrySetResult(result);
        foreach (var waiter in recycled)
            waiter.TrySetResult(null);
    }

    // SPEC/02 §4.1: an answer is paired with its selection by seq, never by order, so one extra or missing answer
    // never shifts the others. An answer for a seq not waiting (never sent to this worker, answered already, or
    // older than one answered) is logged and ignored.
    private void OnSelectionResult(SelectionResultMessage selected)
    {
        List<TaskCompletionSource<SelectionOutcome>>? answered = null; // null: a stray
        lock (_gate)
        {
            // An applied answer also answers older choices still waiting; a refused one only its own (SelectionPairing).
            if (_pairing.Answer(selected.Seq, selected.Applied) is { } closes)
            {
                answered = [.. _selectionWaiters.Where(w => closes.Closes(w.Version)).Select(w => w.Done)];
                _selectionWaiters.RemoveAll(w => closes.Closes(w.Version));
                if (closes.UpTo > _answeredVersion)
                    _answeredVersion = _selectionWaiters.Count == 0 ? closes.UpTo : Math.Min(closes.UpTo, _selectionWaiters.Min(w => w.Version) - 1);
            }
        }
        if (answered is null)
        {
            _log.Event("worker.selectionResultStray", string.Create(CultureInfo.InvariantCulture, $"seq {selected.Seq}: no selection with that number waits for an answer; ignored"));
            return;
        }
        _log.Event("worker.selectionResult", string.Create(CultureInfo.InvariantCulture, $"seq {selected.Seq} ") + (selected.Applied
            ? $"applied; attached to {(selected.Attached is { } on ? $"PID {on.Pid}" : "no SolidWorks")}"
            : $"refused: {selected.Reason}"));
        var outcome = SelectionOutcome.From(selected);
        foreach (var waiter in answered)
            waiter.TrySetResult(outcome);
    }

    // Holds _gate.
    private List<TaskCompletionSource<SelectionOutcome>> TakeSelectionWaitersLocked(long upTo)
    {
        var taken = _selectionWaiters.Where(w => w.Version <= upTo).Select(w => w.Done).ToList();
        _selectionWaiters.RemoveAll(w => w.Version <= upTo);
        return taken;
    }

    // The newest choice goes to the connected worker once (sends are serialised, so they reach it in order).
    private async Task SendLatestSelectionAsync(WorkerProcess worker)
    {
        await _selectionSend.WaitAsync().ConfigureAwait(false);
        try
        {
            SelectionMessage selection;
            lock (_gate)
            {
                if (!ReferenceEquals(_worker, worker) || !_connected || _selectionVersion <= _sentVersion)
                    return;
                _sentVersion = _selectionVersion;
                selection = _selection with { Seq = _sentVersion };
                _pairing.Sent(_sentVersion);
            }
            if (!await worker.SendAsync(selection).ConfigureAwait(false))
                _log.Event("worker.selectionNotSent", "the pipe is closed; the next worker gets the choice on its command line");
        }
        finally
        {
            _selectionSend.Release();
        }
    }

    private void FailRecycleWaiters(string why)
    {
        List<TaskCompletionSource<string?>> waiters;
        lock (_gate)
        {
            waiters = [.. _recycleWaiters.Select(w => w.Done)];
            _recycleWaiters.Clear();
        }
        foreach (var waiter in waiters)
            waiter.TrySetResult(why);
    }

    // The loop has ended: a command still queued (a Stop now behind the stop) is answered, as no one will read it.
    private void AnswerQueuedCommands(string why)
    {
        while (_commands.Reader.TryRead(out var command))
            command.Done?.TrySetResult(why);
    }

    // The supervisor ends: whoever waits is answered.
    private void EndWaiters(string why)
    {
        TaskCompletionSource<string?>? stopNow;
        lock (_gate)
        {
            stopNow = _stopNowDone;
            _stopNowDone = null;
        }
        stopNow?.TrySetResult(why);
        FailRecycleWaiters(why);
        foreach (var waiter in TakeAllSelectionWaiters())
            waiter.TrySetResult(new SelectionOutcome(false, why));
    }

    // Entering start_failed (SPEC/02 §9.2): no worker answers until Retry, so the choices waiting are kept for the next
    // start and their callers answered now; a pin change never waits on a worker that is not there.
    private void DeferSelectionWaiters()
    {
        var waiters = TakeAllSelectionWaiters();
        if (waiters.Count > 0)
            _log.Event("slot.selectionDeferred", $"{Slot}: start_failed; the instance choice applies at the next start");
        foreach (var waiter in waiters)
            waiter.TrySetResult(SelectionOutcome.NextStart);
    }

    private List<TaskCompletionSource<SelectionOutcome>> TakeAllSelectionWaiters()
    {
        lock (_gate)
        {
            var waiters = _selectionWaiters.Select(w => w.Done).ToList();
            _selectionWaiters.Clear();
            return waiters;
        }
    }

    /// <summary>
    /// Never two workers (SPEC/02 §8): a process of this slot whose handle is not signalled yet is still a worker, and
    /// no new one is started beside it.
    /// </summary>
    /// <param name="previous">The slot's last worker, or null.</param>
    /// <exception cref="InvalidOperationException">It has not exited.</exception>
    internal static void EnsureNoWorkerBeside(WorkerProcess? previous)
    {
        if (previous is not null && !previous.Exited.IsCompleted)
            throw new InvalidOperationException($"The slot's previous worker (pid {previous.Pid}) has not exited; a second worker is never started beside it.");
    }

    private void DeleteMarkerFor(JobId jobId)
    {
        lock (_gate)
        {
            if (_markerJob != jobId)
                return;
            _markerJob = null;
        }
        _inflight?.Delete();
    }

    // Holds _gate. SPEC/02 §5.1's row for the slot now.
    private SlotAnswer AnswerLocked()
    {
        var state = EffectiveStateLocked();
        var now = _time.GetUtcNow();
        var waitable = state == BridgeState.WaitingForSolidWorks && _waitingDialog is null && now - _since < _options.WaitingWaitableFor;
        // Row 4: the dialog replay holds for, as the watchdog sees it (with its text) or, until it does, as the worker named it.
        var recoveryDialog = state == BridgeState.WaitingForSolidWorks && _waitingDialog is { } title
            ? _watch.Dialog ?? new SeenDialog(0, title, null, _since)
            : null;
        var hold = HoldLocked();
        return SlotAnswer.For(new SlotSituation(
            state,
            _connection?.State ?? _readyConnectionState,
            _lastKnownConnection,
            recoveryDialog,
            waitable,
            PinWaitLocked(),
            hold.Held ? hold.Dialog : null,
            _deadlineKill is { } killing && _jobInFlight == killing,
            _unresponsiveAfterKill,
            _leftOpenBy?.Cause ?? LeftOpenCause.Unfinished,
            _leftOpenBy?.Dialog,
            _watch is { Starting: true, Answering: false } ? _watch.Dialog : null,
            _watch is { Starting: true, Answering: true } ? _watch.Dialog : null));
    }

    // Holds _gate. The pinned instance while the worker waits for it to become usable (SPEC/02 §9.2: it does not
    // fall back to another); null when nothing is pinned or the worker is attached to it or can be.
    private InstanceRef? PinWaitLocked()
    {
        if (_selection.Pinned is not { } pin)
            return null;
        if (_connection is { State: ConnectionState.Attached, SwPid: { } pid, SwStart: { } start } && pid == pin.Pid && start == pin.Start)
            return null;
        var seen = _instances?.List.FirstOrDefault(i => i.Pid == pin.Pid && (i.Start is null || i.Start == pin.Start));
        return seen is { Usable: true } ? null : pin;
    }

    private static string Describe(SelectionMessage selection) =>
        $"pinned={(selection.Pinned is { } p ? Endpoints.FormatInstance(p.Pid, p.Start) : "-")} excluded=[{string.Join(",", selection.Excluded.Select(e => Endpoints.FormatInstance(e.Pid, e.Start)))}]"
        + (selection.AllowedOnly is { } allowed ? $" allowedOnly=[{string.Join(",", allowed.Select(e => Endpoints.FormatInstance(e.Pid, e.Start)))}]" : "");

    private void OnRecovery(RecoveryMessage recovery)
    {
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            switch (recovery.Stage)
            {
                case RecoveryStage.Waiting:
                    _startClock?.Pause(now);
                    _unresponsiveAfterKill = false; // the new worker's recovery stage: row 5 or 4 says the rest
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
                    _leftOpenBy = recovery;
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
                    _leftOpenBy = null;
                    _leftOpenInstance = null;
                    if (_ready)
                        SetStateLocked(BridgeState.Ready, recovery.Since);
                    else if (_state == BridgeState.WaitingForSolidWorks)
                        SetStateLocked(BridgeState.Recovering, recovery.Since);
                    break;
            }
            if (recovery.Stage is RecoveryStage.Done or RecoveryStage.LeftOpen)
                _recoveryReport = recovery.Report; // each recovery's own report, none included
            _unresponsiveAfterKill = false; // the new worker reached its recovery stage (SPEC/02 §6)
            _recoveryStage = recovery.Stage;
            _waitingDialog = recovery.Stage == RecoveryStage.Waiting ? recovery.Dialog : null;
        }
        _log.Event("worker.recovery", $"{recovery.Stage} since {recovery.Since:O}{(recovery.Dialog is { } dialog ? $"; a SolidWorks dialog is up: '{dialog}'" : "")}{(recovery.Report is { } said ? $"; reported: {said}" : "")}");
        RaiseChanged();
        RaiseAvailability();
        Raise(WatchTargetChanged, "watchTarget");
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
        _leftOpenBy = null;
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
                    command.Done?.TrySetResult("the worker had ended"); // a Stop now for a worker that is gone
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
                command.Done?.TrySetResult("the worker had ended");
            }
            catch (OperationCanceledException)
            {
                return Command.Stop;
            }
        }
    }

    private void RaiseAvailability() => Raise(AvailabilityChanged, "availability");

    private void RaiseChanged() => Raise(Changed, "changed");

    private void Raise<T>(Action<T>? handler, T argument, string what)
    {
        try
        {
            handler?.Invoke(argument);
        }
#pragma warning disable CA1031 // A listener must not break the supervisor.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _log.Event("worker.listenerFailed", $"{what}: {ex.GetType().Name}: {ex.Message}");
        }
    }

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
        Recycled,
    }

    /// <param name="Kind">How the worker's run ended.</param>
    /// <param name="End">How the process ended, when it did.</param>
    /// <param name="Uptime">How long it had been ready.</param>
    /// <param name="HadJob">Whether a job was in flight when it ended.</param>
    /// <param name="Stage">The last recovery stage it reported, if any.</param>
    /// <param name="Killed">A recycled worker had to be killed: the next one recovers.</param>
    private sealed record Outcome(OutcomeKind Kind, WorkerEnd? End = null, TimeSpan Uptime = default, bool HadJob = false, RecoveryStage? Stage = null, bool Killed = false);

    private sealed class RunDispatch(JobId job)
    {
        public JobId Job { get; } = job;
        public TaskCompletionSource Sent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool EndedByActKill;
    }

    private sealed record ActStop(TaskCompletionSource<string?> Done, bool Cooperative)
    {
        public TaskCompletionSource Force { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private enum CommandKind
    {
        Wake,
        Stop,
        Retry,
        Kill,
        Recycle,
        StopNow,
    }

    /// <param name="Kind">What to do.</param>
    /// <param name="JobId">The job a Kill is for.</param>
    /// <param name="Why">Why a Recycle was asked.</param>
    /// <param name="Worker">The worker a Recycle was asked of: a later worker drops it.</param>
    /// <param name="Done">A Stop now's caller, answered when it is done.</param>
    /// <param name="Act">The shared stop request for a write act.</param>
    private sealed record Command(CommandKind Kind, JobId? JobId = null, string? Why = null, WorkerProcess? Worker = null,
        TaskCompletionSource<string?>? Done = null, ActStop? Act = null)
    {
        public static Command StopNowFor(JobId jobId, WorkerProcess worker, TaskCompletionSource<string?> done, ActStop? act) =>
            new(CommandKind.StopNow, jobId, Worker: worker, Done: done, Act: act);

        public static Command RecycleFor(string why, WorkerProcess? worker) => new(CommandKind.Recycle, Why: why, Worker: worker);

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
