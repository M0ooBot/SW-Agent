using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace SwAgent.Core.Ipc;

/// <summary>The live target and optionally the previous change whose backed up state should be restored.</summary>
public sealed record LivePartWriteScope(InstanceRef Instance, LivePartDimensionEdit Edit, string? PriorChangeId = null,
    string? PriorPlanHash = null, string? PriorManifestHash = null)
{
    /// <summary>The internal STA preflight job.</summary>
    public const string Tool = "live_part_write_preflight";

    /// <summary>The capability shared by preflight, act and restore.</summary>
    public const string Capability = "live-part-dimension-write-v1";

    /// <summary>The experimental worker can save one approved open part in place.</summary>
    public const string SaveCapability = "live-part-save-current-path-v1";

    /// <summary>Serializes the scope for preflight.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.LivePartWriteScope);

    /// <summary>Checks the scope received by the worker.</summary>
    public static LivePartWriteScope Parse(JsonElement payload)
    {
        var scope = payload.Deserialize(IpcJsonContext.Default.LivePartWriteScope);
        if (scope is null)
            throw new ArgumentException("The live part scope is missing.");
        scope.Validate();
        return scope;
    }

    internal void Validate()
    {
        if (Instance is not { Pid: > 0, Start: var started } || started == default || Edit is null ||
            (PriorChangeId is null) != (PriorPlanHash is null) || (PriorChangeId is null) != (PriorManifestHash is null) ||
            PriorChangeId is not null && (!WriteActRequest.IsChangeId(PriorChangeId) || !IsHash(PriorPlanHash) || !IsHash(PriorManifestHash)))
            throw new ArgumentException("The live part scope is invalid.");
        Edit.Validate();
    }

    internal static bool IsHash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
}

/// <summary>Evidence presented and bound before the worker starts its durable backups.</summary>
public sealed record LivePartWritePlan(LivePartWriteScope Scope, string Token, WriteFileState Disk, double LiveMetres, bool Dirty,
    WriteFileState? RestoreDisk = null, WriteFileState? RestoreLive = null, double? RestoreMetres = null, bool RestoreDirty = false)
{
    /// <summary>Hashes the exact approved evidence for the durable boundary.</summary>
    public string ComputeHash() => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(this, IpcJsonContext.Default.LivePartWritePlan)));

    /// <summary>Reports the observed evidence to the bridge.</summary>
    public JsonNode ToJson() => JsonSerializer.SerializeToNode(this, IpcJsonContext.Default.LivePartWritePlan)!;

    /// <summary>Validates the evidence returned by the worker.</summary>
    public static LivePartWritePlan Read(JsonNode node)
    {
        var plan = node.Deserialize(IpcJsonContext.Default.LivePartWritePlan) ??
            throw new ArgumentException("The observed live part plan is missing.");
        plan.Validate();
        return plan;
    }

    internal void Validate()
    {
        if (Scope is null || !LivePartWriteScope.IsHash(Token) || !ClosedStepPlan.IsFingerprint(Disk) ||
            !double.IsFinite(LiveMetres) ||
            (Scope.PriorChangeId is null
                ? RestoreDisk is not null || RestoreLive is not null || RestoreMetres is not null || RestoreDirty
                : !ClosedStepPlan.IsFingerprint(RestoreDisk) || !ClosedStepPlan.IsFingerprint(RestoreLive) ||
                  RestoreMetres is not { } value || !double.IsFinite(value)))
            throw new ArgumentException("The observed live part plan is invalid.");
        Scope.Validate();
    }
}

/// <summary>The binding between a prepared live part plan and a durable change.</summary>
public sealed record LivePartWriteRequest(string ChangeId, string OwnerSessionId, string Nonce, string PlanHash,
    [property: JsonPropertyName(LivePartWriteRequest.ApprovalField)] LivePartWritePlan Plan)
{
    /// <summary>The internal act job for both direct edits and restore.</summary>
    public const string Tool = "live_part_write_act";

    /// <summary>The discriminator inside an approval record.</summary>
    public const string ApprovalField = "livePartPlan";

    /// <summary>Serializes an approval and dispatch envelope.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.LivePartWriteRequest);

    /// <summary>Validates that the immutable approval credentials match the plan.</summary>
    public static LivePartWriteRequest Parse(JsonElement payload)
    {
        if (SnippetRequest.Fields(payload, Tool).Count != 5)
            throw new ArgumentException("Unexpected live part approval fields.");
        var request = payload.Deserialize(IpcJsonContext.Default.LivePartWriteRequest);
        if (request?.Plan is null || !WriteActRequest.IsChangeId(request.ChangeId) ||
            request.ChangeId == request.Plan.Scope?.PriorChangeId || string.IsNullOrWhiteSpace(request.OwnerSessionId) ||
            !Guid.TryParseExact(request.Nonce, "N", out var nonce) || nonce == Guid.Empty ||
            !string.Equals(request.PlanHash, request.Plan.ComputeHash(), StringComparison.Ordinal))
            throw new ArgumentException("The live part approval credentials do not match their plan.");
        request.Plan.Validate();
        return request;
    }
}
