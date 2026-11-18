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
}

/// <summary>How a worker process ended.</summary>
internal enum WorkerEndKind
{
    /// <summary>It exited by itself (crash, protocol failure, or a shutdown it was asked for).</summary>
    Exited,

    /// <summary>The bridge killed it for a job past its deadline.</summary>
    DeadlineKill,

    /// <summary>The bridge stopped it for another reason (start timeout, protocol error, shutdown).</summary>
    Stopped,
}

/// <summary>A worker process ended.</summary>
/// <param name="Kind">How.</param>
/// <param name="ExitCode">Its exit code, when known.</param>
/// <param name="Reason">What happened, for the log.</param>
internal sealed record WorkerEnd(WorkerEndKind Kind, int? ExitCode, string Reason)
{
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

    /// <summary>Raised for each <c>result</c> message.</summary>
    event Action<ResultMessage>? ResultReceived;

    /// <summary>Raised when the worker that was running jobs ends.</summary>
    event Action<WorkerEnd>? WorkerEnded;

    /// <summary>Sends a job to the ready worker.</summary>
    /// <param name="run">The job.</param>
    /// <returns>False when no worker could take it (it stays queued).</returns>
    Task<bool> TrySendAsync(RunMessage run);

    /// <summary>Asks the worker to cancel a job (cooperative: the worker sets the job's token).</summary>
    /// <param name="jobId">The job.</param>
    /// <returns>A task that completes when the message is sent (or could not be).</returns>
    Task CancelAsync(JobId jobId);

    /// <summary>A job passed its hard deadline (SPEC/01 §5.4): the port kills the worker, or, with the kill switched off, asks it to cancel.</summary>
    /// <param name="jobId">The job.</param>
    /// <param name="what">Which deadline passed.</param>
    void DeadlinePassed(JobId jobId, string what);
}
