using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Watchdog;
using SwAgent.Core;
using SwAgent.Core.Errors;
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

    /// <summary>Capturing the verified read baseline.</summary>
    Preflighting,

    /// <summary>Capturing the approved backups.</summary>
    BackingUp,

    /// <summary>Executing the verified script callback.</summary>
    Acting,

    /// <summary>The script body ended and its read is being verified.</summary>
    Verifying,

    /// <summary>Recovering the prior state after a restore failure.</summary>
    Compensating,

    /// <summary>Its call is held by a SolidWorks dialog (SPEC/02 §5.3): its deadline is suspended until the dialog closes.</summary>
    WaitingForDialog,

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

internal sealed record ServiceJobAttribution(string ClientName, string? InitiatingSessionId, string? StudyId, string? BridgeJobId = null)
{
    public bool SessionOwned { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Extension { get; init; }

    internal string? MonitorInitiator => SessionOwned && InitiatingSessionId is { } owner
        ? AgentSession.SessionRef(owner) : InitiatingSessionId;

    public JsonObject ToJson()
    {
        var result = new JsonObject
        {
            ["client"] = ClientName,
            ["initiatingSession"] = InitiatingSessionId is { } session ? AgentSession.SessionRef(session) : null,
            ["studyId"] = StudyId,
        };
        if (Extension is not null)
            result["extension"] = Extension;
        if (BridgeJobId is not null)
            result["jobId"] = BridgeJobId;
        return result;
    }
}

internal sealed record DurableJobAttribution(string? ChangeId, string PublicTool);

/// <summary>What a session asks the worker to do.</summary>
/// <param name="SessionId">The owning session (the shim's session id).</param>
/// <param name="Tool">The tool name the agent called (<c>sw_query</c> for a query).</param>
/// <param name="Kind">Tool or query.</param>
/// <param name="Payload">The arguments, as the worker reads them.</param>
/// <param name="Caller">The session's caller.</param>
/// <param name="Deadlines">The job's deadlines.</param>
/// <param name="ResultReader">Who reads the result: the scheduler applies the client result cap only to a result a client reads.
/// Every submitter states it: there is no default (issue #18).</param>
/// <param name="WriteOverlap">The active write overlap recorded when the read was admitted, if any.</param>
/// <param name="Service">The registered service initiating the job, when present.</param>
/// <param name="Durable">The public change that owns this worker job.</param>
/// <param name="Origin">The owning session's display client and caller kind, when known: named to other clients this job holds up.</param>
/// <param name="StopMode">The tray stop behavior for this job.</param>
/// <param name="CaptureOwnershipInventory">Whether the worker records its ownership inventory before this stage.</param>
/// <param name="OwnedStagePlan">The finite hang-guard stages for an owned operation.</param>
internal sealed record JobRequest(string SessionId, string Tool, JobKind Kind, JsonElement Payload, CallerInfo Caller, JobDeadlines Deadlines,
    JobResultReader ResultReader, ReadWriteOverlap? WriteOverlap = null, ServiceJobAttribution? Service = null,
    DurableJobAttribution? Durable = null, JobOrigin? Origin = null, TrayStopMode StopMode = TrayStopMode.Legacy,
    bool CaptureOwnershipInventory = false, OwnedStagePlan? OwnedStagePlan = null);

internal sealed record ActiveOwnedStage(string? MemberRef, string Name, long Sequence, int AllowanceMs)
{
    internal JsonObject ToJson()
    {
        var fields = new JsonObject { ["stage"] = Name, ["sequence"] = Sequence, ["allowanceMs"] = AllowanceMs };
        if (MemberRef is not null)
            fields["memberRef"] = MemberRef;
        return fields;
    }
}

/// <summary>
/// Who reads a job's result. The 20,000-character result cap (DESIGN.md §10.1) is a presentation limit for what a client sees;
/// it must never cut protocol data the bridge reads itself (issue #18).
/// </summary>
internal enum JobResultReader
{
    /// <summary>A client: the scheduler cuts the result to the cap as the job finishes.</summary>
    Client,

    /// <summary>
    /// The bridge: a job whose result is the bridge's own evidence, such as a write's private preflight, act and recovery jobs,
    /// a study variant's act and the study slot's inventory check. The scheduler keeps the result whole until the bridge takes it
    /// (<see cref="JobScheduler.TakeResult"/>); then the job keeps only the result within the cap. Whatever the bridge passes on
    /// to a client is capped where the client receives it.
    /// </summary>
    Bridge,
}

/// <summary>Who a job works for, as other clients may see it.</summary>
/// <param name="Agent">The owning session's display client.</param>
/// <param name="Caller">Where the owning session runs, when known (a recovery runs for a session that may be gone).</param>
internal sealed record JobOrigin(string Agent, CallerPlatform? Caller);

/// <summary>
/// One SolidWorks-touching call (SPEC/01 §5.3): its id, owner, stage, deadline accounting and, once
/// finished, its result. Mutated only by <see cref="JobScheduler"/> under its lock; readers wait for
/// changes through <see cref="ChangedAsync"/> and follow its stages and the worker's progress lines through
/// <see cref="Observe"/> (MCP progress, SPEC/02 §10.6). While a dialog holds its call (SPEC/02 §5.3) its deadline
/// clock stands still: the time held is added to the deadline of its current phase.
/// </summary>
internal sealed class Job
{
    /// <summary>The grace a job past its deadline gets when a hold ends (SPEC/02 §5.3).</summary>
    public static readonly TimeSpan HoldGrace = TimeSpan.FromSeconds(30);

    private readonly Lock _observersGate = new();
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<(string? Member, string Stage), OwnedStageAllowance>? _remainingOwnedStages;
    private volatile ActiveOwnedStage? _ownedStage;
    internal ActiveOwnedStage? OwnedStage => _ownedStage;

    private long _computeMs;
    private DateTimeOffset? _computeSince;
    private const int StandardSnippetPhaseMs = 600_000;
    private DateTimeOffset? _openSince;
    private DateTimeOffset? _snippetPhaseSince;
    private JobPhase _snippetPhase;
    private string? _expiredSnippetPhase;

    internal bool ExtensionDeadlineCharge { get; set; }

    internal string? ExpiredPriorSnippetPhase => _expiredSnippetPhase;

    internal JobError? CallbackError { get; private set; }
    private DateTimeOffset? _heldSince;
    private JobStage _stageBeforeHold;
    private SeenDialog? _heldDialog;
    private List<Action<string>> _observers = [];
    private readonly List<JobFinding> _findings = [];
    private string[] _recentProgress = [];

    private readonly Action<ToolResult>? _onCompleted;
    private int _observedTiming;
    private readonly SlotId? _completionReceiptSlot;
    private volatile QueueState _queueState = new(null, null, null, null, null);
    private volatile bool _sendAttempted;

    private sealed record QueueState(DateTimeOffset? Offered, DateTimeOffset? Ended, JobTiming? Timing,
        string? Outcome, bool? Dispatched);

    public Job(JobId id, JobRequest request, DateTimeOffset createdAt, Action<ToolResult>? onCompleted = null,
        SlotId? completionReceiptSlot = null)
    {
        Id = id;
        Request = request;
        CreatedAt = createdAt;
        _onCompleted = onCompleted;
        _completionReceiptSlot = completionReceiptSlot;
        if (request.OwnedStagePlan is { } plan)
            _remainingOwnedStages = plan.Stages.ToDictionary(stage => (stage.MemberRef, stage.Stage));
    }

    public JobId Id { get; }

    public JobRequest Request { get; }

    public DateTimeOffset CreatedAt { get; }

    /// <summary>When the job went to the worker.</summary>
    public DateTimeOffset? DispatchedAt => _queueState.Offered;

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

    internal JobTiming? TakeObservationTiming() =>
        Timing is { } timing && Interlocked.Exchange(ref _observedTiming, 1) == 0 ? timing : null;

    // True once, for a finished job the worker gave no timing for, so that it is logged once.
    internal bool TakeUnanswered() => Timing is null && Interlocked.Exchange(ref _observedTiming, 1) == 0;

    public CancelReason CancelReason { get; set; }

    /// <summary>Whether the deadline has been reported (it is acted on once).</summary>
    public bool DeadlinePassed { get; set; }

    /// <summary>What deadline passed, for the agent (set with <see cref="DeadlinePassed"/>).</summary>
    public string? DeadlineWhat { get; set; }

    /// <summary>Whether a dialog holds its call now (SPEC/02 §5.3).</summary>
    public bool IsHeld => _heldSince is not null;

    /// <summary>The dialog holding its call, while one does (its text may come a moment later).</summary>
    public SeenDialog? HeldDialog => Volatile.Read(ref _heldDialog);

    /// <summary>A hold ended past a deadline: no kill before this (SPEC/02 §5.3's 30 s grace).</summary>
    public DateTimeOffset? GraceUntil { get; private set; }

    /// <summary>A kill fell due with a dialog seen but the call not held: it is decided at this time, after waiting for heartbeats (SPEC/02 §5.3).</summary>
    public DateTimeOffset? DecideBy { get; set; }

    /// <summary>What the job waited behind when it was refused for contention (set by the scheduler before it completes).</summary>
    public QueueHolder? BlockedBy { get; internal set; }

    /// <summary>The time the job waited before it went to the worker.</summary>
    public TimeSpan QueueWait => (DispatchedAt ?? FinishedAt ?? CreatedAt) - CreatedAt;

    internal QueueJobReceipt Receipt(SlotId slot, string? changeStage, DateTimeOffset now, bool pending = false)
    {
        var receipt = _queueState;
        var end = receipt.Ended ?? now;
        var queuedUntil = receipt.Offered ?? end;
        return new(Id.Value, slot.Value, changeStage,
            QueueJobReceipt.Elapsed(CreatedAt, queuedUntil),
            receipt.Dispatched == true ? receipt.Timing?.TotalMs ?? QueueJobReceipt.Elapsed(queuedUntil, end) : null,
            receipt.Timing?.RunMs, receipt.Outcome is not null ? receipt.Dispatched : receipt.Dispatched ?? false,
            pending ? "pending" : receipt.Outcome ?? "pending", BlockedBy, OwnedStage);
    }

    internal WorkerEnd? EndedWorker { get; set; }
    internal string? EndedWorkerGeneration => EndedWorker?.WorkerGeneration;

    internal bool SendAttempted => _sendAttempted;

    internal void MarkSendAttempted() => _sendAttempted = true;

    internal void ConfirmDispatch()
    {
        if (_queueState is { Dispatched: null, Ended: null } receipt)
            _queueState = receipt with { Dispatched = true };
    }

    internal void MarkWorkerFinished(DateTimeOffset now, ResultMessage result)
    {
        // The bridge requests an explicit start for each job. Runner results can carry compile
        // timings even when the job did not enter the STA.
        var receipt = _queueState;
        _queueState = result.ExecutionSkipped || receipt.Dispatched != true
            ? receipt with { Ended = now, Dispatched = false }
            : receipt with { Ended = now, Timing = result.Timing };
    }

    public bool IsVerifying => Stage is JobStage.Verifying or JobStage.Compensating ||
        (IsHeld && _stageBeforeHold is JobStage.Verifying or JobStage.Compensating);

    private bool HasStagedDeadline => Request.Kind == JobKind.Snippet ||
        Request.Tool is LivePartWriteScope.Tool or LivePartWriteRequest.Tool or CreatedPartWriteScope.Tool or CreatedPartWriteRequest.Tool
            or FirstSaveWriteScope.Tool or FirstSaveWriteRequest.Tool ||
        Request.Tool == WriteRestoreRequest.Tool && Request.Payload.ValueKind == JsonValueKind.Object &&
        Request.Payload.TryGetProperty("plan", out var plan) && plan.ValueKind == JsonValueKind.Object &&
        plan.TryGetProperty("loadedAssembly", out var loaded) && loaded.ValueKind == JsonValueKind.Object;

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
        Request.Kind == JobKind.Tool ? Request.Tool : null)
        {
            ReportExecutionStart = true,
            CaptureOwnershipInventory = Request.CaptureOwnershipInventory,
            OwnedStagePlan = Request.OwnedStagePlan,
        };

    internal void MarkDispatched(DateTimeOffset now)
    {
        _queueState = _queueState with { Offered = now };
        _computeSince = now;
        if (Request.OwnedStagePlan is { } plan)
            _ownedStage = new(null, plan.Stages[0].Stage, 0, plan.InitialAllowanceMs);
        else if (HasStagedDeadline)
        {
            _snippetPhase = JobPhase.Compiling;
            _snippetPhaseSince = now;
        }
        SetStage(JobStage.Running);
    }

    internal void MarkRequeued()
    {
        _queueState = _queueState with { Offered = null };
        _sendAttempted = false;
        _computeSince = null;
        _computeMs = 0;
        _ownedStage = null;
        _snippetPhaseSince = null;
        _expiredSnippetPhase = null;
        SetStage(JobStage.Queued);
    }

    internal bool TryEnterOwnedStage(StageMessage message, DateTimeOffset now)
    {
        var key = (message.MemberRef, message.Stage);
        if (_ownedStage is not { } current || _remainingOwnedStages is not { } stages ||
            IsDone || CancelReason != CancelReason.None || DeadlinePassed ||
            message.Seq != current.Sequence + 1 ||
            (current.Sequence == 0 && key != (null, "setup")) ||
            !stages.TryGetValue(key, out var allowance) ||
            (IsPastDeadline(now, out _) && !(GraceUntil is { } grace && now < grace)))
            return false;

        if (allowance.Starts == 1)
            stages.Remove(key);
        else
            stages[key] = allowance with { Starts = allowance.Starts - 1 };

        if (current.Sequence > 0)
        {
            if (IsHeld)
                Rebase(now);
            _computeSince = now;
            _computeMs = 0;
            GraceUntil = null;
            DecideBy = null;
        }
        _ownedStage = new(message.MemberRef, message.Stage, message.Seq, allowance.AllowanceMs);
        return true;
    }

    /// <summary>
    /// Whether the worker reported that this read runs as an observed read (SPEC/11 §6.1): it holds no write slot and blocks no
    /// write, so a call queued behind it waits for it (<see cref="JobScheduler"/>). Set only from the worker's phase, never from the
    /// request: an <c>auto</c> read the worker resolved to verified keeps the queue's usual <c>sw_busy</c>.
    /// </summary>
    internal bool RunsObserved { get; private set; }

    internal void MarkObserved() => RunsObserved = true;

    internal void EnterPhase(JobPhase phase, DateTimeOffset now, JobError? callbackError = null)
    {
        if (IsHeld)
            Rebase(now); // the time held so far counts for the phase it was held in
        if (HasStagedDeadline)
        {
            if (phase != _snippetPhase)
            {
                _expiredSnippetPhase ??= ExpiredSnippetPhase(now);
                _snippetPhase = phase;
                _snippetPhaseSince = now;
                DecideBy = null;
            }
            if (callbackError is not null)
                CallbackError = callbackError;
        }
        else if (Request.OwnedStagePlan is null)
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
        }
        var stage = StageOf(phase);
        if (IsHeld)
            _stageBeforeHold = stage; // still waiting for the dialog; the stage comes back when it closes
        else
            SetStage(stage);
    }

    /// <summary>A dialog holds the job's call (SPEC/02 §5.3): its deadline clock stops; its stage is <c>waiting-for-dialog</c>.</summary>
    /// <param name="now">The time.</param>
    /// <param name="dialog">The dialog.</param>
    internal void HoldBegin(DateTimeOffset now, SeenDialog dialog)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        if (IsHeld || IsDone)
            return;
        _heldSince = now;
        Volatile.Write(ref _heldDialog, dialog);
        DecideBy = null;
        _stageBeforeHold = Stage;
        SetStage(JobStage.WaitingForDialog);
    }

    /// <summary>The dialog holding the call, seen again (its text read meanwhile).</summary>
    /// <param name="dialog">The dialog.</param>
    internal void UpdateHeldDialog(SeenDialog dialog)
    {
        if (IsHeld && HeldDialog != dialog)
        {
            Volatile.Write(ref _heldDialog, dialog);
            Notify(ProgressText());
        }
    }

    /// <summary>
    /// The hold ends: the time held is added to the current phase's deadline and the stage comes back; a job already
    /// past a deadline gets <see cref="HoldGrace"/> from now (SPEC/02 §5.3).
    /// </summary>
    /// <param name="now">The time.</param>
    /// <returns>How long it was held.</returns>
    internal TimeSpan HoldEnd(DateTimeOffset now)
    {
        if (_heldSince is not { } since)
            return TimeSpan.Zero;
        Rebase(now);
        _heldSince = null;
        Volatile.Write(ref _heldDialog, null);
        if (!IsDone)
            SetStage(_stageBeforeHold);
        if (IsPastDeadline(now, out _))
            GraceUntil = now + HoldGrace;
        return now - since;
    }

    /// <summary>Follows the job: each stage it enters (by its wire name) and each worker progress line, until disposed.</summary>
    /// <param name="note">Called with each; must not block (it may run under the scheduler's lock).</param>
    /// <returns>Ends the following.</returns>
    internal IDisposable Observe(Action<string> note)
    {
        ArgumentNullException.ThrowIfNull(note);
        lock (_observersGate)
            _observers = [.. _observers, note];
        return new Unobserve(this, note);
    }

    /// <summary>A worker progress line for the job's caller (SPEC/02 §4.1, §10.6).</summary>
    /// <param name="line">The line.</param>
    internal void AddProgressLine(string line)
    {
        if (Request.Kind == JobKind.Snippet)
            Volatile.Write(ref _recentProgress, [.. _recentProgress.TakeLast(9), line]);
        Notify(line);
    }

    internal IReadOnlyList<string> RecentProgress => Volatile.Read(ref _recentProgress);

    internal void AddFinding(JobFinding finding)
    {
        if (_findings.Contains(finding) || _findings.Count >= SnippetWireLimits.MaxFindings)
            return;
        _findings.Add(finding);
    }

    internal IReadOnlyList<JobFinding> Findings => _findings;

    /// <summary>What the job is doing, as progress says it: its stage, and the dialog's title while one holds its call.</summary>
    /// <returns>The text.</returns>
    internal string ProgressText() => Stage == JobStage.WaitingForDialog && HeldDialog is { } dialog
        ? $"{JobStage.WaitingForDialog.ToWire()}: SolidWorks is showing “{dialog.Title}”{(dialog.Text is { } text ? ": " + text : "")}"
        : Stage.ToWire();

    /// <summary>Projects the dialog-adjusted compute budget and grace for the worker.</summary>
    internal JobClockMessage ClockSnapshot(DateTimeOffset now)
    {
        var countedThrough = _heldSince ?? now;
        var stage = _ownedStage;
        var remaining = TimeSpan.FromMilliseconds((stage?.AllowanceMs ?? Request.Deadlines.ComputeMs) - _computeMs);
        if (_computeSince is { } since)
            remaining -= countedThrough - since;
        if (GraceUntil is { } grace && grace - countedThrough > remaining)
            remaining = grace - countedThrough;
        return new JobClockMessage(Id, ++_clockRevision, now, now + remaining, IsHeld || _computeSince is null)
        {
            StageSeq = stage?.Sequence ?? 0,
            StageAllowanceMs = stage?.AllowanceMs ?? 0,
            StageName = stage?.Name,
        };
    }

    private long _clockRevision;

    /// <summary>Whether a deadline has passed (SPEC/01 §5.3: compute time excluding opens; each open separately).</summary>
    /// <param name="now">The time.</param>
    /// <param name="what">Which deadline, for the agent.</param>
    /// <returns>True when past one.</returns>
    internal bool IsPastDeadline(DateTimeOffset now, out string? what)
    {
        what = null;
        if (DispatchedAt is null || IsDone)
            return false;
        now = _heldSince ?? now; // while held the deadline clock stands still
        if (_ownedStage is { } stage && _computeSince is { } started)
        {
            if (now - started <= TimeSpan.FromMilliseconds(stage.AllowanceMs))
                return false;
            var member = stage.MemberRef is null ? "" : $" for {stage.MemberRef}";
            what = $"{OwnedStageDisplay.Label(stage.Name)}{member} ran past its {Seconds(stage.AllowanceMs)} deadline";
            return true;
        }
        if (HasStagedDeadline)
        {
            what = _expiredSnippetPhase ?? ExpiredSnippetPhase(now);
            return what is not null;
        }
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

    private string? ExpiredSnippetPhase(DateTimeOffset now)
    {
        var limit = _snippetPhase switch
        {
            JobPhase.Acting => Request.Deadlines.ComputeMs,
            JobPhase.OpeningDocument => Request.Deadlines.OpenMs,
            _ => StandardSnippetPhaseMs,
        };
        var label = Request.Tool switch
        {
            VerifiedScriptRequest.PackageTool => "packaged script",
            LivePartWriteScope.Tool or LivePartWriteRequest.Tool => "live part operation",
            CreatedPartWriteScope.Tool or CreatedPartWriteRequest.Tool => "untitled part operation",
            FirstSaveWriteScope.Tool or FirstSaveWriteRequest.Tool => "untitled first save",
            _ => "snippet",
        };
        return _snippetPhaseSince is { } start && now - start > TimeSpan.FromMilliseconds(limit)
            ? $"{label} {StageOf(_snippetPhase).ToWire()} ran past its {Seconds(limit)} deadline"
            : null;
    }

    private static JobStage StageOf(JobPhase phase) => phase switch
    {
        JobPhase.Compiling => JobStage.Compiling,
        JobPhase.Preflighting => JobStage.Preflighting,
        JobPhase.BackingUp => JobStage.BackingUp,
        JobPhase.Acting => JobStage.Acting,
        JobPhase.Verifying => JobStage.Verifying,
        JobPhase.Compensating => JobStage.Compensating,
        JobPhase.OpeningDocument => JobStage.OpeningDocument,
        JobPhase.Serialising => JobStage.Serialising,
        _ => JobStage.Running,
    };

    // Once the bridge has taken a whole result, the job keeps only the result within the cap: what sw_change shows for its id.
    internal void Keep(ToolResult bounded) => Result = bounded;

    // Whether the bridge has taken this job's whole result (JobScheduler.TakeResult): it can be taken once.
    internal bool ResultTaken { get; set; }

    /// <summary>
    /// The file name (without extension) for this job's whole result. A bridge-read job's file holds the worker's own answer, apart
    /// from any change report or service outcome named by the same id: a study variant's act runs under its service job's id.
    /// </summary>
    internal string WholeResultName => Request.ResultReader == JobResultReader.Bridge ? Id.Value + "-worker" : Id.Value;

    internal void Complete(ToolResult result, JobTiming? timing, DateTimeOffset now)
    {
        Result = result;
        Timing = timing;
        FinishedAt = now;
        var receipt = _queueState;
        _queueState = receipt with
        {
            Ended = receipt.Ended ?? now,
            Outcome = result.Error?.ToWire() ?? "succeeded",
            Dispatched = receipt.Dispatched ?? (_sendAttempted ? null : false),
        };
        _onCompleted?.Invoke(_completionReceiptSlot is { } slot
            ? result.WithField(QueueJobReceipt.Field, Receipt(slot, null, now).ToJson())
            : result);
        SetStage(JobStage.Done);
    }

    private void StopCompute(DateTimeOffset now)
    {
        if (_computeSince is { } since)
            _computeMs += (long)(now - since).TotalMilliseconds;
        _computeSince = null;
    }

    // While held: the time held so far is added to the current phase (as if it started that much later), counted from now.
    private void Rebase(DateTimeOffset now)
    {
        if (_heldSince is not { } since)
            return;
        var held = now - since;
        if (_openSince is { } open)
            _openSince = open + held;
        if (_snippetPhaseSince is { } snippetPhase)
            _snippetPhaseSince = snippetPhase + held;
        if (_computeSince is { } compute)
            _computeSince = compute + held;
        _heldSince = now;
    }

    private void SetStage(JobStage stage)
    {
        var changedStage = _stage != stage;
        _stage = stage;
        var previous = Interlocked.Exchange(ref _changed, stage == JobStage.Done ? _changed : new(TaskCreationOptions.RunContinuationsAsynchronously));
        previous.TrySetResult();
        if (changedStage && stage != JobStage.Done)
            Notify(ProgressText());
    }

    private void Notify(string note)
    {
        List<Action<string>> observers;
        lock (_observersGate)
            observers = _observers;
        foreach (var observer in observers)
            observer(note);
    }

    private sealed class Unobserve(Job job, Action<string> note) : IDisposable
    {
        public void Dispose()
        {
            lock (job._observersGate)
                job._observers = [.. job._observers.Where(o => !ReferenceEquals(o, note))];
        }
    }

    private static string Seconds(long ms) => string.Create(CultureInfo.InvariantCulture, $"{ms / 1000.0:0.#} s");
}

/// <summary>Wire names of <see cref="JobStage"/>.</summary>
internal static class JobStages
{
    /// <summary>The stage as a pending answer names it.</summary>
    /// <param name="stage">The stage.</param>
    /// <returns><c>queued</c>, <c>compiling</c>, <c>opening-document</c>, <c>running</c>, <c>serialising</c>, <c>waiting-for-dialog</c> or <c>done</c>.</returns>
    public static string ToWire(this JobStage stage) => stage switch
    {
        JobStage.Queued => "queued",
        JobStage.Compiling => "compiling",
        JobStage.OpeningDocument => "opening-document",
        JobStage.Running => "running",
        JobStage.Preflighting => "preflighting",
        JobStage.BackingUp => "backing-up",
        JobStage.Acting => "acting",
        JobStage.Verifying => "verifying",
        JobStage.Compensating => "compensating",
        JobStage.Serialising => "serialising",
        JobStage.WaitingForDialog => "waiting-for-dialog",
        JobStage.Done => "done",
        _ => throw new ArgumentOutOfRangeException(nameof(stage), stage, null),
    };
}
