using System.Globalization;
using System.Text.Json;
using SwAgent.Bridge.Tools;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;

namespace SwAgent.Bridge.Jobs;

/// <summary>Where a job is (SPEC/01 §5.3); the <c>stage</c> of a pending answer.</summary>
internal enum JobStage
{
    /// <summary>Waiting for the worker.</summary>
    Queued,

    /// <summary>Compiling a query.</summary>
    Compiling,

    /// <summary>Opening a document (counted against the open deadline).</summary>
    OpeningDocument,

    /// <summary>Running.</summary>
    Running,

    /// <summary>Converting the value to JSON.</summary>
    Serialising,

    /// <summary>Finished: <see cref="Job.Result"/> holds the answer.</summary>
    Done,
}

/// <summary>Why the bridge asked the worker to cancel a job.</summary>
internal enum CancelReason
{
    /// <summary>Not cancelled.</summary>
    None,

    /// <summary><c>sw_cancel</c> from the owning session.</summary>
    Owner,

    /// <summary>The job passed its deadline and the kill is not available (SPEC/01 gate): it was asked to stop instead.</summary>
    Deadline,
}

/// <summary>What a session asks the worker to do.</summary>
/// <param name="SessionId">The owning session (the shim's session id).</param>
/// <param name="Tool">The tool name the agent called (<c>sw_query</c> for a query).</param>
/// <param name="Kind">Tool or query.</param>
/// <param name="Payload">The arguments, as the worker reads them.</param>
/// <param name="Caller">The session's caller.</param>
/// <param name="Deadlines">The job's deadlines.</param>
internal sealed record JobRequest(string SessionId, string Tool, JobKind Kind, JsonElement Payload, CallerInfo Caller, JobDeadlines Deadlines);

/// <summary>
/// One SolidWorks-touching call (SPEC/01 §5.3): its id, owner, stage, deadline accounting and, once
/// finished, its result. Mutated only by <see cref="JobScheduler"/> under its lock; readers wait for
/// changes through <see cref="ChangedAsync"/>.
/// </summary>
internal sealed class Job
{
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _computeMs;
    private DateTimeOffset? _computeSince;
    private DateTimeOffset? _openSince;

    public Job(JobId id, JobRequest request, DateTimeOffset createdAt)
    {
        Id = id;
        Request = request;
        CreatedAt = createdAt;
    }

    public JobId Id { get; }

    public JobRequest Request { get; }

    public DateTimeOffset CreatedAt { get; }

    /// <summary>When the job went to the worker.</summary>
    public DateTimeOffset? DispatchedAt { get; private set; }

    /// <summary>When the job finished.</summary>
    public DateTimeOffset? FinishedAt { get; private set; }

    // Volatile: readers outside the scheduler's lock read the stage, then (when Done) the result
    // written before it.
    private volatile JobStage _stage = JobStage.Queued;

    public JobStage Stage => _stage;

    /// <summary>The final answer, once <see cref="Stage"/> is <see cref="JobStage.Done"/>.</summary>
    public ToolResult? Result { get; private set; }

    /// <summary>Where the time went in the worker, when it answered.</summary>
    public JobTiming? Timing { get; private set; }

    public CancelReason CancelReason { get; set; }

    /// <summary>Whether the deadline has been reported (it is acted on once).</summary>
    public bool DeadlinePassed { get; set; }

    /// <summary>What deadline passed, for the agent (set with <see cref="DeadlinePassed"/>).</summary>
    public string? DeadlineWhat { get; set; }

    /// <summary>The time the job waited before it went to the worker.</summary>
    public TimeSpan QueueWait => (DispatchedAt ?? FinishedAt ?? CreatedAt) - CreatedAt;

    public bool IsDone => Stage == JobStage.Done;

    /// <summary>A task that completes at the next change of stage (or at once if done).</summary>
    public Task ChangedAsync() => Volatile.Read(ref _changed).Task;

    /// <summary>The run message for the worker.</summary>
    public RunMessage ToRunMessage() => new(
        Id,
        Request.Kind,
        Request.Payload,
        Request.Caller,
        Request.Deadlines,
        Request.Kind == JobKind.Tool ? Request.Tool : null);

    internal void MarkDispatched(DateTimeOffset now)
    {
        DispatchedAt = now;
        _computeSince = now;
        SetStage(JobStage.Running);
    }

    internal void MarkRequeued()
    {
        DispatchedAt = null;
        _computeSince = null;
        _computeMs = 0;
        SetStage(JobStage.Queued);
    }

    internal void EnterPhase(JobPhase phase, DateTimeOffset now)
    {
        var opening = phase == JobPhase.OpeningDocument;
        if (opening && _openSince is null)
        {
            StopCompute(now);
            _openSince = now; // each open has its own deadline
        }
        else if (!opening && _openSince is not null)
        {
            _openSince = null;
            _computeSince = now;
        }
        SetStage(phase switch
        {
            JobPhase.Compiling => JobStage.Compiling,
            JobPhase.OpeningDocument => JobStage.OpeningDocument,
            JobPhase.Serialising => JobStage.Serialising,
            _ => JobStage.Running,
        });
    }

    /// <summary>Whether a deadline has passed (SPEC/01 §5.3: compute time excluding opens; each open separately).</summary>
    /// <param name="now">The time.</param>
    /// <param name="what">Which deadline, for the agent.</param>
    /// <returns>True when past one.</returns>
    internal bool IsPastDeadline(DateTimeOffset now, out string? what)
    {
        what = null;
        if (DispatchedAt is null || IsDone)
            return false;
        if (_openSince is { } open && now - open > TimeSpan.FromMilliseconds(Request.Deadlines.OpenMs))
        {
            what = $"opening a document took longer than its {Seconds(Request.Deadlines.OpenMs)} deadline";
            return true;
        }
        var compute = _computeMs + (_computeSince is { } since ? (long)(now - since).TotalMilliseconds : 0);
        if (compute > Request.Deadlines.ComputeMs)
        {
            what = $"the call ran past its {Seconds(Request.Deadlines.ComputeMs)} deadline";
            return true;
        }
        return false;
    }

    internal void Complete(ToolResult result, JobTiming? timing, DateTimeOffset now)
    {
        Result = result;
        Timing = timing;
        FinishedAt = now;
        SetStage(JobStage.Done);
    }

    private void StopCompute(DateTimeOffset now)
    {
        if (_computeSince is { } since)
            _computeMs += (long)(now - since).TotalMilliseconds;
        _computeSince = null;
    }

    private void SetStage(JobStage stage)
    {
        _stage = stage;
        var previous = Interlocked.Exchange(ref _changed, stage == JobStage.Done ? _changed : new(TaskCreationOptions.RunContinuationsAsynchronously));
        previous.TrySetResult();
    }

    private static string Seconds(int ms) => string.Create(CultureInfo.InvariantCulture, $"{ms / 1000.0:0.#} s");
}

/// <summary>Wire names of <see cref="JobStage"/>.</summary>
internal static class JobStages
{
    /// <summary>The stage as a pending answer names it.</summary>
    /// <param name="stage">The stage.</param>
    /// <returns><c>queued</c>, <c>compiling</c>, <c>opening-document</c>, <c>running</c>, <c>serialising</c> or <c>done</c>.</returns>
    public static string ToWire(this JobStage stage) => stage switch
    {
        JobStage.Queued => "queued",
        JobStage.Compiling => "compiling",
        JobStage.OpeningDocument => "opening-document",
        JobStage.Running => "running",
        JobStage.Serialising => "serialising",
        JobStage.Done => "done",
        _ => throw new ArgumentOutOfRangeException(nameof(stage), stage, null),
    };
}
