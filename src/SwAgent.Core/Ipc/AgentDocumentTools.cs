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

/// <summary>Scoped live identity and observation. <c>Configuration</c> is null for a drawing, which has none.</summary>
public sealed record AgentDocumentState(string DocumentRef, string Path, string Title,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Configuration, bool Dirty, int Stamp, int Type, bool Visible);

/// <summary>Evidence of a verified checkpoint copy for manual recovery.</summary>
public sealed record AgentDocumentCheckpoint(string CheckpointId, AgentDocumentState Document,
    string RecoveryGuarantee, string CopyPath, string Sha256, string LiveContentSha256, WriteFileState? SourceDisk,
    IReadOnlyList<string> VerifiedChecks, IReadOnlyList<string> ObservationGaps);

/// <summary>
/// A native copy of a live document saved without a comparison (SPEC/11 §6.5 <c>unverified-copy</c>): it holds the unsaved state
/// for manual recovery, but nothing showed that it matches the live model.
/// </summary>
/// <param name="DocumentRef">The copied document.</param>
/// <param name="CopyPath">The copy, under the change's backup folder.</param>
/// <param name="Sha256">The copy's bytes.</param>
/// <param name="Length">The copy's length.</param>
/// <param name="OriginalPath">Where the copied document is saved, for a copy of a loaded part a live assembly edit takes.</param>
public sealed record AgentUnverifiedCopy(string DocumentRef, string CopyPath, string Sha256, long Length,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OriginalPath = null)
{
    /// <summary>The folder of a change's backup that holds its unverified copies.</summary>
    public const string Folder = "live-copy";

    /// <summary>The record written beside each copy, which the bridge reads back.</summary>
    public const string RecordSuffix = ".json";

    /// <summary>The backup subfolder of a cleanup's unverified copy, named by the artifact's close position from 0.</summary>
    /// <param name="index">The close position.</param>
    /// <returns>The folder name.</returns>
    public static string CleanupFolder(int index) => "unverified-" + (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>Evidence of a live document created by a particular change.</summary>
public sealed record AgentDocumentArtifact(string ArtifactRef, string ChangeId, AgentDocumentState Document);

/// <summary>Explicit cleanup scope.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AgentCleanupRequest(InstanceRef Instance,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? PriorChangeId, string[] ArtifactRefs,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AgentAssemblyLifetimeProof? AssemblyLifetime = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Waivable = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AgentDocumentArtifact[]? Inherited = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? InheritedOwnerSessionId = null)
{
    // Waivable (SPEC/11 §5.2 item 2): the rule classes the change's frozen mode lets the worker waive; null in Guarded. It is
    // part of the cleanup plan hash through the plan's request.
    // PriorChangeId (SPEC/11 §6.6 item 4): null when the artifacts come from several changes, each of which the bridge checked is
    // owned by the requesting session; the worker then accepts each artifact under its own change.
    // Inherited (SPEC/11 §6.6 item 2): artifacts an earlier worker generation recorded for this SolidWorks process, which a
    // recycled worker has no witness for. The worker adopts each by its untitled title and type, with no change notices, so a
    // dirty one is closed only after the user confirms (floor-ask.discard-unsaved). Only a request that may waive proof carries them,
    // with InheritedOwnerSessionId: the requesting session, which the bridge checked owns each artifact's change.

    /// <summary>The most artifacts one cleanup handles.</summary>
    public const int MaxArtifacts = 32;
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
        if (Instance is not { Pid: > 0, Start: var started } || started == default ||
            PriorChangeId is not null && !IsChangeId(PriorChangeId) || PriorChangeId is null && AssemblyLifetime is not null ||
            !ValidArtifactRefs(ArtifactRefs) || AssemblyLifetime is { } proof &&
            (string.IsNullOrWhiteSpace(proof.WorkerGeneration) || !Path.IsPathFullyQualified(proof.AssemblyPath) ||
             proof.LockIdentity is null or { Volume: 0, Low: 0, High: 0 }))
            throw new ArgumentException("Cleanup requires one or more distinct owned artifact references, and a valid previous change ID when one is named.");
        if (!Safety.SafetyWaivers.IsValidSet(Waivable))
            throw new ArgumentException("Invalid waivable rule classes.");
        if (Inherited is not null && (Waivable is null || Inherited.Length is 0 or > MaxArtifacts ||
            Inherited.Any(artifact => artifact?.Document is not { Path.Length: 0, Type: 1 or 2 } document ||
                string.IsNullOrWhiteSpace(document.Title) || !ArtifactRefs.Contains(artifact.ArtifactRef, StringComparer.Ordinal) ||
                !IsChangeId(artifact.ChangeId) || PriorChangeId is not null && artifact.ChangeId != PriorChangeId) ||
            Inherited.Select(artifact => artifact.ArtifactRef).Distinct(StringComparer.Ordinal).Count() != Inherited.Length ||
            string.IsNullOrWhiteSpace(InheritedOwnerSessionId)))
            throw new ArgumentException("Inherited cleanup artifacts must be distinct requested untitled documents of a change, carried only where proof may be waived, with their owner session.");
        if (Inherited is null && InheritedOwnerSessionId is not null)
            throw new ArgumentException("An inherited owner session comes only with inherited artifacts.");
    }
}

/// <summary>Identity checked by the bridge against an assembly lock handle it has continuously held since act.</summary>
public sealed record AgentAssemblyLifetimeProof(string WorkerGeneration, string AssemblyPath, WriteFileIdentity LockIdentity);

/// <summary>Cleanup scope verified against the worker's ownership evidence.</summary>
public sealed record AgentCleanupPlan(AgentCleanupRequest Request, AgentDocumentArtifact Artifact,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AgentDocumentArtifact[]? AdditionalArtifacts = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AgentCleanupRetention[]? RetainedArtifacts = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonObject? AssemblyEditEvidence = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? CaptureMilliseconds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Safety.SafetyWaiver[]? Waivers = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AgentCleanupDisposition[]? Dispositions = null)
{
    // Waivers and Dispositions (SPEC/11 §6.6): null when every approved artifact has its originating proof, as in Guarded. With
    // proof.cleanup-unproven waived, Dispositions has one row per approved artifact, in close order: whether it gets a checked copy
    // or only an unverified one, and the reasons the user is asked before it is closed (floor-ask.discard-unsaved).

    /// <summary>Whether the plan's waivers and dispositions are well formed and allowed by its request.</summary>
    /// <returns>Whether they are.</returns>
    public bool HasValidWaivers()
    {
        if (Waivers is null)
            return Dispositions is null || Dispositions.All(row => row?.Copy == AgentCleanupDisposition.Checked) && DispositionsCover();
        // A waived proof must say what each artifact gets instead: the dispositions are required, and at least one is not checked.
        var proofWaived = Waivers.Any(waiver => waiver?.RuleId == Safety.SafetyRules.ProofCleanupUnproven);
        return Waivers.Length is > 0 and <= Safety.SafetyWaiver.MaxCount &&
            Waivers.All(waiver => waiver is not null && waiver.IsValid() && Safety.SafetyWaivers.Allows(Request.Waivable, waiver.RuleId)) &&
            Waivers.Select(waiver => waiver.RuleId).Distinct(StringComparer.Ordinal).Count() == Waivers.Length &&
            (proofWaived
                ? Dispositions is not null && DispositionsCover() && Dispositions.Any(row => row.Copy != AgentCleanupDisposition.Checked)
                : Dispositions is null || DispositionsCover());

        bool DispositionsCover() => Dispositions!.Length == OrderedArtifacts().Count() &&
            Dispositions.Zip(OrderedArtifacts()).All(pair => pair.First is { } row && row.ArtifactRef == pair.Second.ArtifactRef &&
                row.Copy is AgentCleanupDisposition.Checked or AgentCleanupDisposition.Unverified or AgentCleanupDisposition.NoCopy &&
                (row.Copy != AgentCleanupDisposition.NoCopy || row.DiscardReasons is { Length: > 0 }) &&
                (row.DiscardReasons is null || row.DiscardReasons.Length is > 0 and <= 4 && row.DiscardReasons.All(reason => reason is { Length: > 0 and <= 512 })));
    }

    /// <summary>The artifacts the user must confirm closing without saving (floor-ask.discard-unsaved), in close order.</summary>
    [JsonIgnore]
    public IReadOnlyList<AgentCleanupDisposition> DiscardRisks => [.. (Dispositions ?? []).Where(row => row.DiscardReasons is { Length: > 0 })];

    /// <summary>The disposition of an approved artifact: its copy and any floor-ask reasons; a checked copy without one.</summary>
    /// <param name="artifactRef">The artifact.</param>
    /// <returns>The disposition.</returns>
    public AgentCleanupDisposition DispositionOf(string artifactRef) =>
        Dispositions?.SingleOrDefault(row => row.ArtifactRef == artifactRef) ?? new(artifactRef, AgentCleanupDisposition.Checked);

    /// <summary>The recovery level of the whole cleanup when proof was waived: the weakest copy any artifact gets (SPEC/11 §6.5).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RecoveryLevel => Dispositions is null ? null : OrderedArtifacts().Select(artifact => DispositionOf(artifact.ArtifactRef).Copy switch
    {
        AgentCleanupDisposition.Unverified => Safety.RecoveryLevels.UnverifiedCopy,
        AgentCleanupDisposition.NoCopy => Safety.RecoveryLevels.None,
        _ => Safety.RecoveryLevels.VerifiedCheckpoint,
    }).Aggregate(Safety.RecoveryLevels.VerifiedCheckpoint, Safety.RecoveryLevels.Weaker);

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
                   !string.IsNullOrWhiteSpace(state.Title) && AgentCleanupRequest.IsChangeId(item.ChangeId) &&
                   (Request.PriorChangeId is null || item.ChangeId == Request.PriorChangeId)) &&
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
    /// <summary>
    /// What cleanup keeps for manual recovery: a checked native copy of each artifact, unless proof was waived (SPEC/11 §6.5), when
    /// the guarantee names the weakest copy any artifact gets.
    /// </summary>
    public string RecoveryGuarantee => RecoveryLevel switch
    {
        null or Safety.RecoveryLevels.VerifiedCheckpoint => CheckedCopyGuarantee,
        Safety.RecoveryLevels.UnverifiedCopy => "manual-recovery-from-unverified-copy",
        _ => "no-recovery",
    };

    /// <summary>The guarantee of a cleanup that keeps a checked native copy of every artifact.</summary>
    public const string CheckedCopyGuarantee = "manual-recovery-from-checked-copy";
}

/// <summary>
/// How cleanup handles one approved artifact whose proof was waived (SPEC/11 §6.6): the copy it takes before closing, and the
/// reasons the user is asked first, if any.
/// </summary>
/// <param name="ArtifactRef">The artifact.</param>
/// <param name="Copy"><see cref="Checked"/>, <see cref="Unverified"/> or <see cref="NoCopy"/>.</param>
/// <param name="DiscardReasons">Why closing it could discard work SW-Agent cannot attribute to itself; null when nothing is asked.</param>
public sealed record AgentCleanupDisposition(string ArtifactRef, string Copy,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? DiscardReasons = null)
{
    /// <summary>A checkpoint copy compared against the originating proof, as today.</summary>
    public const string Checked = "checked";

    /// <summary>A native copy saved without a comparison.</summary>
    public const string Unverified = "unverified";

    /// <summary>An earlier attempt could not save any copy; the user confirms closing without one.</summary>
    public const string NoCopy = "none";
}

/// <summary>A requested artifact excluded from close with its reason.</summary>
public sealed record AgentCleanupRetention(string ArtifactRef,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Title, string Reason);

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
            request.Plan.OrderedArtifacts().Any(artifact => artifact.ChangeId == request.ChangeId) ||
            !request.Plan.CoversRequest() || !request.Plan.HasValidWaivers())
            throw new ArgumentException("The cleanup approval must bind a new durable change to the requested artifact and originating change.");
        return request;
    }
}
