using System.Text.Json;
using System.Text.Json.Serialization;
using SwAgent.Core.Errors;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;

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
[JsonDerivedType(typeof(PhaseMessage), "phase")]
[JsonDerivedType(typeof(ResultMessage), "result")]
[JsonDerivedType(typeof(ShutdownMessage), "shutdown")]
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
public sealed record ReadyMessage(string KitVersion, ConnectionState State) : IpcMessage
{
    /// <inheritdoc/>
    public override void Validate()
    {
        Wire.Require(!string.IsNullOrWhiteSpace(KitVersion), "ready: kitVersion is empty.");
        Wire.Defined(State, "ready.state");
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

/// <summary>Worker → bridge: what SolidWorks shows; after every job and at most every 5 s while idle and attached.</summary>
/// <param name="OpenDocuments">How many documents are open.</param>
/// <param name="AsOf">When this was read.</param>
/// <param name="ActiveDocument">The active document, or null when none.</param>
public sealed record StatusMessage(int OpenDocuments, DateTimeOffset AsOf, ActiveDocumentInfo? ActiveDocument = null) : IpcMessage
{
    /// <inheritdoc/>
    public override void Validate()
    {
        Wire.Require(OpenDocuments >= 0, "status: openDocuments is negative.");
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
/// With <see cref="RecoveryStage.Waiting"/> only: the title of the SolidWorks dialog replay is holding
/// for (SPEC/01 §5.4: the bridge then answers "a SolidWorks dialog is waiting: &lt;title&gt;"); null while
/// SolidWorks itself has not answered.
/// </param>
/// <param name="Report">
/// With <see cref="RecoveryStage.Done"/> or <see cref="RecoveryStage.LeftOpen"/> only: what replay found
/// and left alone on purpose, for the user (documents that look stray but are not the replayed opens'
/// own, entries too old to replay); null when there is nothing to tell.
/// </param>
public sealed record RecoveryMessage(RecoveryStage Stage, DateTimeOffset Since, string? Dialog = null, string? Report = null) : IpcMessage
{
    /// <inheritdoc/>
    public override void Validate()
    {
        Wire.Defined(Stage, "recovery.stage");
        Wire.Require(Dialog is null || Stage == RecoveryStage.Waiting, "recovery: only the waiting stage names a dialog.");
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
    /// <inheritdoc/>
    public override void Validate()
    {
        Wire.Assigned(JobId, "run");
        Wire.Defined(Kind, "run.kind");
        Wire.Require(Payload.ValueKind == JsonValueKind.Object, "run: payload must be a JSON object.");
        Wire.Require(Caller is not null, "run: caller is missing.");
        Wire.Caller(Caller!, "run.caller");
        Wire.Require(Deadlines is not null && Deadlines.ComputeMs > 0 && Deadlines.OpenMs > 0, "run: deadlines must be positive.");
        if (Kind == JobKind.Tool)
            Wire.Require(!string.IsNullOrWhiteSpace(Tool), "run: a tool job names its tool.");
        else
            Wire.Require(Tool is null, "run: only a tool job names a tool.");
    }
}

/// <summary>A job's deadlines (SPEC/01 §5.3).</summary>
/// <param name="ComputeMs">Compute time allowed, excluding document opens.</param>
/// <param name="OpenMs">Time allowed per document open.</param>
public sealed record JobDeadlines(int ComputeMs, int OpenMs);

/// <summary>Bridge → worker: set the job's cancellation token.</summary>
/// <param name="JobId">The job.</param>
public sealed record CancelMessage(JobId JobId) : IpcMessage
{
    /// <inheritdoc/>
    public override void Validate() => Wire.Assigned(JobId, "cancel");
}

/// <summary>Worker → bridge: the job entered a phase (deadline accounting).</summary>
/// <param name="JobId">The job.</param>
/// <param name="Phase">The phase.</param>
public sealed record PhaseMessage(JobId JobId, JobPhase Phase) : IpcMessage
{
    /// <inheritdoc/>
    public override void Validate()
    {
        Wire.Assigned(JobId, "phase");
        Wire.Defined(Phase, "phase.phase");
    }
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
        }
        Wire.Require(Truncated == (FullResultPath is not null), "result: truncated and fullResultPath go together.");
    }
}

/// <summary>A job's error: a D§10.5 code and a message for the agent.</summary>
/// <param name="Code">The code.</param>
/// <param name="Message">What happened and what to do.</param>
public sealed record JobError(ErrorCode Code, string Message);

/// <summary>Where a job's time went in the worker, in milliseconds (for the timing log, SPEC/01 §12).</summary>
/// <param name="CompileMs">Compiling the query (0 for tools and cache hits).</param>
/// <param name="RunMs">Running it, SolidWorks calls included.</param>
/// <param name="SerialiseMs">Converting the value to JSON.</param>
/// <param name="TotalMs">The whole job in the worker.</param>
public sealed record JobTiming(long CompileMs, long RunMs, long SerialiseMs, long TotalMs)
{
    /// <summary>No time recorded.</summary>
    public static JobTiming Zero { get; } = new(0, 0, 0, 0);
}

/// <summary>Bridge → worker: close what it opened, restore journaled state, exit.</summary>
public sealed record ShutdownMessage : IpcMessage;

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
