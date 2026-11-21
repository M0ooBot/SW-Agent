using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using SwAgent.Core.Paths;

namespace SwAgent.Core.Ipc;

/// <summary>The live target and optionally the previous change whose backed up state should be restored.</summary>
public sealed record LivePartWriteScope(InstanceRef Instance, LivePartDimensionEdit Edit, string? PriorChangeId = null,
    string? PriorPlanHash = null, string? PriorManifestHash = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PriorLoadedParent = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] OpenPartVersionUpgrade? OpenUpgrade = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WriteFileState? InterruptedOriginalDisk = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LoadedReleaseHash = null)
{
    /// <summary>The internal STA preflight job.</summary>
    public const string Tool = "live_part_write_preflight";

    /// <summary>The capability shared by preflight, act and restore.</summary>
    public const string Capability = "live-part-dimension-write-v1";

    /// <summary>The experimental worker can save one approved open part in place.</summary>
    public const string SaveCapability = "live-part-save-current-path-v1";

    /// <summary>The worker can preserve an already-dirty assembly while editing and restoring one loaded child.</summary>
    public const string LoadedChildCapability = "loaded-child-dimension-write-v1";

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
        Edit.Validate(versionUpgrade: OpenUpgrade is not null);
        OpenUpgrade?.Validate();
        if (OpenUpgrade?.DryRun == true && PriorChangeId is not null)
            throw new ArgumentException("An open version inspection cannot restore a live part.");
        if (PriorLoadedParent is not null && (PriorChangeId is null || Edit.SaveToCurrentPath ||
            !LivePartLoadedParent.IsNativePath(PriorLoadedParent, ".sldasm")))
            throw new ArgumentException("The retained loaded-child scope is invalid.");
        if (InterruptedOriginalDisk is not null && (PriorChangeId is null || Edit.SaveToCurrentPath ||
            PriorLoadedParent is not null || OpenUpgrade is not null || !ClosedStepPlan.IsFingerprint(InterruptedOriginalDisk)))
            throw new ArgumentException("Interrupted recovery requires one original standalone edit and its exact saved file.");
        if (LoadedReleaseHash is not null && (PriorLoadedParent is null || OpenUpgrade is not null || !IsHash(LoadedReleaseHash)))
            throw new ArgumentException("Loaded recovery requires the exact previously approved release and protected parent.");
    }

    internal static bool IsHash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
}

/// <summary>The exact kept-open parent and untouched loaded sibling in an approved live child edit.</summary>
public sealed record LivePartLoadedParent(string Path, WriteFileState Disk, string ContentSha256, int Stamp,
    string MateSha256, string SiblingPath, WriteFileState SiblingDisk, string SiblingStateSha256,
    int SiblingStamp, double SiblingMetres,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool SaveFlagClear = false)
{
    /// <summary>The qualified extrusion dimension for the preserving loaded path.</summary>
    public const string Dimension = "D1@Boss-Extrude1";

    internal bool IsValidFor(LivePartWriteScope scope) =>
        !scope.Edit.SaveToCurrentPath &&
        scope.Edit.Dimension == Dimension &&
        IsNativePath(Path, ".sldasm") && IsNativePath(SiblingPath, ".sldprt") &&
        !PathIdentity.Comparer.Equals(SiblingPath, scope.Edit.Target) &&
        (scope.PriorChangeId is null || !SaveFlagClear && PathIdentity.Comparer.Equals(Path, scope.PriorLoadedParent)) &&
        ClosedStepPlan.IsFingerprint(Disk) && ClosedStepPlan.IsFingerprint(SiblingDisk) &&
        LivePartWriteScope.IsHash(ContentSha256) && LivePartWriteScope.IsHash(MateSha256) &&
        LivePartWriteScope.IsHash(SiblingStateSha256) && double.IsFinite(SiblingMetres) && SiblingMetres > 0;

    internal static bool IsNativePath(string path, string extension) =>
        PathTranslator.TryToWindows(path, CallerInfo.Windows, out var normalized, out _) &&
        PathIdentity.Comparer.Equals(normalized, path) &&
        string.Equals(System.IO.Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Evidence presented and bound before the worker starts its durable backups.</summary>
public sealed record LivePartWritePlan(LivePartWriteScope Scope, string Token, WriteFileState Disk, double LiveMetres, bool Dirty,
    WriteFileState? RestoreDisk = null, WriteFileState? RestoreLive = null, double? RestoreMetres = null, bool RestoreDirty = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LivePartLoadedParent? LoadedParent = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NativePartVersion? DiskVersion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? RestoreSavedVersion = null)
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
            (Scope.InterruptedOriginalDisk is { } original && (original != Disk || !Dirty)) ||
            (LoadedParent is null ? Scope.PriorLoadedParent is not null : !LoadedParent.IsValidFor(Scope)) ||
            (LoadedParent is { } parent &&
                (parent.Disk.Identity == Disk.Identity || parent.SiblingDisk.Identity == Disk.Identity ||
                 parent.Disk.Identity == parent.SiblingDisk.Identity ||
                 (Scope.PriorChangeId is null ? Dirty : RestoreDisk is not { } restore ||
                     restore.Length != Disk.Length || restore.Sha256 != Disk.Sha256))) ||
            (Scope.PriorChangeId is null
                ? RestoreDisk is not null || RestoreLive is not null || RestoreMetres is not null || RestoreDirty
                : !ClosedStepPlan.IsFingerprint(RestoreDisk) || !ClosedStepPlan.IsFingerprint(RestoreLive) ||
                  RestoreMetres is not { } value || !double.IsFinite(value)))
            throw new ArgumentException("The observed live part plan is invalid.");
        Scope.Validate();
        if (Scope.OpenUpgrade is null)
        {
            if (DiskVersion is not null || RestoreSavedVersion is not null)
                throw new ArgumentException("Version observations require the exact open upgrade scope.");
        }
        else if (Dirty || RestoreDirty || LiveMetres != 0 ||
            DiskVersion is not { Saved: > 0, Latest: > 0 } version || version.Saved > version.Latest ||
            (Scope.PriorChangeId is null ? version.IsCurrent || RestoreSavedVersion is not null :
                RestoreSavedVersion is not { } restored || restored <= 0 || restored > version.Latest || restored == version.Saved))
            throw new ArgumentException("The approved open version transition is invalid.");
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
        if (request?.Plan is null || request.Plan.Scope?.OpenUpgrade?.DryRun == true || !WriteActRequest.IsChangeId(request.ChangeId) ||
            request.ChangeId == request.Plan.Scope?.PriorChangeId || string.IsNullOrWhiteSpace(request.OwnerSessionId) ||
            !Guid.TryParseExact(request.Nonce, "N", out var nonce) || nonce == Guid.Empty ||
            !string.Equals(request.PlanHash, request.Plan.ComputeHash(), StringComparison.Ordinal))
            throw new ArgumentException("The live part approval credentials do not match their plan.");
        request.Plan.Validate();
        return request;
    }
}
