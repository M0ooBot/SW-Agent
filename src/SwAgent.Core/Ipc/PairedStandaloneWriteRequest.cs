using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using SwAgent.Core.Paths;

namespace SwAgent.Core.Ipc;

/// <summary>Binds a paired edit or inverse to the exact attached process.</summary>
public sealed record PairedStandaloneScope(InstanceRef Instance, PairedStandaloneEdit Edit, string? PriorChangeId = null,
    string? PriorPlanHash = null, string? PriorManifestHash = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? InterruptedFirstMember = null)
{
    /// <summary>The guarded paired preflight worker operation.</summary>
    public const string Tool = "paired_standalone_preflight";

    /// <summary>Advertises paired standalone edit and compensation support.</summary>
    public const string Capability = "paired-standalone-dimension-write-v1";

    /// <summary>Serializes the requested paired scope.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.PairedStandaloneScope);

    /// <summary>Reads the paired scope at the worker boundary.</summary>
    public static PairedStandaloneScope Parse(JsonElement payload)
    {
        var scope = payload.Deserialize(IpcJsonContext.Default.PairedStandaloneScope)
            ?? throw new ArgumentException("The paired standalone scope is missing.");
        scope.Validate();
        return scope;
    }

    internal void Validate()
    {
        if (Instance is not { Pid: > 0, Start: var started } || started == default || Edit is null ||
            (PriorChangeId is null) != (PriorPlanHash is null) || (PriorChangeId is null) != (PriorManifestHash is null) ||
            InterruptedFirstMember is not null && (InterruptedFirstMember != true || PriorChangeId is null) ||
            PriorChangeId is not null && (!WriteActRequest.IsChangeId(PriorChangeId) ||
                !LivePartWriteScope.IsHash(PriorPlanHash) || !LivePartWriteScope.IsHash(PriorManifestHash)))
            throw new ArgumentException("The paired standalone scope is invalid.");
        Edit.Validate();
    }
}

/// <summary>Independently observed state of one approved live part and its saved file.</summary>
public sealed record PairedStandaloneCurrent(WriteFileState Disk, double Metres, bool Dirty, int Stamp, string ContentSha256);

/// <summary>Exact retained native target images for one member of a confirmed inverse.</summary>
public sealed record PairedStandaloneDesired(WriteFileState Saved, WriteFileState Live, double Metres, bool Dirty, string ContentSha256);

/// <summary>Exact ordered paired plan presented before act.</summary>
public sealed record PairedStandaloneWritePlan(PairedStandaloneScope Scope, string Token, string ActiveTarget,
    IReadOnlyList<PairedStandaloneCurrent> Current, IReadOnlyList<PairedStandaloneDesired>? Desired = null)
{
    /// <summary>Hashes the exact paired plan, including the original active part.</summary>
    public string ComputeHash() => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(this, IpcJsonContext.Default.PairedStandaloneWritePlan)));

    /// <summary>Reports the scoped observations to the bridge.</summary>
    public JsonNode ToJson() => JsonSerializer.SerializeToNode(this, IpcJsonContext.Default.PairedStandaloneWritePlan)!;

    /// <summary>Checks the scope and both member observations.</summary>
    public static PairedStandaloneWritePlan Read(JsonNode evidence)
    {
        var plan = evidence.Deserialize(IpcJsonContext.Default.PairedStandaloneWritePlan)
            ?? throw new ArgumentException("The paired standalone observation is missing.");
        plan.Validate();
        return plan;
    }

    internal void Validate()
    {
        if (Scope is null || !Guid.TryParseExact(Token, "N", out var token) || token == Guid.Empty ||
            Current is not [var first, var second] || !ValidCurrent(first) || !ValidCurrent(second) ||
            first.Disk.Identity == second.Disk.Identity)
            throw new ArgumentException("The paired observation must bind two distinct saved parts.");
        Scope.Validate();
        if (!PathIdentity.Comparer.Equals(ActiveTarget, Scope.Edit.First.Target) &&
            !PathIdentity.Comparer.Equals(ActiveTarget, Scope.Edit.Second.Target))
            throw new ArgumentException("The active part is outside the approved pair.");
        if (Scope.PriorChangeId is null
            ? Desired is not null || first.Dirty || second.Dirty
            : Desired is not [var firstDesired, var secondDesired] ||
                !ValidDesired(firstDesired, first) || !ValidDesired(secondDesired, second) ||
                new[] { first.Disk.Identity, second.Disk.Identity, firstDesired.Saved.Identity, firstDesired.Live.Identity,
                    secondDesired.Saved.Identity, secondDesired.Live.Identity }.Distinct().Count() != 6)
            throw new ArgumentException("The paired plan does not establish two independent recovery states.");
    }

    private static bool ValidCurrent(PairedStandaloneCurrent? value) =>
        value is not null && Valid(value.Disk, value.Metres, value.ContentSha256);

    private static bool ValidDesired(PairedStandaloneDesired? value, PairedStandaloneCurrent current) =>
        value is not null && Valid(value.Saved, value.Metres, value.ContentSha256) &&
        ClosedStepPlan.IsFingerprint(value.Live) && value.Saved.Sha256 == current.Disk.Sha256 &&
        value.Saved.Length == current.Disk.Length;

    private static bool Valid(WriteFileState disk, double metres, string digest) =>
        ClosedStepPlan.IsFingerprint(disk) && double.IsFinite(metres) && metres > 0 && LivePartWriteScope.IsHash(digest);
}

/// <summary>Authorizes one paired edit or inverse at the durable act boundary.</summary>
public sealed record PairedStandaloneWriteRequest(string ChangeId, string OwnerSessionId, string Nonce, string PlanHash,
    [property: JsonPropertyName(PairedStandaloneWriteRequest.ApprovalField)] PairedStandaloneWritePlan Plan)
{
    /// <summary>The guarded paired write worker operation.</summary>
    public const string Tool = "paired_standalone_write";

    /// <summary>Distinguishes the paired approval from the standalone single-part plan.</summary>
    public const string ApprovalField = "pairedStandalonePlan";

    /// <summary>Serializes the exact approved write.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.PairedStandaloneWriteRequest);

    /// <summary>Validates the credential and unchanged paired plan.</summary>
    public static PairedStandaloneWriteRequest Parse(JsonElement payload)
    {
        var fields = SnippetRequest.Fields(payload, Tool);
        var request = payload.Deserialize(IpcJsonContext.Default.PairedStandaloneWriteRequest);
        if (fields.Count != 5 || request?.Plan is null || !WriteActRequest.IsChangeId(request.ChangeId) ||
            string.IsNullOrWhiteSpace(request.OwnerSessionId) || !Guid.TryParseExact(request.Nonce, "N", out var nonce) ||
            nonce == Guid.Empty || request.ChangeId == request.Plan.Scope?.PriorChangeId)
            throw new ArgumentException("The paired standalone write credential is invalid.");
        request.Plan.Validate();
        return request.PlanHash == request.Plan.ComputeHash() ? request :
            throw new ArgumentException("The paired standalone credential does not match the approved plan.");
    }
}
