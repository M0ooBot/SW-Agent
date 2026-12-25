using System.Text.Json.Serialization;

namespace SwAgent.Core.Ipc;

/// <summary>One JSON line on the read-only monitor connection after the hello reply.</summary>
public sealed record MonitorEnvelope(int Schema, string BridgeId, long Sequence, string Kind,
    string? HistoryBreak = null, MonitorState? State = null, MonitorCall? Call = null, MonitorFlag? Flag = null,
    IReadOnlyList<MonitorCall>? Calls = null, IReadOnlyList<MonitorFlag>? Flags = null);

/// <summary>Current activity, with the user slot first and the study slot second.</summary>
public sealed record MonitorState(IReadOnlyList<MonitorSession> Sessions, IReadOnlyList<MonitorSlot> Slots,
    IReadOnlyList<MonitorWrite> PendingConfirmations, long FlagCount, DateTimeOffset? LastCallAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ExtensionRouteStatus>? ExtensionCalls = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MonitorSafety? Safety = null);

/// <summary>One active front-end call. The session label is a display-only digest.</summary>
public sealed record ExtensionRouteStatus(string Id, string ExtensionId, string Tool, string SessionLabel, string Client,
    string Stage, string? ChangeId);

/// <summary>A shim session, connected or in its reconnect grace.</summary>
public sealed record MonitorSession(string SessionId, string Label, string? ClientName, string? Caller,
    string? Distro, DateTimeOffset ConnectedAt, DateTimeOffset? DisconnectedAt);

/// <summary>The state and activity of one SolidWorks slot.</summary>
public sealed record MonitorSlot(string Slot, string State, MonitorActivity? Running, MonitorWrite? CurrentWrite);

/// <summary>A worker job currently using a slot.</summary>
public sealed record MonitorActivity(string JobId, string Tool, string Stage, DateTimeOffset Since,
    string? SessionId, string? SessionLabel, MonitorService? Service, string? WorkerJobId = null,
    string? ChangeId = null);

/// <summary>Metadata for an admitted write or a pending confirmation.</summary>
public sealed record MonitorWrite(string ChangeId, string? SessionId, string Agent, string Stage, DateTimeOffset Since,
    string Slot, MonitorService? Service);

/// <summary>Attribution for work done on behalf of a registered service.</summary>
public sealed record MonitorService(string Client, string? StudyId, string? InitiatingSessionId, string? JobId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Extension = null);

/// <summary>Metadata and measurements for one completed bridge call. Null timings were unavailable.</summary>
public sealed record MonitorCall(DateTimeOffset StartedAt, DateTimeOffset Time, string? Session, string? SessionLabel,
    string Tool, string Outcome, long TotalMs, int ResultCharacters,
    string? JobId = null, string? JobTool = null, string? Slot = null, long? QueueWaitMs = null,
    long? CompileMs = null, long? SolidWorksMs = null, long? SerialiseMs = null, long? WorkerMs = null,
    int? EstimatedTokens = null, long? Turn = null, long? TurnElapsedMs = null, long? EstimatedIdleMs = null,
    MonitorService? Service = null, string? SlowMember = null, long? SlowMemberMs = null,
    IReadOnlyList<string>? Flags = null, string? CallId = null, int? OriginalResultCharacters = null,
    string? JobSessionId = null, string? WorkerJobId = null, string? WorkerTool = null, bool IsWorkerObservation = false,
    string? ChangeId = null, string? Route = null, IReadOnlyList<PhaseTiming>? Phases = null, IReadOnlyList<CallTiming>? Calls = null,
    int? OpenDocuments = null);

/// <summary>A measured observation surfaced as a flag.</summary>
public sealed record MonitorFlag(string Code, DateTimeOffset Time, string? SessionId = null, string? Tool = null,
    string? JobId = null, string? CallId = null, string? Message = null, string? Slot = null, long? Turn = null,
    string? Client = null, string? SourceId = null);

/// <summary>JSON metadata for the monitor pipe.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(MonitorEnvelope))]
public sealed partial class MonitorJsonContext : JsonSerializerContext;
