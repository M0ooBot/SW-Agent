using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace SwAgent.Core.Ipc;

/// <summary>The declared scope and accepted recovery policy of a negotiated snippet.</summary>
public sealed record AgentWriteRequest(InstanceRef Instance, string Code, string Effect, string[] Targets,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? OutputFolder, JsonObject Params,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? NewDocument,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ActiveConfiguration, string RecoveryPolicy,
    string Purpose, string WorkerGeneration,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExpectedState = null)
{
    /// <summary>Worker handshake capability.</summary>
    public const string Capability = "agent-directed-writes-v1";
    /// <summary>Worker support for attaching a live document observation to queries and writes.</summary>
    public const string StatePreconditionCapability = "document-state-preconditions-v1";
    /// <summary>Worker support for a journaled batch on the isolated created part.</summary>
    public const string CreatedPartBatchCapability = "created-part-batch-v1";
    /// <summary>Worker support for journaled application toggles during isolated part creation.</summary>
    public const string CreatedPartPreferencesCapability = "created-part-preferences-v1";
    /// <summary>Application toggle allowed during isolated part creation.</summary>
    public const string InputDimensionPreference = "swInputDimValOnCreate";

    /// <summary>Validate the reserved preference declaration before it is bound to a write.</summary>
    public static void ValidatePreferences(JsonObject parameters, string? newDocument, string effect)
    {
        if (!parameters.TryGetPropertyValue("preferences", out var declared))
            return;
        if (newDocument != "part" || effect != "edits-open-document")
            throw new ArgumentException("params.preferences is scoped to agent-v1 isolated part creation.");
        if (declared is not JsonArray names || names.Count > 1 ||
            names.Count == 1 && (names[0] is not JsonValue item || !item.TryGetValue<string>(out var name) ||
                name != InputDimensionPreference))
            throw new ArgumentException($"params.preferences must be a string array of distinct allowed names ({InputDimensionPreference}).");
    }

    /// <summary>Whether the validated request needs the isolated part preference capability.</summary>
    [JsonIgnore]
    public bool UsesCreatedPartPreferences => Params["preferences"] is JsonArray { Count: > 0 };

    /// <summary>Maximum length of an opaque state token.</summary>
    public const int MaxStateTokenLength = 256;
    /// <summary>Private preflight worker tool.</summary>
    public const string Tool = "agent_write_preflight";

    /// <summary>Serialize the request for the worker.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.AgentWriteRequest);

    /// <summary>Parse the private preflight payload.</summary>
    public static AgentWriteRequest Parse(JsonElement payload)
    {
        var request = payload.Deserialize(IpcJsonContext.Default.AgentWriteRequest)
            ?? throw new ArgumentException("An agent write request is required.", nameof(payload));
        request.Validate();
        return request;
    }

    internal void Validate()
    {
        if (Instance is not { Pid: > 0, Start: var start } || start == default ||
            string.IsNullOrWhiteSpace(Code) || Code.Length > VerifiedScriptRequest.MaxCodeLength ||
            Effect is not ("modifies-models" or "edits-open-document" or "writes-new-files") ||
            RecoveryPolicy is not ("agent-managed" or "verified-only") || Params is null ||
            string.IsNullOrWhiteSpace(Purpose) || string.IsNullOrWhiteSpace(WorkerGeneration) ||
            Targets is null || Targets.Any(string.IsNullOrWhiteSpace) ||
            ExpectedState is { } token && (token.Length > MaxStateTokenLength || string.IsNullOrWhiteSpace(token) ||
                token.Any(char.IsControl)) ||
            ActiveConfiguration is { } configuration && (NewDocument is not null || configuration.Length > 512 ||
                string.IsNullOrWhiteSpace(configuration) || configuration.Any(char.IsControl)))
            throw new ArgumentException("Invalid negotiated write scope, code, or recovery policy.");
        ValidatePreferences(Params, NewDocument, Effect);
    }
}

/// <summary>Worker-observed scope bound to dispatch and approval.</summary>
public sealed record AgentWritePlan(AgentWriteRequest Request, string Route, string Revision, bool RequiresApproval,
    string RecoveryGuarantee,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Source,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Destination,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] JsonObject? Document, JsonObject Evidence)
{
    /// <summary>Closed native file edit.</summary>
    public const string ClosedEdit = "closed-native-edit";
    /// <summary>Live in-memory part edit.</summary>
    public const string LiveEdit = "live-edit";
    /// <summary>Isolated untitled native part creation.</summary>
    public const string CreatePart = "isolated-part-creation";
    /// <summary>First save of a named untitled part.</summary>
    public const string FirstSave = "first-native-save";
    /// <summary>Guarded STEP publication.</summary>
    public const string Export = "export";
    /// <summary>Save to the current native path of a live part.</summary>
    public const string LiveSave = "live-native-save";

    /// <summary>Serialize the plan for approval.</summary>
    public JsonNode ToJson() => JsonSerializer.SerializeToNode(this, IpcJsonContext.Default.AgentWritePlan)!;

    /// <summary>Parse the approved plan.</summary>
    public static AgentWritePlan Parse(JsonNode node) =>
        node.Deserialize(IpcJsonContext.Default.AgentWritePlan) ?? throw new ArgumentException("An agent write plan is required.", nameof(node));

    /// <summary>Hash the exact plan bound to approval and dispatch.</summary>
    public string ComputeHash() => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(this, IpcJsonContext.Default.AgentWritePlan)));

    /// <summary>Recovery locator for the standard guarded closed file publication.</summary>
    public WriteRecoveryRequest? Recovery(string changeId) =>
        Route is ClosedEdit or Export && Evidence["files"] is { } node && ClosedStepInputs.Read(node) is { } inputs
            ? new(changeId, Request.Instance, inputs.OutputFolder, inputs.OutputIdentity, inputs.FileName,
                NativePart: Route == ClosedEdit)
            : null;
}

/// <summary>Dispatch for an exact approved agent write plan.</summary>
public sealed record AgentWriteActRequest(string ChangeId, string OwnerSessionId, string Nonce,
    string PlanHash, AgentWritePlan Plan)
{
    /// <summary>Private worker dispatch tool.</summary>
    public const string Tool = "agent_write_act";
    /// <summary>Field containing the inspected plan.</summary>
    public const string ApprovalField = "agentWritePlan";

    /// <summary>Serialize the approved dispatch payload.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.AgentWriteActRequest);

    /// <summary>Parse the payload and validate its approval binding.</summary>
    public static AgentWriteActRequest Parse(JsonElement payload)
    {
        var request = payload.Deserialize(IpcJsonContext.Default.AgentWriteActRequest)
            ?? throw new ArgumentException("An agent write dispatch is required.", nameof(payload));
        request.Plan.Request.Validate();
        if (!WriteActRequest.IsChangeId(request.ChangeId) || string.IsNullOrWhiteSpace(request.OwnerSessionId) ||
            !Guid.TryParseExact(request.Nonce, "N", out var nonce) || nonce == Guid.Empty ||
            !string.Equals(request.PlanHash, request.Plan.ComputeHash(), StringComparison.Ordinal))
            throw new ArgumentException("The agent write dispatch has an invalid approval binding.", nameof(payload));
        return request;
    }
}
