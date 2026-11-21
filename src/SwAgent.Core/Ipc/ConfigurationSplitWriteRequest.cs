using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SwAgent.Core.Ipc;

/// <summary>The approved standalone master and every vacant output name.</summary>
public sealed record ConfigurationSplitPlan(InstanceRef Instance, ConfigurationSplitInspection Scope,
    WriteFileState Master, WriteFileIdentity OutputParent, IReadOnlyList<ConfigurationSplitOutputs.Row> Outputs,
    PackagedFileProvenance Package,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ConfigurationSplitOpenMaster? OpenMaster = null)
{
    /// <summary>Hashes the exact package and observed scope.</summary>
    public string ComputeHash() => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(this, IpcJsonContext.Default.ConfigurationSplitPlan)));

    internal void Validate()
    {
        if (Instance is not { Pid: > 0, Start: var start } || start == default || Scope is null ||
            Master is not { Length: > 0 } || !ClosedStepPlan.IsIdentity(Master.Identity) || !IsDigest(Master.Sha256) ||
            !ClosedStepPlan.IsIdentity(OutputParent) || Outputs is not { Count: >= 2 } || Outputs.Any(row => row is null))
            throw new ArgumentException("Invalid configuration split scope.");
        _ = ConfigurationSplitInspection.Validate(Scope);
        var expected = ConfigurationSplitOutputs.Plan(Path.GetFileNameWithoutExtension(Scope.Master),
            Scope.NameFormat, Outputs.Select(row => row.Configuration));
        if (!Outputs.SequenceEqual(expected) || Package is null ||
            Package.Code != (Scope.AllowOpenMaster ? ConfigurationSplitInspection.OpenSourceCode : ConfigurationSplitInspection.SourceCode) ||
            string.IsNullOrWhiteSpace(Package.PackageVersion) || !IsDigest(Package.ManifestSha256) ||
            !IsDigest(Package.ScriptSha256) || string.IsNullOrWhiteSpace(Package.Metadata))
            throw new ArgumentException("The approved split does not match the reviewed package and outputs.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(Package.Metadata));
        hash.AppendData(Encoding.UTF8.GetBytes(Package.Code));
        if (!string.Equals(Convert.ToHexString(hash.GetHashAndReset()), Package.ScriptSha256, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The split package digest does not match the executable bytes.");
        using var metadata = JsonDocument.Parse(Package.Metadata);
        var fields = SnippetRequest.Fields(metadata.RootElement, VerifiedScriptRequest.PackageTool);
        if (SnippetRequest.Text(fields.GetValueOrDefault("id"), "id", 128, VerifiedScriptRequest.PackageTool) != ConfigurationSplitInspection.ScriptId ||
            SnippetRequest.Text(fields.GetValueOrDefault("effects"), "effects", 128, VerifiedScriptRequest.PackageTool) != "writes-new-files" ||
            fields.GetValueOrDefault("openTargets").ValueKind != (Scope.AllowOpenMaster ? JsonValueKind.True : JsonValueKind.False) ||
            fields.GetValueOrDefault("irreversible").ValueKind != JsonValueKind.False ||
            fields.GetValueOrDefault("supportsDryRun").ValueKind != JsonValueKind.True)
            throw new ArgumentException("The split package does not declare the approved master profile.");
        if (OpenMaster is { } live && (!Scope.AllowOpenMaster || !IsDigest(live.ContentSha256) ||
            !Guid.TryParseExact(live.Token, "N", out var token) || token == Guid.Empty ||
            live.ActiveConfiguration != "Default" ||
            !Outputs.Select(output => output.Configuration).SequenceEqual(["Default", "Long"])))
            throw new ArgumentException("The open split master does not match the scoped live profile.");
    }

    private static bool IsDigest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
}

/// <summary>The independently captured state of the exact kept-open configuration master.</summary>
public sealed record ConfigurationSplitOpenMaster(string Token, string ContentSha256, string ActiveConfiguration, int Stamp, bool Dirty);

/// <summary>Authorizes one split publication at the durable change boundary.</summary>
public sealed record ConfigurationSplitWriteRequest(string ChangeId, string OwnerSessionId, string Nonce,
    string PlanHash, [property: JsonPropertyName(ConfigurationSplitWriteRequest.ApprovalField)] ConfigurationSplitPlan Plan)
{
    /// <summary>The internal worker tool.</summary>
    public const string Tool = "write_configuration_split";
    /// <summary>Distinguishes this durable approval from the other write plans.</summary>
    public const string ApprovalField = "configurationSplitPlan";

    /// <summary>Serializes the authorized split.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.ConfigurationSplitWriteRequest);

    /// <summary>Validates the credential and full exact split plan.</summary>
    public static ConfigurationSplitWriteRequest Parse(JsonElement payload)
    {
        var fields = SnippetRequest.Fields(payload, Tool);
        var request = payload.Deserialize(IpcJsonContext.Default.ConfigurationSplitWriteRequest);
        if (fields.Count != 5 || request?.Plan is null || !WriteActRequest.IsChangeId(request.ChangeId) ||
            string.IsNullOrWhiteSpace(request.OwnerSessionId) || !Guid.TryParseExact(request.Nonce, "N", out _))
            throw new ArgumentException("Invalid split publication credentials.");
        request.Plan.Validate();
        if (request.PlanHash != request.Plan.ComputeHash())
            throw new ArgumentException("The split publication credentials do not match the plan.");
        return request;
    }
}
