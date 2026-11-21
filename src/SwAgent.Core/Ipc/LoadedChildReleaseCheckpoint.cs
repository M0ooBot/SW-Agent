using System.Text.Json;
using System.Text.Json.Serialization;
using SwAgent.Core.Paths;

namespace SwAgent.Core.Ipc;

/// <summary>The exact stale mate endpoint measured after a loaded child released read-only.</summary>
public sealed record LoadedChildReleaseCheckpoint(string ChangeId, string PlanHash, string ManifestSha256, string IntentSha256,
    InstanceRef Instance, string Target, WriteFileState TargetDisk, LivePartLoadedParent Parent,
    double ReleasedMetres, double PreviousMetres, int ReleasedStamp, string ReleasedContentSha256, long ParentView)
{
    /// <summary>The worker flushes this only after the first native release and the exact split mate observation.</summary>
    public const string Leaf = "loaded-child-release.json";

    /// <summary>Serializes the exact witnessed release record.</summary>
    public byte[] ToBytes() => JsonSerializer.SerializeToUtf8Bytes(this, LoadedChildReleaseCheckpointJson.Default.LoadedChildReleaseCheckpoint);

    /// <summary>Reads the checkpoint and binds it to an already approved clean-withdrawal request.</summary>
    public static LoadedChildReleaseCheckpoint Parse(byte[] bytes, LivePartWriteRequest approved)
    {
        var proof = JsonSerializer.Deserialize(bytes, LoadedChildReleaseCheckpointJson.Default.LoadedChildReleaseCheckpoint);
        var plan = approved.Plan;
        if (proof is null || plan.LoadedParent is not { } parent || plan.Scope.PriorChangeId is null ||
            plan.Scope.LoadedReleaseHash is not null || !plan.Dirty || plan.RestoreDirty || plan.RestoreMetres is not { } released ||
            proof.ChangeId != approved.ChangeId || proof.PlanHash != approved.PlanHash || proof.Instance != plan.Scope.Instance ||
            !PathIdentity.Comparer.Equals(proof.Target, plan.Scope.Edit.Target) || proof.TargetDisk != plan.Disk ||
            proof.Parent is null || proof.Parent with { Stamp = parent.Stamp } != parent ||
            !LivePartWriteScope.IsHash(proof.ManifestSha256) || !LivePartWriteScope.IsHash(proof.IntentSha256) ||
            !LivePartWriteScope.IsHash(proof.ReleasedContentSha256) || proof.ParentView == 0 ||
            released != proof.ReleasedMetres || plan.LiveMetres != proof.PreviousMetres || proof.ReleasedMetres == proof.PreviousMetres)
            throw new ArgumentException("The native loaded-child release checkpoint differs from its exact approved transition.");
        return proof;
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(LoadedChildReleaseCheckpoint))]
internal sealed partial class LoadedChildReleaseCheckpointJson : JsonSerializerContext;
