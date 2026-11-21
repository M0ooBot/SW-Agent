using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SwAgent.Core.Ipc;

/// <summary>The prior receipt's exact path and before/after native file evidence.</summary>
public sealed record ConfigurationSplitRestoreItem(string Leaf,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] WriteFileState? Current,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] WriteFileState? Archive);

/// <summary>Closed native files and retained inverse bytes from the previous approved split change.</summary>
public sealed record ConfigurationSplitRestoreScope(InstanceRef Instance, string PriorChangeId, string PriorPlanHash,
    string OutputFolder, WriteFileIdentity OutputIdentity, WriteFileIdentity OutputParent, IReadOnlyList<ConfigurationSplitRestoreItem> Items)
{
    /// <summary>The internal read-only restore inspection.</summary>
    public const string Tool = "inspect_configuration_split_restore";

    /// <summary>Authorizes only one exact scope observed and confirmed by the durable gate.</summary>
    public string ComputeHash() => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(this, IpcJsonContext.Default.ConfigurationSplitRestoreScope)));

    /// <summary>Serializes the restore scope.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.ConfigurationSplitRestoreScope);

    /// <summary>Validates the exact prior output receipt.</summary>
    public static ConfigurationSplitRestoreScope Parse(JsonElement payload)
    {
        var scope = payload.Deserialize(IpcJsonContext.Default.ConfigurationSplitRestoreScope)
            ?? throw new ArgumentException("Missing configuration split restore scope.");
        scope.Validate();
        return scope;
    }

    internal void Validate()
    {
        if (Instance is not { Pid: > 0, Start: var start } || start == default || !WriteActRequest.IsChangeId(PriorChangeId) ||
            PriorPlanHash is not { Length: 64 } || !PriorPlanHash.All(char.IsAsciiHexDigit) ||
            string.IsNullOrWhiteSpace(OutputFolder) || !Path.IsPathFullyQualified(OutputFolder) ||
            !ClosedStepPlan.IsIdentity(OutputIdentity) || !ClosedStepPlan.IsIdentity(OutputParent) || Items is not { Count: >= 2 and <= 64 } ||
            Items.Any(item => item is null || !ClosedStepPlan.IsPartLeaf(item.Leaf) ||
                (item.Current is null) == (item.Archive is null) || !ClosedStepPlan.IsFingerprint(item.Current ?? item.Archive)) ||
            Items.Select(item => item.Leaf).Distinct(StringComparer.OrdinalIgnoreCase).Count() != Items.Count ||
            Items.Any(item => (item.Current is null) != (Items[0].Current is null)))
            throw new ArgumentException("Invalid configuration split restore scope.");
    }
}

/// <summary>Credentials for one confirmed inverse of a published configuration set or its restoration.</summary>
public sealed record ConfigurationSplitRestoreRequest(string ChangeId, string OwnerSessionId, string Nonce,
    string PlanHash, [property: JsonPropertyName(ConfigurationSplitRestoreRequest.ApprovalField)] ConfigurationSplitRestoreScope Plan)
{
    /// <summary>The internal restore executor.</summary>
    public const string Tool = "write_configuration_split_restore";
    /// <summary>Distinguishes this durable approval from the other restore plans.</summary>
    public const string ApprovalField = "configurationSplitRestorePlan";

    /// <summary>Serializes the confirmed restore.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.ConfigurationSplitRestoreRequest);

    /// <summary>Validates the exact approved restore and its credentials.</summary>
    public static ConfigurationSplitRestoreRequest Parse(JsonElement payload)
    {
        var fields = SnippetRequest.Fields(payload, Tool);
        var request = payload.Deserialize(IpcJsonContext.Default.ConfigurationSplitRestoreRequest);
        if (fields.Count != 5 || request?.Plan is null || !WriteActRequest.IsChangeId(request.ChangeId) ||
            string.IsNullOrWhiteSpace(request.OwnerSessionId) || !Guid.TryParseExact(request.Nonce, "N", out _) ||
            request.ChangeId == request.Plan.PriorChangeId)
            throw new ArgumentException("Invalid split restore credentials.");
        request.Plan.Validate();
        if (request.PlanHash != request.Plan.ComputeHash())
            throw new ArgumentException("The split restore credentials do not match the plan.");
        return request;
    }
}
