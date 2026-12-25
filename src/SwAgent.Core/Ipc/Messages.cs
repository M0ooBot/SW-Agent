using System.Text.Json;
using System.Text.Json.Serialization;
using SwAgent.Core.Errors;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;

namespace SwAgent.Core.Ipc;

/// <summary>
/// A message on the private bridge ↔ worker pipe (SPEC/01 §5.1, DESIGN.md §4.1). Serialised as a
/// JSON object whose <c>type</c> property names the message; framed by <see cref="FramedChannel"/>.
/// <see cref="IpcSerializer"/> calls <see cref="Validate"/> on every message it writes or reads.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type", UnknownDerivedTypeHandling = JsonUnknownDerivedTypeHandling.FailSerialization)]
[JsonDerivedType(typeof(ReadyMessage), "ready")]
[JsonDerivedType(typeof(StateMessage), "state")]
[JsonDerivedType(typeof(StatusMessage), "status")]
[JsonDerivedType(typeof(RecoveryMessage), "recovery")]
[JsonDerivedType(typeof(RunMessage), "run")]
[JsonDerivedType(typeof(CancelMessage), "cancel")]
[JsonDerivedType(typeof(JobClockMessage), "job.clock")]
[JsonDerivedType(typeof(StageMessage), "job.stage")]
[JsonDerivedType(typeof(HoldOffEndMessage), "holdoff.end")]
[JsonDerivedType(typeof(HoldOffStateMessage), "holdoff.state")]
[JsonDerivedType(typeof(PhaseMessage), "phase")]
[JsonDerivedType(typeof(RunStartedMessage), "run.started")]
[JsonDerivedType(typeof(ResultMessage), "result")]
[JsonDerivedType(typeof(ShutdownMessage), "shutdown")]
[JsonDerivedType(typeof(HeartbeatMessage), "heartbeat")]
[JsonDerivedType(typeof(ProgressMessage), "progress")]
[JsonDerivedType(typeof(FindingMessage), "finding")]
[JsonDerivedType(typeof(InstancesMessage), "instances")]
[JsonDerivedType(typeof(SelectionMessage), "selection")]
[JsonDerivedType(typeof(SelectionResultMessage), "selectionResult")]
[JsonDerivedType(typeof(WriteBoundaryRequest), "writeBoundary")]
[JsonDerivedType(typeof(WriteBoundaryAck), "writeBoundaryAck")]
[JsonDerivedType(typeof(ServiceSubmitMessage), "service.submit")]
[JsonDerivedType(typeof(ServicePollMessage), "service.poll")]
[JsonDerivedType(typeof(ServiceCancelMessage), "service.cancel")]
[JsonDerivedType(typeof(ServiceReplyMessage), "service.reply")]
public abstract record IpcMessage
{
    /// <summary>Checks what JSON cannot: defined enum values, fields that belong together.</summary>
    /// <exception cref="IpcProtocolException">The message is not valid.</exception>
    public virtual void Validate()
    {
    }
}

/// <summary>Worker → bridge: started, Roslyn warm, journal replayed; carries the connection state.</summary>
/// <param name="KitVersion">The <c>SwAgent.Kit</c> version the worker runs.</param>
/// <param name="State">The SolidWorks connection state.</param>
/// <param name="WriteCapabilities">Executable write routes, or null for a read-only worker.</param>
public sealed record ReadyMessage(string KitVersion, ConnectionState State, IReadOnlyList<string>? WriteCapabilities = null) : IpcMessage
{
    // Independent worker routes can be advertised together. Bound this low-volume handshake
    // to 4,096 capability characters before JSON encoding, well below the frame budget.
    private const int MaxWriteCapabilities = 64;

    /// <summary>Whether this worker understands bridge job-clock control frames.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsJobClock { get; init; }

    /// <inheritdoc/>
    public override void Validate()
    {
        Wire.Require(!string.IsNullOrWhiteSpace(KitVersion), "ready: kitVersion is empty.");
        Wire.Defined(State, "ready.state");
        Wire.Require(WriteCapabilities is null || WriteCapabilities.Count <= MaxWriteCapabilities &&
            WriteCapabilities.All(capability => capability is { Length: > 0 and <= 64 }), "ready: invalid write capabilities.");
    }
}

/// <summary>Worker → bridge: the connection state changed (DESIGN.md §7.1).</summary>
/// <param name="State">The new state.</param>
/// <param name="SwPid">The SolidWorks process id: required when attached, the lost process when lost.</param>
/// <param name="SwStart">That process's start time: required when attached.</param>
/// <param name="Revision">SolidWorks <c>RevisionNumber</c>, for example <c>34.0.0</c>, when attached.</param>
public sealed record StateMessage(
    ConnectionState State,
    int? SwPid = null,
    DateTimeOffset? SwStart = null,
    string? Revision = null) : IpcMessage
{
    /// <inheritdoc/>
    public override void Validate()
    {
        Wire.Defined(State, "state.state");
        Wire.Require(SwPid is null or > 0, "state: swPid must be positive.");
        if (State == ConnectionState.Attached)
            Wire.Require(SwPid is not null && SwStart is not null, "state: Attached needs swPid and swStart.");
        if (State == ConnectionState.NoSolidWorks)
            Wire.Require(SwPid is null && SwStart is null && Revision is null, "state: NoSolidWorks names no process.");
    }
}

/// <summary>
/// Worker → bridge: what SolidWorks shows; after every job and at most every 5 s while idle and attached. While not
/// attached, at most every 5 s with no documents: the recycle inputs alone (SPEC/02 §8).
/// </summary>
/// <param name="OpenDocuments">How many documents are open.</param>
/// <param name="AsOf">When this was read.</param>
/// <param name="ActiveDocument">The active document, or null when none.</param>
/// <param name="PrivateBytes">The worker process's private bytes, a recycle input (SPEC/02 §8).</param>
/// <param name="ScriptsLoaded">How many packaged scripts or snippets the worker has loaded since it started, a recycle input (0 until they exist).</param>
public sealed record StatusMessage(int OpenDocuments, DateTimeOffset AsOf, ActiveDocumentInfo? ActiveDocument = null, long PrivateBytes = 0, int ScriptsLoaded = 0) : IpcMessage
{
    /// <inheritdoc/>
    public override void Validate()
    {
        Wire.Require(OpenDocuments >= 0, "status: openDocuments is negative.");
        Wire.Require(PrivateBytes >= 0, "status: privateBytes is negative.");
        Wire.Require(ScriptsLoaded >= 0, "status: scriptsLoaded is negative.");
        if (ActiveDocument is not null)
        {
            Wire.Require(ActiveDocument.Path is not null, "status: activeDocument.path is missing.");
            Wire.Defined(ActiveDocument.Type, "status.activeDocument.type");
            Wire.Require(OpenDocuments >= 1, "status: an active document but no open documents.");
        }
    }
}

/// <summary>The active document in a <see cref="StatusMessage"/>.</summary>
/// <param name="Path">Its Windows path (empty for a document never saved).</param>
/// <param name="Type">Its type.</param>
/// <param name="Configuration">Its active configuration, when it has one.</param>
public sealed record ActiveDocumentInfo(string Path, DocumentKind Type, string? Configuration = null);

/// <summary>Worker → bridge: a starting worker's recovery stage, sent before <see cref="ReadyMessage"/> (SPEC/01 §5.4).</summary>
/// <param name="Stage">The stage.</param>
/// <param name="Since">When the stage began.</param>
/// <param name="Dialog">
/// With <see cref="RecoveryStage.Waiting"/>: the title of the SolidWorks dialog replay is holding
/// for (SPEC/01 §5.4: the bridge then answers "a SolidWorks dialog is waiting: &lt;title&gt;"); null while
/// SolidWorks itself has not answered. With <see cref="RecoveryStage.LeftOpen"/> and
/// <see cref="LeftOpenCause.DialogStayedUp"/>: the dialog that stayed up.
/// </param>
/// <param name="Report">
/// With <see cref="RecoveryStage.Done"/> or <see cref="RecoveryStage.LeftOpen"/> only: what replay found
/// and left alone on purpose, for the user (documents that look stray but are not the replayed opens'
/// own, entries too old to replay); null when there is nothing to tell.
/// </param>
/// <param name="Cause">
/// With <see cref="RecoveryStage.LeftOpen"/> only: why; null is <see cref="LeftOpenCause.Unfinished"/> (as a Phase A
/// worker sends it).
/// </param>
public sealed record RecoveryMessage(RecoveryStage Stage, DateTimeOffset Since, string? Dialog = null, string? Report = null, LeftOpenCause? Cause = null) : IpcMessage
{
    /// <inheritdoc/>
    public override void Validate()
    {
        Wire.Defined(Stage, "recovery.stage");
        if (Cause is { } cause)
            Wire.Defined(cause, "recovery.cause");
        Wire.Require(Cause is null || Stage == RecoveryStage.LeftOpen, "recovery: only the left_open stage carries a cause.");
        Wire.Require(Dialog is null || Stage == RecoveryStage.Waiting || Cause == LeftOpenCause.DialogStayedUp,
            "recovery: only the waiting stage, or left_open because a dialog stayed up, names a dialog.");
        Wire.Require(Report is null || Stage is RecoveryStage.Done or RecoveryStage.LeftOpen, "recovery: only the done and left_open stages carry a report.");
    }
}

/// <summary>Bridge → worker: run one job.</summary>
/// <param name="JobId">The job.</param>
/// <param name="Kind">What kind of job.</param>
/// <param name="Payload">The job's input as a JSON object: tool arguments, or <c>{code, timeoutSeconds}</c> for a query.</param>
/// <param name="Caller">The session's caller, for path translation and rendering.</param>
/// <param name="Deadlines">The job's deadlines (the bridge enforces them; the worker uses them for cooperative checks).</param>
/// <param name="Tool">The tool name, required for a tool job (for example <c>sw_feature_tree</c>); null for a query.</param>
public sealed record RunMessage(
    JobId JobId,
    JobKind Kind,
    JsonElement Payload,
    CallerInfo Caller,
    JobDeadlines Deadlines,
    string? Tool = null) : IpcMessage
{
    /// <summary>Opt in to the worker's execution-start acknowledgment.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReportExecutionStart { get; init; }

    /// <summary>Records the worker's full untitled ownership inventory before this guarded write stage.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CaptureOwnershipInventory { get; init; }

    /// <summary>The finite stage inventory for an owned document operation.</summary>
    public OwnedStagePlan? OwnedStagePlan { get; init; }

    /// <inheritdoc/>
    public override void Validate()
    {
        Wire.Assigned(JobId, "run");
        Wire.Defined(Kind, "run.kind");
        Wire.Require(Payload.ValueKind == JsonValueKind.Object, "run: payload must be a JSON object.");
        Wire.Require(Caller is not null, "run: caller is missing.");
        Wire.Caller(Caller!, "run.caller");
        Wire.Require(Deadlines is not null && Deadlines.ComputeMs > 0 && Deadlines.OpenMs > 0, "run: deadlines must be positive.");
        if (OwnedStagePlan is { } plan)
        {
            plan.Validate();
            Wire.Require(Kind == JobKind.Tool && Deadlines!.FollowBridgeClock && Deadlines.ComputeMs == plan.ComputeMs,
                "run: an owned stage plan requires a tool job following the bridge clock and its exact total allowance.");
        }
        else
            Wire.Require(Deadlines!.ComputeMs <= int.MaxValue, "run: an unstaged compute deadline is out of range.");
        if (Kind == JobKind.Tool)
            Wire.Require(!string.IsNullOrWhiteSpace(Tool), "run: a tool job names its tool.");
        else
            Wire.Require(Tool is null, "run: only a tool job names a tool.");
        if (Kind == JobKind.Test)
            Wire.Require(Payload.TryGetProperty("what", out var what) && what.ValueKind == JsonValueKind.String, "run: a test job's payload names what it runs (what).");
    }
}

/// <summary>A job's deadlines (SPEC/01 §5.3).</summary>
/// <param name="ComputeMs">Compute time allowed, excluding document opens.</param>
/// <param name="OpenMs">Time allowed per document open.</param>
public sealed record JobDeadlines(long ComputeMs, int OpenMs)
{
    /// <summary>Use the bridge clock for cooperative budget checks and the input hold.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FollowBridgeClock { get; init; }
}

/// <summary>Worker → bridge: a planned stage is about to begin.</summary>
public sealed record StageMessage(JobId JobId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? MemberRef, string Stage, long Seq) : IpcMessage
{
    /// <inheritdoc/>
    public override void Validate()
    {
        Wire.Assigned(JobId, "job.stage");
        Wire.Require(OwnedStagePlan.ValidKey(MemberRef, Stage) && Seq > 0, "job.stage: invalid stage, member, or sequence.");
    }
}

/// <summary>Bridge → worker: an authoritative deadline and lease renewal for an opted-in job.</summary>
public sealed record JobClockMessage(JobId JobId, long Revision, DateTimeOffset SampledAt,
    DateTimeOffset EffectiveDeadline, bool Paused) : IpcMessage
{
    /// <summary>How long a worker may hold input without a fresh sample from the bridge.</summary>
    public static readonly TimeSpan Lease = TimeSpan.FromSeconds(10);

    /// <summary>The most recent stage start accepted by the bridge. Zero before the first start.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long StageSeq { get; init; }

    /// <summary>The bridge's allowance for the current stage. Zero for an unstaged job.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int StageAllowanceMs { get; init; }

    /// <summary>The active stage, for the bridge's input-hold countdown.</summary>
    public string? StageName { get; init; }

    /// <inheritdoc/>
    public override void Validate()
    {
        Wire.Assigned(JobId, "job.clock");
        Wire.Require(Revision > 0 && SampledAt != default && EffectiveDeadline != default,
            "job.clock: a positive revision, sample time and deadline are required.");
        Wire.Require(StageSeq >= 0 && StageAllowanceMs is >= 0 and <= OwnedStagePlan.CeilingMs &&
            (StageSeq == 0 || StageAllowanceMs > 0) &&
            (StageName is null || StageAllowanceMs > 0 && OwnedStagePlan.ValidKey(null, StageName)),
            "job.clock: invalid stage allowance or sequence.");
    }
}

/// <summary>Bridge → worker: set the job's cancellation token.</summary>
/// <param name="JobId">The job.</param>
public sealed record CancelMessage(JobId JobId) : IpcMessage
{
    /// <inheritdoc/>
    public override void Validate() => Wire.Assigned(JobId, "cancel");
}

/// <summary>Bridge → worker: release this job's input hold-off without cancelling the job.</summary>
public sealed record HoldOffEndMessage(JobId JobId) : IpcMessage
{
    /// <inheritdoc/>
    public override void Validate() => Wire.Assigned(JobId, "holdoff.end");
}

/// <summary>Worker → bridge: this job put on or removed its input hold-off.</summary>
public sealed record HoldOffStateMessage(JobId JobId, string State, int SecondsLeft, string? Reason = null) : IpcMessage
{
    /// <summary>When the worker's input thread observed the hold, so buffered samples cannot imply fresh input protection.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ObservedAt { get; init; }

    /// <inheritdoc/>
    public override void Validate()
    {
        Wire.Assigned(JobId, "holdoff.state");
        Wire.Require(State is "on" or "off", "holdoff.state: state must be on or off.");
        Wire.Require(State == "on" ? Reason is null && SecondsLeft > 0 :
            !string.IsNullOrWhiteSpace(Reason) && Reason.Length <= 64 && SecondsLeft >= 0,
            "holdoff.state: invalid reason or secondsLeft.");
    }
}

/// <summary>Worker → bridge: the job entered a phase (deadline accounting).</summary>
/// <param name="JobId">The job.</param>
/// <param name="Phase">The phase.</param>
/// <param name="CallbackError">The diagnosis if comparison follows a failed snippet callback.</param>
public sealed record PhaseMessage(JobId JobId, JobPhase Phase, JobError? CallbackError = null) : IpcMessage
{
    /// <summary>
    /// The read-only snippet runs as an observed read (SPEC/11 §6.1): sent with its preflight phase once the worker decided it,
    /// so the bridge lets calls queued behind it wait for it. Optional and additive; a reader without the field skips it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Observed { get; init; }

    /// <inheritdoc/>
    public override void Validate()
    {
        Wire.Assigned(JobId, "phase");
        Wire.Defined(Phase, "phase.phase");
        if (CallbackError is { } error)
        {
            Wire.Require(Phase == JobPhase.Verifying, "phase: a callback error requires verification.");
            Wire.Defined(error.Code, "phase.callbackError.code");
            Wire.Require(!string.IsNullOrWhiteSpace(error.Message) && error.Message.Length <= SnippetWireLimits.DetailLength,
                "phase: callback error text is invalid.");
        }
        Wire.Require(!Observed || Phase == JobPhase.Preflighting, "phase: only the preflight phase says a read runs observed.");
    }
}

/// <summary>Worker → bridge: a job passed worker admission and is entering its runner.</summary>
public sealed record RunStartedMessage(JobId JobId) : IpcMessage
{
    /// <inheritdoc/>
    public override void Validate() => Wire.Assigned(JobId, "run.started");
}

/// <summary>
/// Worker → bridge: a job finished. Use <see cref="Success"/> or <see cref="Failure"/>. A success
/// carries <paramref name="Value"/> (which may be the JSON value <c>null</c>) and no error; a
/// failure carries <paramref name="Error"/> and no value.
/// </summary>
/// <param name="JobId">The job.</param>
/// <param name="Ok">Whether it succeeded.</param>
/// <param name="Timing">Where the time went.</param>
/// <param name="Value">The value, when it succeeded (cut to the cap when <paramref name="Truncated"/>); absent when it failed.</param>
/// <param name="Error">The error, when it failed.</param>
/// <param name="Truncated">Whether rows were cut from <paramref name="Value"/>; then <paramref name="FullResultPath"/> is set.</param>
/// <param name="FullResultPath">The file with the full value, when truncated.</param>
public sealed record ResultMessage(
    JobId JobId,
    bool Ok,
    JobTiming Timing,
    [property: JsonConverter(typeof(PresentJsonElementConverter))] JsonElement? Value = null,
    JobError? Error = null,
    bool Truncated = false,
    string? FullResultPath = null) : IpcMessage
{
    /// <summary>Original JSON value length when the worker cut it before sending it to the bridge.</summary>
    public int? OriginalResultCharacters { get; init; }

    /// <summary>Observed changes or unresolved state from the job's cleanup.</summary>
    public IReadOnlyList<JobFinding>? Findings { get; init; }

    /// <summary>The worker refused or cancelled the job before its STA work started.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ExecutionSkipped { get; init; }

    /// <summary>
    /// Relaxable rules a successful job continued past (SPEC/11 §2.3); null when none. A failure carries its waivers in
    /// <see cref="JobError.Waivers"/>. The rule that refused a failed job is <see cref="JobError.RuleId"/>: a separate result-level
    /// rule could disagree with it, so there is none.
    /// </summary>
    public IReadOnlyList<SafetyWaiver>? Waivers { get; init; }

    /// <summary>A successful result.</summary>
    /// <param name="jobId">The job.</param>
    /// <param name="value">The value (a JSON <c>null</c> is a valid value).</param>
    /// <param name="timing">Where the time went.</param>
    /// <param name="fullResultPath">The file with the full value, when the value was cut; null otherwise.</param>
    /// <returns>The message.</returns>
    public static ResultMessage Success(JobId jobId, JsonElement value, JobTiming timing, string? fullResultPath = null) =>
        new(jobId, true, timing, value, null, fullResultPath is not null, fullResultPath);

    /// <summary>A failed result.</summary>
    /// <param name="jobId">The job.</param>
    /// <param name="error">What went wrong.</param>
    /// <param name="timing">Where the time went.</param>
    /// <returns>The message.</returns>
    public static ResultMessage Failure(JobId jobId, JobError error, JobTiming timing) =>
        new(jobId, false, timing, null, error);

    /// <inheritdoc/>
    public override void Validate()
    {
        Wire.Assigned(JobId, "result");
        Wire.Require(Timing is not null && Timing.CompileMs >= 0 && Timing.RunMs >= 0 && Timing.SerialiseMs >= 0 && Timing.TotalMs >= 0,
            "result: timing must be present and not negative.");
        if (Ok)
        {
            Wire.Require(Value is { ValueKind: not JsonValueKind.Undefined }, "result: ok without a value.");
            Wire.Require(Error is null, "result: ok with an error.");
        }
        else
        {
            Wire.Require(Error is not null, "result: a failure without an error.");
            Wire.Defined(Error!.Code, "result.error.code");
            Wire.Require(!string.IsNullOrWhiteSpace(Error.Message), "result: error.message is empty.");
            Wire.Require(Value is null, "result: a failure with a value.");
            Wire.Require(!Truncated && FullResultPath is null, "result: a failure is never truncated.");
            Error.ValidateSafety("result.error");
            Wire.Require(Waivers is null, "result: a failure carries its waivers in its error.");
        }
        Wire.Require(Waivers is null || Waivers.Count is > 0 and <= SafetyWaiver.MaxCount && Waivers.All(waiver => waiver?.IsValid() == true),
            "result: waivers are invalid.");
        Wire.Require(Truncated == (FullResultPath is not null), "result: truncated and fullResultPath go together.");
        Wire.Require(OriginalResultCharacters is null or >= 0, "result: original result length must not be negative.");
        Wire.Require(Timing?.SlowMemberMs is null or >= 0 && (Timing?.SlowMember is null) == (Timing?.SlowMemberMs is null),
            "result: a named slow member must have a nonnegative duration.");
        Wire.Require(!ExecutionSkipped || !Ok && Timing == JobTiming.Zero, "result: a skipped execution must be a failure with zero timings.");
    }
}

/// <summary>One observed cleanup outcome from SolidWorks.</summary>
/// <param name="Kind">The stable outcome name.</param>
/// <param name="Path">The affected Windows document path, if saved.</param>
/// <param name="Detail">What the worker observed.</param>
public sealed record JobFinding(string Kind, string Path, string Detail)
{
    /// <summary>
    /// The kind of the finding a job carries when SolidWorks failed inside one of its calls (RPC_E_SERVERFAULT) and the
    /// job reported another code: the bridge marks that SolidWorks as needing a restart (issue #12).
    /// </summary>
    public const string ServerFault = "solidWorksFaulted";

    /// <summary>
    /// The kind of the finding a job carries when SolidWorks failed inside one of its calls (RPC_E_SERVERFAULT) and the job
    /// caught it and carried on: the bridge keeps a warning, not a restart (issue #12).
    /// </summary>
    public const string ServerFaultCaught = "solidWorksFaultCaught";

    /// <summary>
    /// The kind of the finding an act carries when SolidWorks' <c>CommandInProgress</c> flag is left on (SPEC/12). Every such
    /// result carries it; the tray says it once for each SolidWorks session.
    /// </summary>
    public const string CommandInProgressOn = "commandInProgressOn";

    /// <summary>The kind of the finding that says a snippet changed a per-user SolidWorks option.</summary>
    public const string UserOptionChanged = "userOptionChanged";
}

/// <summary>A job's error: a D§10.5 code and a message for the agent.</summary>
/// <param name="Code">The code.</param>
/// <param name="Message">What happened and what to do.</param>
/// <param name="ExtensionResult">Optional JSON accompanying an extension entry's reported failure.</param>
public sealed record JobError(ErrorCode Code, string Message,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? ExtensionResult = null)
{
    /// <summary>
    /// The classified safety rule that refused the job (SPEC/11 §2.2), or null when it is unclassified. Optional and additive: a
    /// reader without the field skips it, because the pipe's JSON ignores unknown members.
    /// </summary>
    public string? RuleId { get; init; }

    /// <summary>
    /// Relaxable rules the job continued past before it failed, or the act-time waiver that stopped it before its first write
    /// (SPEC/11 §2.3); null when none.
    /// </summary>
    public IReadOnlyList<SafetyWaiver>? Waivers { get; init; }

    /// <summary>
    /// True when the refusing rule has a relaxed path on other routes but none at the site that refused (SPEC/11 §2.2 item 4):
    /// the bridge then reports the refusal as not overridable. Null otherwise.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? NoRelaxedPath { get; init; }

    /// <summary>A failure of <paramref name="code"/> with the refusal's message and the rule it carries.</summary>
    /// <param name="code">The code.</param>
    /// <param name="refusal">What refused the job.</param>
    /// <returns>The error.</returns>
    public static JobError From(ErrorCode code, Exception refusal)
    {
        ArgumentNullException.ThrowIfNull(refusal);
        return new(code, refusal.Message)
        {
            RuleId = SafetyRules.RuleOf(refusal),
            Waivers = refusal.Data[SafetyRules.WaiversKey] is SafetyWaiver[] { Length: > 0 } waivers ? waivers : null,
            NoRelaxedPath = SafetyRules.HasNoRelaxedPath(refusal) ? true : null,
        };
    }

    /// <summary>Checks the optional safety fields against the wire bounds.</summary>
    /// <param name="what">The message field, for the error text.</param>
    /// <exception cref="IpcProtocolException">A field is out of bounds.</exception>
    internal void ValidateSafety(string what)
    {
        Wire.Require(RuleId is null || SafetyRules.IsWellFormedId(RuleId), $"{what}: ruleId is not a rule id.");
        Wire.Require(NoRelaxedPath != false && (NoRelaxedPath is null || RuleId is not null),
            $"{what}: noRelaxedPath needs a rule.");
        Wire.Require(Waivers is null || Waivers.Count is > 0 and <= SafetyWaiver.MaxCount && Waivers.All(waiver => waiver?.IsValid() == true),
            $"{what}: waivers are invalid.");
    }
}

/// <summary>Where a job's time went in the worker, in milliseconds (for the timing log, SPEC/01 §12).</summary>
/// <param name="CompileMs">Elapsed compile or cache lookup time in whole milliseconds, or 0 when there was no compile stage.</param>
/// <param name="RunMs">Running it, SolidWorks calls included.</param>
/// <param name="SerialiseMs">Converting the value to JSON.</param>
/// <param name="TotalMs">The whole job in the worker.</param>
public sealed record JobTiming(long CompileMs, long RunMs, long SerialiseMs, long TotalMs)
{
    /// <summary>The name of the longest measured Kit operation when it exceeded two seconds.</summary>
    public string? SlowMember { get; init; }

    /// <summary>The duration of the named Kit operation, when available.</summary>
    public long? SlowMemberMs { get; init; }

    /// <summary>The write route, such as <c>agent-v1/LiveEdit</c>; null for a job that is not a write.</summary>
    public string? Route { get; init; }

    /// <summary>How many documents were open when a write first listed them; null when unknown.</summary>
    public int? OpenDocuments { get; init; }

    /// <summary>
    /// A write's exclusive phase times, which add up to <see cref="TotalMs"/>: what no phase covers is <c>unattributed</c>.
    /// </summary>
    public IReadOnlyList<PhaseTiming>? Phases { get; init; }

    /// <summary>The members a write's script spent the most time in, by self time.</summary>
    public IReadOnlyList<CallTiming>? Calls { get; init; }

    /// <summary>No time recorded.</summary>
    public static JobTiming Zero { get; } = new(0, 0, 0, 0);
}

/// <summary>One phase of a write.</summary>
/// <param name="Name">The phase.</param>
/// <param name="Ms">Its time, excluding the phases nested in it.</param>
public sealed record PhaseTiming(string Name, long Ms);

/// <summary>One SolidWorks or Kit member a write's script called.</summary>
/// <param name="Member">The type and member name, or <c>(other)</c>.</param>
/// <param name="Count">How often it was called.</param>
/// <param name="Ms">Its total self time.</param>
public sealed record CallTiming(string Member, long Count, long Ms);

/// <summary>Bridge → worker: close what it opened, restore journaled state, exit.</summary>
public sealed record ShutdownMessage : IpcMessage;

/// <summary>
/// Worker → bridge: every second while a job runs, from the worker's heartbeat thread (SPEC/02 §4.2,
/// DESIGN.md §4.1). The bridge holds a job's deadline while its call waits behind a SolidWorks dialog.
/// </summary>
/// <param name="JobId">The running job.</param>
/// <param name="InComCallSince">
/// When the STA thread's outgoing COM call began, while COM's message filter saw that call wait within
/// the last 2 s (<c>MessagePending</c> or <c>RetryRejectedCall</c>); null when no call is waiting.
/// </param>
public sealed record HeartbeatMessage(JobId JobId, DateTimeOffset? InComCallSince = null) : IpcMessage
{
    /// <inheritdoc/>
    public override void Validate() => Wire.Assigned(JobId, "heartbeat");
}

/// <summary>
/// Worker → bridge: a line for the running job's caller (SPEC/02 §4.1). In Phase B only the worker's own
/// stage notes (a long document open); <c>ctx.Log</c> lines arrive with scripts.
/// </summary>
/// <param name="JobId">The running job.</param>
/// <param name="Line">The line, one line of text.</param>
public sealed record ProgressMessage(JobId JobId, string Line) : IpcMessage
{
    /// <summary>The longest line sent, in characters.</summary>
    public const int MaxLine = 500;

    /// <inheritdoc/>
    public override void Validate()
    {
        Wire.Assigned(JobId, "progress");
        Wire.Require(!string.IsNullOrWhiteSpace(Line), "progress: line is empty.");
        Wire.Require(Line.Length <= MaxLine, $"progress: line is longer than {MaxLine} characters.");
        Wire.Require(Line.AsSpan().IndexOfAny('\r', '\n') < 0, "progress: line holds a line break.");
    }
}

/// <summary>Worker → bridge: evidence available even if verification is interrupted.</summary>
/// <param name="JobId">The running job.</param>
/// <param name="Finding">One observed finding.</param>
public sealed record FindingMessage(JobId JobId, JobFinding Finding) : IpcMessage
{
    /// <inheritdoc/>
    public override void Validate()
    {
        Wire.Assigned(JobId, "finding");
        Wire.Require(Finding is { Path.Length: <= SnippetWireLimits.PathLength, Kind.Length: > 0 and <= 40,
                Detail.Length: <= SnippetWireLimits.DetailLength },
            "finding: evidence is missing or malformed.");
    }
}

/// <summary>
/// Worker → bridge: the SolidWorks processes the worker can see (SPEC/02 §9.1), read without any COM
/// call to SolidWorks; sent when the list changes, at most every 2 s. With a Debug allow list, only the
/// listed instances.
/// </summary>
/// <param name="List">The processes, by process id.</param>
/// <param name="AsOf">When the scan ran.</param>
public sealed record InstancesMessage(IReadOnlyList<InstanceInfo> List, DateTimeOffset AsOf) : IpcMessage
{
    /// <inheritdoc/>
    public override void Validate()
    {
        Wire.Require(List is not null, "instances: list is missing.");
        foreach (var item in List!)
        {
            Wire.Require(item is not null, "instances: an item is null.");
            Wire.Require(item!.Pid > 0, "instances: pid must be positive.");
            Wire.Require(item.Usable == (item.Reason is null), "instances: an unusable instance says why, a usable one does not.");
            Wire.Require(item.Certain is null || item.Reason is not null, "instances: certain goes with a reason.");
            Wire.Require(item.WasRegistered is null || (!item.InRot && item.Reason is not null), "instances: wasRegistered goes with an unusable instance without a moniker.");
        }
        Wire.Require(List.Select(i => i.Pid).Distinct().Count() == List.Count, "instances: a pid is listed twice.");
    }
}

/// <summary>One SolidWorks process in an <see cref="InstancesMessage"/>; a fact the worker could not read is absent.</summary>
/// <param name="Pid">The process id.</param>
/// <param name="InRot">Whether its <c>SolidWorks_PID_&lt;pid&gt;</c> moniker is in the Running Object Table the worker sees (read by name, never bound).</param>
/// <param name="Usable">Whether the worker could attach to it now.</param>
/// <param name="Start">Its start time.</param>
/// <param name="ExeVersion">Its executable's file version; the major is the revision major (34 for SolidWorks 2026).</param>
/// <param name="Revision">Its <c>RevisionNumber</c>, as the worker's attach last read it (only for an instance it has bound).</param>
/// <param name="StartupDone">Its <c>StartupProcessCompleted</c>, as the worker's attach last read it.</param>
/// <param name="Reason">
/// Why it is not usable: <c>elevation-mismatch</c> or <c>not-registered</c> (SPEC/02 §9.3), <c>still starting</c>,
/// <c>closing</c> (its moniker left the Running Object Table moments ago, as an exiting SolidWorks's does),
/// <c>older than 2024</c>, <c>used by another slot</c>, or what the attach found.
/// </param>
/// <param name="Certain">With <c>elevation-mismatch</c> or <c>not-registered</c>: whether its elevation was read (false: inferred from a refused token).</param>
/// <param name="Title">Its main window's caption.</param>
/// <param name="WasRegistered">
/// True for one without a moniker that had one while this worker's scan watched (it revoked it, as an exiting SolidWorks
/// does): <c>closing</c>, then <c>not-registered</c> if it still runs, which is then "no longer", not "never", registered.
/// Absent otherwise, which includes one that was registered before the scan started (SPEC/02 §9.3).
/// </param>
public sealed record InstanceInfo(
    int Pid,
    bool InRot,
    bool Usable,
    DateTimeOffset? Start = null,
    string? ExeVersion = null,
    string? Revision = null,
    bool? StartupDone = null,
    string? Reason = null,
    bool? Certain = null,
    string? Title = null,
    bool? WasRegistered = null);

/// <summary>A SolidWorks process named by its id and start time (a reused id is not it).</summary>
/// <param name="Pid">The process id.</param>
/// <param name="Start">The process start time.</param>
public sealed record InstanceRef(int Pid, DateTimeOffset Start);

/// <summary>
/// Bridge → worker: a change of the slot's instance choice (SPEC/02 §3.3, §9.2), applied between jobs.
/// The choice at start is the same object on the worker's command line (<c>--selection</c>, see
/// <see cref="ToCommandLine"/>), applied before its first ranking, bind or replay.
/// </summary>
/// <param name="Excluded">Instances other slots own: never ranked, never bound.</param>
/// <param name="Pinned">The instance the user pinned from the tray, or null for automatic ranking.</param>
/// <param name="AllowedOnly">
/// Debug builds only (SPEC/02 §2): the only instances the worker may see, rank or bind; null for no
/// limit, empty for nothing at all. A Release worker refuses a selection that has one.
/// </param>
public sealed record SelectionMessage(IReadOnlyList<InstanceRef> Excluded, InstanceRef? Pinned = null, IReadOnlyList<InstanceRef>? AllowedOnly = null) : IpcMessage
{
    /// <summary>No pin, no exclusions, no limit: the worker ranks every SolidWorks it sees.</summary>
    public static SelectionMessage None { get; } = new([]);

    /// <summary>
    /// The bridge's number for this choice, echoed by its <see cref="SelectionResultMessage"/> so an answer is
    /// paired by number, never by order (SPEC/02 §4.1). Each change sent to a worker has a higher one than the
    /// last; on the command line it is the number of the choice the worker starts with (no answer is due for it).
    /// </summary>
    [JsonRequired]
    [JsonPropertyOrder(-1)]
    public long Seq { get; init; }

    /// <inheritdoc/>
    public override void Validate()
    {
        Wire.Require(Seq >= 0, "selection: seq is negative.");
        Wire.Require(Excluded is not null, "selection: excluded is missing (an empty list when there are none).");
        foreach (var instance in (Pinned is null ? [] : new[] { Pinned }).Concat(Excluded!).Concat(AllowedOnly ?? []))
            Wire.Require(instance is not null && instance.Pid > 0, "selection: an instance needs a positive pid.");
        Wire.Require(Pinned is null || !Excluded!.Contains(Pinned), "selection: the pinned instance is excluded.");
    }

    /// <summary>The value of the worker's <c>--selection</c> argument: this object as JSON, without the message type.</summary>
    /// <returns>The JSON text.</returns>
    /// <exception cref="IpcProtocolException">The selection is not valid.</exception>
    public string ToCommandLine()
    {
        Validate();
        return JsonSerializer.Serialize(this, IpcJsonContext.Default.SelectionMessage);
    }

    /// <summary>Reads the worker's <c>--selection</c> argument.</summary>
    /// <param name="json">The JSON text.</param>
    /// <returns>The selection.</returns>
    /// <exception cref="IpcProtocolException">The text is not a valid selection.</exception>
    public static SelectionMessage FromCommandLine(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        SelectionMessage? selection;
        try
        {
            selection = JsonSerializer.Deserialize(json, IpcJsonContext.Default.SelectionMessage);
        }
        catch (JsonException ex)
        {
            throw new IpcProtocolException($"Invalid selection: {ex.Message}", ex);
        }
        if (selection is null)
            throw new IpcProtocolException("The selection was JSON null.");
        selection.Validate();
        return selection;
    }
}

/// <summary>
/// Worker → bridge: the outcome of a `selection` change (SPEC/02 §4.1, §9.2), sent once for each
/// `selection` message, once it has been applied or refused, carrying that message's `seq`. Refused while the attached instance still
/// has journal entries after its replay (left open, or a dialog held the replay past its wait): the
/// worker then keeps the choice it had. A selection a newer one replaced before it was applied is
/// answered as not applied, the newer one with the outcome.
/// </summary>
/// <param name="Applied">Whether the worker now works by the new choice.</param>
/// <param name="Reason">Why it was not applied; absent when it was.</param>
/// <param name="Attached">The SolidWorks the worker is attached to afterwards, or absent when none.</param>
public sealed record SelectionResultMessage(bool Applied, string? Reason = null, InstanceRef? Attached = null) : IpcMessage
{
    /// <summary>The <see cref="SelectionMessage.Seq"/> of the selection this answers.</summary>
    [JsonRequired]
    [JsonPropertyOrder(-1)]
    public long Seq { get; init; }

    /// <inheritdoc/>
    public override void Validate()
    {
        Wire.Require(Seq >= 0, "selectionResult: seq is negative.");
        Wire.Require(Applied == (Reason is null), "selectionResult: a refused selection says why, an applied one does not.");
        Wire.Require(Reason is null || !string.IsNullOrWhiteSpace(Reason), "selectionResult: reason is empty.");
        Wire.Require(Attached is null || Attached.Pid > 0, "selectionResult: attached needs a positive pid.");
    }
}

/// <summary>The worker's SolidWorks connection state (DESIGN.md §7.1; Phase A subset).</summary>
[JsonConverter(typeof(StrictStringEnumConverter<ConnectionState>))]
public enum ConnectionState
{
    /// <summary>No usable SolidWorks is running.</summary>
    NoSolidWorks,

    /// <summary>Attached to a SolidWorks instance.</summary>
    Attached,

    /// <summary>The attached SolidWorks went away.</summary>
    Lost,
}

/// <summary>A starting worker's recovery stage (SPEC/01 §5.4).</summary>
[JsonConverter(typeof(StrictStringEnumConverter<RecoveryStage>))]
public enum RecoveryStage
{
    /// <summary>Waiting for SolidWorks to answer.</summary>
    [JsonStringEnumMemberName("waiting")]
    Waiting,

    /// <summary>Replaying the journal.</summary>
    [JsonStringEnumMemberName("replaying")]
    Replaying,

    /// <summary>Replay failed or SolidWorks never answered; documents or settings were left changed.</summary>
    [JsonStringEnumMemberName("left_open")]
    LeftOpen,

    /// <summary>Recovery finished.</summary>
    [JsonStringEnumMemberName("done")]
    Done,
}

/// <summary>Why recovery ended <see cref="RecoveryStage.LeftOpen"/>; what the bridge tells the user follows from it.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<LeftOpenCause>))]
public enum LeftOpenCause
{
    /// <summary>
    /// SolidWorks never answered the attach, or replay did not finish (a dialog that stayed up included): documents may
    /// be left open or settings changed.
    /// </summary>
    [JsonStringEnumMemberName("unfinished")]
    Unfinished,

    /// <summary>
    /// A recovering start with nothing to replay held for a SolidWorks dialog past the 30 minutes (SPEC/02 §6): nothing
    /// was left changed; the dialog is still up.
    /// </summary>
    [JsonStringEnumMemberName("dialog_stayed_up")]
    DialogStayedUp,
}

/// <summary>What a <see cref="RunMessage"/> runs (Phase A: tools and queries; DESIGN.md §4.1 adds more).</summary>
[JsonConverter(typeof(StrictStringEnumConverter<JobKind>))]
public enum JobKind
{
    /// <summary>A built-in read tool.</summary>
    [JsonStringEnumMemberName("tool")]
    Tool,

    /// <summary>An <c>sw_query</c>.</summary>
    [JsonStringEnumMemberName("query")]
    Query,

    /// <summary>A trusted verified read from a snippet or an installed script.</summary>
    [JsonStringEnumMemberName("snippet")]
    Snippet,

    /// <summary>
    /// A Debug-only test job (SPEC/02 §7.3): the payload is <c>{what, args}</c>; a Release worker answers
    /// <c>invalid_argument</c>.
    /// </summary>
    [JsonStringEnumMemberName("test")]
    Test,
}

/// <summary>A job's phase, for deadline accounting.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<JobPhase>))]
public enum JobPhase
{
    /// <summary>Compiling a query.</summary>
    [JsonStringEnumMemberName("compiling")]
    Compiling,

    /// <summary>Opening a document (counted against the open deadline).</summary>
    [JsonStringEnumMemberName("opening-document")]
    OpeningDocument,

    /// <summary>Running.</summary>
    [JsonStringEnumMemberName("running")]
    Running,

    /// <summary>Converting the value to JSON.</summary>
    [JsonStringEnumMemberName("serialising")]
    Serialising,

    /// <summary>Capturing the verified read baseline.</summary>
    [JsonStringEnumMemberName("preflighting")]
    Preflighting,

    /// <summary>Capturing the durable backups before an approved mutation.</summary>
    [JsonStringEnumMemberName("backing-up")]
    BackingUp,

    /// <summary>Executing a verified script callback.</summary>
    [JsonStringEnumMemberName("acting")]
    Acting,

    /// <summary>The script returned and verification is in progress.</summary>
    [JsonStringEnumMemberName("verifying")]
    Verifying,

    /// <summary>Recovering the prior state after an interrupted restore.</summary>
    [JsonStringEnumMemberName("compensating")]
    Compensating,
}

/// <summary>A SolidWorks document type, as the bridge sees it.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<DocumentKind>))]
public enum DocumentKind
{
    /// <summary>A part.</summary>
    [JsonStringEnumMemberName("part")]
    Part,

    /// <summary>An assembly.</summary>
    [JsonStringEnumMemberName("assembly")]
    Assembly,

    /// <summary>A drawing.</summary>
    [JsonStringEnumMemberName("drawing")]
    Drawing,

    /// <summary>Anything else.</summary>
    [JsonStringEnumMemberName("other")]
    Other,
}
