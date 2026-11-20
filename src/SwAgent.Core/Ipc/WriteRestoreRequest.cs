using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SwAgent.Core.Ipc;

/// <summary>The approved single STEP output restore, including both current and previous bytes.</summary>
public sealed record StepRestorePlan(InstanceRef Instance, string PriorChangeId, string OutputFolder,
    WriteFileIdentity OutputIdentity, string FileName, WriteFileState? Current = null, WriteFileState? Archived = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<WriteOutputEntry>? OutputTree = null)
{
    /// <summary>Hashes the exact restore plan approved for this change.</summary>
    public string ComputeHash() => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(this, IpcJsonContext.Default.StepRestorePlan)));

    internal void Validate()
    {
        if (Instance is not { Pid: > 0, Start: var start } || start == default ||
            !WriteActRequest.IsChangeId(PriorChangeId) || string.IsNullOrWhiteSpace(OutputFolder) ||
            !Path.IsPathFullyQualified(OutputFolder) || !ClosedStepPlan.IsIdentity(OutputIdentity) ||
            !ClosedStepPlan.IsStepLeaf(FileName) || (Current is null && Archived is null) ||
            (Current is not null && !ClosedStepPlan.IsFingerprint(Current)) ||
            (Archived is not null && !ClosedStepPlan.IsFingerprint(Archived)))
            throw new ArgumentException("The approved STEP restore scope is invalid.");
        if (OutputTree is not null)
            WriteOutputTree.RequireSelected(OutputTree, OutputIdentity, FileName, Current);
    }
}

/// <summary>Bridge-to-worker scope and handshake credentials for a confirmed single STEP restore.</summary>
public sealed record WriteRestoreRequest(string ChangeId, string OwnerSessionId, string Nonce,
    string PlanHash, StepRestorePlan Plan)
{
    /// <summary>Internal worker tool name, absent from MCP discovery.</summary>
    public const string Tool = "write_restore";

    /// <summary>Writes the private worker payload.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.WriteRestoreRequest);

    /// <summary>Checks the immutable approved restore plan.</summary>
    public static WriteRestoreRequest Parse(JsonElement payload)
    {
        var fields = SnippetRequest.Fields(payload, Tool);
        if (fields.Count != 5)
            throw new ArgumentException("Unexpected confirmed restore fields.");
        var request = payload.Deserialize(IpcJsonContext.Default.WriteRestoreRequest);
        if (request?.Plan is null || !WriteActRequest.IsChangeId(request.ChangeId) ||
            request.ChangeId == request.Plan.PriorChangeId ||
            string.IsNullOrWhiteSpace(request.OwnerSessionId) || !Guid.TryParseExact(request.Nonce, "N", out _) ||
            !string.Equals(request.PlanHash, request.Plan.ComputeHash(), StringComparison.Ordinal))
            throw new ArgumentException("The confirmed restore credentials do not match their plan.");
        request.Plan.Validate();
        return request;
    }
}
