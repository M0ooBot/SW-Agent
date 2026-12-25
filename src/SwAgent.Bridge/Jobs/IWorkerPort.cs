using SwAgent.Bridge.Watchdog;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;

namespace SwAgent.Bridge.Jobs;

/// <summary>Whether jobs can go to the worker now, and if not, what the agent is told (SPEC/01 §5.4).</summary>
/// <param name="Ready">A worker is ready for jobs.</param>
/// <param name="Waitable">Not ready, but likely to be soon (starting, recovering): a call waits its 5 s for it; otherwise it is answered <c>sw_busy</c> at once.</param>
/// <param name="What">The <c>what</c> of <c>sw_busy</c> while not ready.</param>
/// <param name="Since">Since when.</param>
internal sealed record WorkerAvailability(bool Ready, bool Waitable, string What, DateTimeOffset Since)
{
    /// <summary>Ready for jobs.</summary>
    /// <param name="since">Since when.</param>
    /// <returns>The availability.</returns>
    public static WorkerAvailability ReadyNow(DateTimeOffset since) => new(true, true, "ready", since);

    /// <summary>A SolidWorks dialog holds the running job's call or recovery (SPEC/02 §5.1 rows 4 and 10): calls get <c>sw_modal_dialog</c> with it at once.</summary>
    public SeenDialog? Dialog { get; init; }

    /// <summary>With <see cref="Dialog"/>: it holds recovery (row 4) rather than a job's call (row 10).</summary>
    public bool DialogHoldsRecovery { get; init; }

    /// <summary>With <see cref="Dialog"/>: it holds a starting SolidWorks while nothing is attached (row 8a, SPEC/11 §14).</summary>
    public bool DialogHoldsStart { get; init; }
}

/// <summary>Which tray stop controls a running bridge job supports.</summary>
internal enum TrayStopMode { Legacy, WriteAct, OwnedDocumentAct }

/// <summary>How a worker process ended.</summary>
internal enum WorkerEndKind
{
    /// <summary>It exited by itself (crash, protocol failure, or a shutdown it was asked for).</summary>
    Exited,

    /// <summary>The bridge killed it for a job past its deadline.</summary>
    DeadlineKill,

    /// <summary>The bridge stopped it for another reason (start timeout, protocol error, shutdown).</summary>
    Stopped,

    /// <summary>The bridge killed it for tray Stop now (SPEC/02 §6): recovery runs as after a deadline kill.</summary>
    StoppedFromTray,
}

/// <summary>A worker process ended.</summary>
/// <param name="Kind">How.</param>
/// <param name="ExitCode">Its exit code, when known.</param>
/// <param name="Reason">What happened, for the log.</param>
/// <param name="Pid">The worker process ID, when known.</param>
/// <param name="SolidWorksExited">The exact SolidWorks generation also ended during the active job.</param>
/// <param name="InputHeldAtKill">The owned act still held SolidWorks input when the worker kill was claimed.</param>
/// <param name="WorkerGeneration">The exact ended worker's generation.</param>
internal sealed record WorkerEnd(WorkerEndKind Kind, int? ExitCode, string Reason, int? Pid = null, bool SolidWorksExited = false,
    bool InputHeldAtKill = false, string? WorkerGeneration = null)
{
    /// <summary>
    /// The bridge is quitting. No result of the job in flight will be read, so its outcome is unknown. The worker may still run
    /// (the kill switched off, or a stop the supervisor never took); it ends with the bridge.
    /// </summary>
    public bool Quitting { get; init; }

    /// <summary>The quit's own stop of the worker killed it.</summary>
    public bool Killed { get; init; }

    /// <summary>The job is given up on, but its worker has not ended: it could not be stopped.</summary>
    public bool StillRunning { get; init; }

    /// <summary><c>STATUS_STACK_OVERFLOW</c>: a process that overflowed its stack ends with this code.</summary>
    public const int StackOverflowExitCode = unchecked((int)0xC00000FD);

    /// <summary>Whether the process ended from a stack overflow.</summary>
    public bool IsStackOverflow => ExitCode == StackOverflowExitCode;
}

/// <summary>
/// The scheduler's view of the worker (<see cref="Worker.WorkerSupervisor"/> in the bridge, a fake in
/// tests): whether it takes jobs, sending jobs and cancels, and what it reports back.
/// </summary>
internal interface IWorkerPort
{
    /// <summary>Whether jobs can be sent now.</summary>
    WorkerAvailability Availability { get; }

    /// <summary>Raised when <see cref="Availability"/> changes.</summary>
    event Action? AvailabilityChanged;

    /// <summary>Raised for each <c>phase</c> message.</summary>
    event Action<PhaseMessage>? PhaseReceived;

    /// <summary>A worker is entering a planned owned document stage.</summary>
    event Action<StageMessage>? StageReceived;

    event Action<RunStartedMessage>? RunStarted;

    /// <summary>Raised for each <c>result</c> message.</summary>
    event Action<ResultMessage>? ResultReceived;

    /// <summary>Raised when the worker that was running jobs ends.</summary>
    event Action<WorkerEnd>? WorkerEnded;

    /// <summary>Raised for each worker <c>progress</c> line (SPEC/02 §4.1).</summary>
    event Action<ProgressMessage>? ProgressReceived;

    /// <summary>Structured evidence from an in-progress verified read.</summary>
    event Action<FindingMessage>? FindingReceived;

    /// <summary>
    /// Why a <c>sw_not_running</c> from the worker is so, when the bridge knows more (SPEC/02 §9.3): <c>elevation-mismatch</c>
    /// when every running SolidWorks is unreachable for that reason; else null.
    /// </summary>
    string? NotRunningReason { get; }

    /// <summary>Whether a SolidWorks dialog is up and whether it holds the job's call (SPEC/02 §5.3), now.</summary>
    /// <param name="jobId">The running job.</param>
    /// <returns>The hold state.</returns>
    HoldState HoldOf(JobId jobId);

    /// <summary>Sends a job to the ready worker.</summary>
    /// <param name="run">The job.</param>
    /// <param name="sending">Called immediately before attempting the transport write.</param>
    /// <param name="stopMode">The tray stop behavior for this job.</param>
    /// <returns>False when the run could not be written.</returns>
    Task<bool> TrySendAsync(RunMessage run, Action sending, TrayStopMode stopMode = TrayStopMode.Legacy);

    /// <summary>Asks the worker to cancel a job (cooperative: the worker sets the job's token).</summary>
    /// <param name="jobId">The job.</param>
    /// <returns>A task that completes when the message is sent (or could not be).</returns>
    Task CancelAsync(JobId jobId);

    /// <summary>A job passed its hard deadline (SPEC/01 §5.4): the port kills the worker, or, with the kill switched off, asks it to cancel.</summary>
    /// <param name="jobId">The job.</param>
    /// <param name="what">Which deadline passed.</param>
    void DeadlinePassed(JobId jobId, string what);

    /// <summary>Publishes the current effective compute deadline for an opted-in job.</summary>
    void UpdateJobClock(JobClockMessage clock) { }
}
