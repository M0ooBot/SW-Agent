using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace SwAgent.Core.Ipc;

/// <summary>The direction of the experimental first-save transaction.</summary>
public enum FirstSaveDirection
{
    /// <summary>Give the existing untitled model its first path.</summary>
    Save,

    /// <summary>Restore the original untitled state and vacant destination.</summary>
    RestoreUntitled,

    /// <summary>Restore the displaced saved path and its verified live state.</summary>
    RestoreSaved,

    /// <summary>After an exact saved-window release, confirm completion from the retained files.</summary>
    ResumeUntitled,
}

/// <summary>The exact interrupted inverse and separately sealed release checkpoint.</summary>
public sealed record FirstSaveResumeBinding(string InterruptedChangeId, string InterruptedPlanHash, string ReleaseSha256);

/// <summary>The exact source/destination and the sealed ancestor receipt for an inverse.</summary>
public sealed record FirstSaveWriteScope(InstanceRef Instance, UntitledPartFirstSave Edit, FirstSaveDirection Direction,
    string? PriorChangeId = null, Guid? PriorLease = null, string? PriorManifestHash = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FirstSaveResumeBinding? Resume = null)
{
    /// <summary>The attached worker capability.</summary>
    public const string Capability = "first-save-untitled-part-v1";

    /// <summary>The additionally qualified first-save profile with a closed occupied destination.</summary>
    public const string OverwriteCapability = "first-save-untitled-part-overwrite-v1";

    /// <summary>The worker can resume an observed inverse from two exact escrows.</summary>
    public const string ResumeCapability = "first-save-resume-released-v1";

    /// <summary>The capability required for the exact requested and durably recorded profile.</summary>
    [JsonIgnore]
    public string RequiredCapability => Direction == FirstSaveDirection.ResumeUntitled ? ResumeCapability :
        Edit.Overwrite ? OverwriteCapability : Capability;

    /// <summary>The internal read-only preflight tool.</summary>
    public const string Tool = "first_save_part_preflight";

    /// <summary>Serializes the exact inspected scope.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.FirstSaveWriteScope);

    /// <summary>Parses preflight data from the bridge.</summary>
    public static FirstSaveWriteScope Parse(JsonElement payload)
    {
        var scope = payload.Deserialize(IpcJsonContext.Default.FirstSaveWriteScope) ??
            throw new ArgumentException("The first-save scope is missing.");
        scope.Validate();
        return scope;
    }

    internal void Validate()
    {
        if (Instance is not { Pid: > 0, Start: var started } || started == default || Edit is null ||
            !Enum.IsDefined(Direction) ||
            (Direction == FirstSaveDirection.Save
                ? PriorChangeId is not null || PriorLease is not null || PriorManifestHash is not null
                : !WriteActRequest.IsChangeId(PriorChangeId) || PriorLease is not { } lease ||
                  lease == Guid.Empty || !LivePartWriteScope.IsHash(PriorManifestHash)) ||
            (Direction == FirstSaveDirection.ResumeUntitled
                ? !Edit.Overwrite || Resume is not { } interrupted || interrupted.InterruptedChangeId == PriorChangeId ||
                  !WriteActRequest.IsChangeId(interrupted.InterruptedChangeId) ||
                  !LivePartWriteScope.IsHash(interrupted.InterruptedPlanHash) || !LivePartWriteScope.IsHash(interrupted.ReleaseSha256)
                : Resume is not null))
            throw new ArgumentException("The first-save scope does not bind the exact operation and previous receipt.");
        Edit.Validate();
    }
}

/// <summary>Evidence sealed and displayed before first save or its inverse.</summary>
public sealed record FirstSaveWritePlan(FirstSaveWriteScope Scope, Guid Token, string Title, int Stamp, bool Dirty,
    string Content, WriteFileIdentity OutputDirectory, WriteFileState? CurrentDisk = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WriteFileState? RetainedDestination = null)
{
    /// <summary>Serializes the worker's evidence into the confirmation.</summary>
    public JsonNode ToJson() => JsonSerializer.SerializeToNode(this, IpcJsonContext.Default.FirstSaveWritePlan)!;

    /// <summary>Hashes the exact approval evidence at the durable boundary.</summary>
    public string ComputeHash() => Convert.ToHexStringLower(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this, IpcJsonContext.Default.FirstSaveWritePlan)));

    /// <summary>Validates the worker's preflight report.</summary>
    public static FirstSaveWritePlan Read(JsonNode node)
    {
        var plan = node.Deserialize(IpcJsonContext.Default.FirstSaveWritePlan) ??
            throw new ArgumentException("The first-save plan is missing.");
        plan.Validate();
        return plan;
    }

    internal void Validate()
    {
        if (Scope is null || Token == Guid.Empty || string.IsNullOrWhiteSpace(Title) || Title.Length > 512 ||
            Title.Any(char.IsControl) || !LivePartWriteScope.IsHash(Content) || OutputDirectory is not { Volume: > 0 } ||
            (Scope.Direction == FirstSaveDirection.RestoreUntitled ||
             Scope.Direction != FirstSaveDirection.ResumeUntitled && Scope.Edit?.Overwrite == true
                ? !ClosedStepPlan.IsFingerprint(CurrentDisk) : CurrentDisk is not null) ||
            (Scope.Edit?.Overwrite == true && Scope.Direction != FirstSaveDirection.Save
                ? !ClosedStepPlan.IsFingerprint(RetainedDestination) || CurrentDisk?.Identity == RetainedDestination?.Identity
                : RetainedDestination is not null))
            throw new ArgumentException("The first-save continuity evidence is incomplete.");
        Scope.Validate();
    }
}

/// <summary>An approved first-save act, bound to exact preflight evidence and the durable change.</summary>
public sealed record FirstSaveWriteRequest(string ChangeId, string OwnerSessionId, string Nonce, string PlanHash,
    [property: JsonPropertyName(FirstSaveWriteRequest.ApprovalField)] FirstSaveWritePlan Plan)
{
    /// <summary>The internal write tool.</summary>
    public const string Tool = "first_save_part_act";

    /// <summary>The discriminator in durable history.</summary>
    public const string ApprovalField = "firstSavePlan";

    /// <summary>Serializes the durable approval.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.FirstSaveWriteRequest);

    /// <summary>Validates the exact approval and act binding.</summary>
    public static FirstSaveWriteRequest Parse(JsonElement payload)
    {
        if (SnippetRequest.Fields(payload, Tool).Count != 5)
            throw new ArgumentException("Unexpected first-save approval fields.");
        var request = payload.Deserialize(IpcJsonContext.Default.FirstSaveWriteRequest);
        if (request?.Plan is null || !WriteActRequest.IsChangeId(request.ChangeId) ||
            request.ChangeId == request.Plan.Scope?.PriorChangeId || string.IsNullOrWhiteSpace(request.OwnerSessionId) ||
            request.ChangeId == request.Plan.Scope?.Resume?.InterruptedChangeId ||
            !Guid.TryParseExact(request.Nonce, "N", out var nonce) || nonce == Guid.Empty ||
            !string.Equals(request.PlanHash, request.Plan.ComputeHash(), StringComparison.Ordinal))
            throw new ArgumentException("The first-save approval does not match its plan.");
        request.Plan.Validate();
        return request;
    }
}
