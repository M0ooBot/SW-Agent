using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;
using SwAgent.Core.Jobs;

namespace SwAgent.Core.Ipc;

/// <summary>Worker tools for agent-directed live-document inspection and recovery.</summary>
public static class AgentDocumentTools
{
    /// <summary>Worker capability for the document tools.</summary>
    public const string Capability = "agent-document-tools-v1";
    /// <summary>Inspect an explicit live document.</summary>
    public const string Describe = "agent_document_describe";
    /// <summary>Capture a private native copy of a live document.</summary>
    public const string Checkpoint = "agent_document_checkpoint";
    /// <summary>Resolve the requested cleanup to a concrete owned document.</summary>
    public const string CleanupPreflight = "agent_cleanup_preflight";
    /// <summary>Execute an approved and backed-up cleanup.</summary>
    public const string CleanupAct = "agent_cleanup_act";
    /// <summary>Durable native identity receipt for objects created by a live assembly edit.</summary>
    public const string AssemblyEditReceiptName = "assembly-edit-created.json";
}

/// <summary>Scoped live identity and observation.</summary>
public sealed record AgentDocumentState(string DocumentRef, string Path, string Title, string? Configuration,
    bool Dirty, int Stamp, int Type, bool Visible);

/// <summary>Evidence of a verified checkpoint copy for manual recovery.</summary>
public sealed record AgentDocumentCheckpoint(string CheckpointId, AgentDocumentState Document,
    string RecoveryGuarantee, string CopyPath, string Sha256, string LiveContentSha256, WriteFileState? SourceDisk,
    IReadOnlyList<string> VerifiedChecks, IReadOnlyList<string> ObservationGaps);

/// <summary>Evidence of a live document created by a particular change.</summary>
public sealed record AgentDocumentArtifact(string ArtifactRef, string ChangeId, AgentDocumentState Document);

/// <summary>Explicit cleanup scope.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AgentCleanupRequest(InstanceRef Instance, string PriorChangeId, string[] ArtifactRefs,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AgentAssemblyLifetimeProof? AssemblyLifetime = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Waivable = null)
{
    // Waivable (SPEC/11 §5.2 item 2): the rule classes the change's frozen mode lets the worker waive; null in Guarded. It is
    // part of the cleanup plan hash through the plan's request.
    /// <summary>Serializes the request for the worker.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.AgentCleanupRequest);

    /// <summary>Parses and validates the cleanup scope.</summary>
    public static AgentCleanupRequest Parse(JsonElement payload)
    {
        var request = payload.Deserialize(IpcJsonContext.Default.AgentCleanupRequest) ??
            throw new ArgumentException("Missing cleanup scope.");
        request.Validate();
        return request;
    }

    /// <summary>Checks the size, format and uniqueness of an explicit cleanup set.</summary>
    public static bool ValidArtifactRefs(string[]? artifacts) => artifacts is { Length: > 0 and <= 32 } &&
        artifacts.Distinct(StringComparer.Ordinal).Count() == artifacts.Length &&
        artifacts.All(artifact => artifact is { Length: 41 } && artifact.StartsWith("artifact:", StringComparison.Ordinal) &&
            Guid.TryParseExact(artifact.AsSpan(9), "N", out _));

    internal static bool IsChangeId(string? value) =>
        value is { Length: 28 } && value.StartsWith("c_", StringComparison.Ordinal) &&
        JobId.TryParse("j_" + value[2..], out _);

    internal void Validate()
    {
        if (Instance is not { Pid: > 0, Start: var started } || started == default || !IsChangeId(PriorChangeId) ||
            !ValidArtifactRefs(ArtifactRefs) || AssemblyLifetime is { } proof &&
            (string.IsNullOrWhiteSpace(proof.WorkerGeneration) || !Path.IsPathFullyQualified(proof.AssemblyPath) ||
             proof.LockIdentity is null or { Volume: 0, Low: 0, High: 0 }))
            throw new ArgumentException("Cleanup requires a previous change ID and one or more distinct owned artifact references.");
        if (!Safety.SafetyWaivers.IsValidSet(Waivable))
            throw new ArgumentException("Invalid waivable rule classes.");
    }
}

/// <summary>Identity checked by the bridge against an assembly lock handle it has continuously held since act.</summary>
public sealed record AgentAssemblyLifetimeProof(string WorkerGeneration, string AssemblyPath, WriteFileIdentity LockIdentity);

/// <summary>Cleanup scope verified against the worker's ownership evidence.</summary>
public sealed record AgentCleanupPlan(AgentCleanupRequest Request, AgentDocumentArtifact Artifact,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AgentDocumentArtifact[]? AdditionalArtifacts = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AgentCleanupRetention[]? RetainedArtifacts = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonObject? AssemblyEditEvidence = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? CaptureMilliseconds = null)
{
    /// <summary>The concrete SolidWorks instance to which approval applies.</summary>
    public InstanceRef Instance => Request.Instance;
    /// <summary>The worker route being approved.</summary>
    [SuppressMessage("Performance", "CA1822", Justification = "This is part of the serialized approval plan.")]
    public string Route => AssemblyEditEvidence is not null ? "live-assembly-edit-cleanup" : Artifact.Document.Type == 1 && AdditionalArtifacts is null && RetainedArtifacts is null
        ? "owned-untitled-part-close" : "owned-untitled-document-close";

    /// <summary>The exact close order approved by the operator.</summary>
    public IEnumerable<AgentDocumentArtifact> OrderedArtifacts() => [Artifact, .. AdditionalArtifacts ?? []];

    /// <summary>Validate that every requested artifact is closed or explicitly retained.</summary>
    public bool CoversRequest()
    {
        if (AssemblyEditEvidence is not null)
            return Request.ArtifactRefs is [var artifact] && artifact == Artifact.ArtifactRef &&
                Artifact.ChangeId == Request.PriorChangeId && Artifact.Document is { Type: 2, Visible: true };
        var candidates = OrderedArtifacts().ToArray();
        return candidates.All(item => item?.Document is { Path.Length: 0, Visible: true, Type: 1 or 2 } state &&
                   !string.IsNullOrWhiteSpace(state.Title) && item.ChangeId == Request.PriorChangeId) &&
               candidates.Select(item => item.Document.DocumentRef).Distinct(StringComparer.Ordinal).Count() == candidates.Length &&
               candidates.Select(item => item.Document.Type).SequenceEqual(candidates.Select(item => item.Document.Type).OrderDescending()) &&
               (RetainedArtifacts ?? []).All(item => item is not null && !string.IsNullOrWhiteSpace(item.Reason)) &&
               Request.ArtifactRefs.Order(StringComparer.Ordinal).SequenceEqual(
                   candidates.Select(item => item.ArtifactRef).Concat((RetainedArtifacts ?? []).Select(item => item.ArtifactRef))
                       .Order(StringComparer.Ordinal), StringComparer.Ordinal);
    }
    /// <summary>Closing the live model always requires a separate approval.</summary>
    [SuppressMessage("Performance", "CA1822", Justification = "This is part of the serialized approval plan.")]
    public bool RequiresApproval => true;
    /// <summary>Cleanup retains a checked native copy for manual recovery.</summary>
    [SuppressMessage("Performance", "CA1822", Justification = "This is part of the serialized approval plan.")]
    public string RecoveryGuarantee => "manual-recovery-from-checked-copy";
}

/// <summary>A requested artifact excluded from close with its reason.</summary>
public sealed record AgentCleanupRetention(string ArtifactRef, string? Title, string Reason);

/// <summary>Approval bound to an exact cleanup scope and durable change.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AgentCleanupActRequest(string ChangeId, string OwnerSessionId, string Nonce,
    string PlanHash, AgentCleanupPlan Plan)
{
    /// <summary>Hashes the approved request with the hash field excluded.</summary>
    public string ComputePlanHash() => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(this with { PlanHash = "" }, IpcJsonContext.Default.AgentCleanupActRequest)));

    /// <summary>Serializes the approval for the worker.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.AgentCleanupActRequest);

    /// <summary>Parses and validates cleanup approval.</summary>
    public static AgentCleanupActRequest Parse(JsonElement payload)
    {
        var request = payload.Deserialize(IpcJsonContext.Default.AgentCleanupActRequest);
        if (request is null || !AgentCleanupRequest.IsChangeId(request.ChangeId) ||
            string.IsNullOrWhiteSpace(request.OwnerSessionId) || !Guid.TryParseExact(request.Nonce, "N", out var nonce) ||
            nonce == Guid.Empty || request.Plan is not { Request: not null, Artifact: not null } ||
            request.PlanHash != request.ComputePlanHash())
            throw new ArgumentException("The cleanup approval is missing or does not match the scope.");
        request.Plan.Request.Validate();
        if (request.ChangeId == request.Plan.Request.PriorChangeId ||
            !request.Plan.CoversRequest())
            throw new ArgumentException("The cleanup approval must bind a new durable change to the requested artifact and originating change.");
        return request;
    }
}
