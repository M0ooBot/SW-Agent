using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SwAgent.Core.Ipc;

/// <summary>
/// Undo of a live edit kept at recovery level <c>disk-backup</c> (SPEC/11 §6.5): the saved file's backup is put back, only while
/// every SolidWorks session has the part closed, so no unsaved live state can be lost. The file it replaces is archived first.
/// </summary>
/// <param name="Instance">The attached SolidWorks process, whose sessions must have the part closed.</param>
/// <param name="PriorChangeId">The live edit whose backup is restored.</param>
/// <param name="Target">The part's saved path.</param>
/// <param name="Backup">The backup the live edit took, under its change's backup folder.</param>
/// <param name="BackupLength">The backup's length.</param>
/// <param name="BackupSha256">The backup's bytes: the saved file as the live edit's preflight observed it.</param>
public sealed record AgentDiskRestoreRequest(InstanceRef Instance, string PriorChangeId, string Target, string Backup, long BackupLength,
    string BackupSha256)
{
    /// <summary>Worker capability.</summary>
    public const string Capability = "agent-disk-restore-v1";

    /// <summary>The preflight worker tool.</summary>
    public const string Tool = "agent_disk_restore_preflight";

    /// <summary>The route the result reports.</summary>
    public const string Route = "disk-backup-restore";

    /// <summary>Serializes the request for the worker.</summary>
    /// <returns>The payload.</returns>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.AgentDiskRestoreRequest);

    /// <summary>Parses and validates a request.</summary>
    /// <param name="payload">The payload.</param>
    /// <returns>The request.</returns>
    public static AgentDiskRestoreRequest Parse(JsonElement payload)
    {
        var request = payload.Deserialize(IpcJsonContext.Default.AgentDiskRestoreRequest) ??
            throw new ArgumentException("The disk backup restore scope is missing.");
        request.Validate();
        return request;
    }

    internal void Validate()
    {
        if (Instance is not { Pid: > 0, Start: var started } || started == default || !WriteActRequest.IsChangeId(PriorChangeId) ||
            string.IsNullOrWhiteSpace(Target) || !Path.IsPathFullyQualified(Target) || !ClosedStepPlan.IsPartLeaf(Path.GetFileName(Target)) ||
            string.IsNullOrWhiteSpace(Backup) || !Path.IsPathFullyQualified(Backup) || BackupLength <= 0 ||
            BackupSha256 is not { Length: 64 } || !BackupSha256.All(char.IsAsciiHexDigit))
            throw new ArgumentException("The disk backup restore scope is invalid.");
    }
}

/// <summary>The worker's observation of a disk backup restore, bound to the approval.</summary>
/// <param name="Request">The request.</param>
/// <param name="Current">The saved file the restore replaces.</param>
/// <param name="Folder">The folder that holds it.</param>
public sealed record AgentDiskRestorePlan(AgentDiskRestoreRequest Request, WriteFileState Current, WriteFileIdentity Folder)
{
    /// <summary>The field of the preflight result that holds the plan.</summary>
    public const string Field = "diskRestorePlan";

    /// <summary>Hashes the exact plan bound to approval and dispatch.</summary>
    /// <returns>The hash.</returns>
    public string ComputeHash() => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this, IpcJsonContext.Default.AgentDiskRestorePlan)));

    /// <summary>The plan as JSON.</summary>
    /// <returns>The node.</returns>
    public JsonNode ToJson() => JsonSerializer.SerializeToNode(this, IpcJsonContext.Default.AgentDiskRestorePlan)!;

    /// <summary>Parses a plan the worker reported.</summary>
    /// <param name="node">The plan.</param>
    /// <returns>The plan, or null when it is not one.</returns>
    public static AgentDiskRestorePlan? Read(JsonNode? node)
    {
        try { return node?.Deserialize(IpcJsonContext.Default.AgentDiskRestorePlan); }
        catch (JsonException) { return null; }
    }
}

/// <summary>Dispatch of an approved disk backup restore.</summary>
/// <param name="ChangeId">The restore's own change.</param>
/// <param name="OwnerSessionId">The session that owns it.</param>
/// <param name="Nonce">The dispatch nonce.</param>
/// <param name="PlanHash">The approved plan's hash.</param>
/// <param name="Plan">The approved plan.</param>
public sealed record AgentDiskRestoreActRequest(string ChangeId, string OwnerSessionId, string Nonce, string PlanHash, AgentDiskRestorePlan Plan)
{
    /// <summary>The act worker tool.</summary>
    public const string Tool = "agent_disk_restore_act";

    /// <summary>Serializes the dispatch for the worker.</summary>
    /// <returns>The payload.</returns>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.AgentDiskRestoreActRequest);

    /// <summary>Parses the dispatch and validates its binding.</summary>
    /// <param name="payload">The payload.</param>
    /// <returns>The dispatch.</returns>
    public static AgentDiskRestoreActRequest Parse(JsonElement payload)
    {
        var request = payload.Deserialize(IpcJsonContext.Default.AgentDiskRestoreActRequest);
        if (request?.Plan?.Request is null || request.Plan.Current is null || request.Plan.Folder is null ||
            !WriteActRequest.IsChangeId(request.ChangeId) || request.ChangeId == request.Plan.Request.PriorChangeId ||
            string.IsNullOrWhiteSpace(request.OwnerSessionId) || !Guid.TryParseExact(request.Nonce, "N", out var nonce) || nonce == Guid.Empty ||
            !string.Equals(request.PlanHash, request.Plan.ComputeHash(), StringComparison.Ordinal))
            throw new ArgumentException("The disk backup restore dispatch does not match its approved plan.");
        request.Plan.Request.Validate();
        return request;
    }
}
