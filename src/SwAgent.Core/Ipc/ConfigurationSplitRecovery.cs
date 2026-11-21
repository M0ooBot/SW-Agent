using System.Text.Json;
using System.Text.Json.Serialization;

namespace SwAgent.Core.Ipc;

/// <summary>Locator for replaying the exact interrupted split intent after a worker stop.</summary>
public sealed record ConfigurationSplitRecovery(string ChangeId, string PlanHash, InstanceRef Instance,
    string OutputFolder, WriteFileIdentity OutputParent,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] WriteFileIdentity? KnownOutput,
    IReadOnlyList<string> Leaves, IReadOnlyList<ConfigurationSplitRestoreItem>? OriginalRestore = null)
{
    /// <summary>The internal recovery tool.</summary>
    public const string Tool = "recover_configuration_split";

    /// <summary>Read-only inspection of complete publications that did not receive a final receipt.</summary>
    public const string InspectCompletedTool = "inspect_completed_configuration_split";

    /// <summary>Serializes a recovery locator derived from durable approval.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.ConfigurationSplitRecovery);

    /// <summary>Validates the authorized interrupted directory and exact leaves.</summary>
    public static ConfigurationSplitRecovery Parse(JsonElement payload)
    {
        var request = payload.Deserialize(IpcJsonContext.Default.ConfigurationSplitRecovery);
        if (request is null || !WriteActRequest.IsChangeId(request.ChangeId) || request.PlanHash is not { Length: 64 } ||
            !request.PlanHash.All(char.IsAsciiHexDigit) || request.Instance is not { Pid: > 0, Start: var start } || start == default ||
            string.IsNullOrWhiteSpace(request.OutputFolder) || !Path.IsPathFullyQualified(request.OutputFolder) ||
            !ClosedStepPlan.IsIdentity(request.OutputParent) ||
            request.KnownOutput is { } known && !ClosedStepPlan.IsIdentity(known) ||
            request.Leaves is not { Count: >= 2 and <= 64 } || request.Leaves.Any(leaf => !ClosedStepPlan.IsPartLeaf(leaf)) ||
            request.Leaves.Distinct(StringComparer.OrdinalIgnoreCase).Count() != request.Leaves.Count ||
            (request.OriginalRestore is null) != (request.KnownOutput is null) ||
            request.OriginalRestore is { } earlier &&
                (earlier.Any(item => item is null || (item.Current is null) == (item.Archive is null) ||
                    !ClosedStepPlan.IsFingerprint(item.Current ?? item.Archive)) ||
                 !earlier.Select(item => item.Leaf).SequenceEqual(request.Leaves)))
            throw new ArgumentException("Invalid interrupted configuration split scope.");
        return request;
    }
}
