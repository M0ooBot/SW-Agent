using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SwAgent.Core.Ipc;

/// <summary>The verified installation receipt and exact script metadata bound to a closed STEP change.</summary>
public sealed record PackagedExportProvenance(string PackageVersion, string ManifestSha256, string ScriptSha256,
    string Metadata, IReadOnlyList<int> VerifiedMajors)
{
    /// <summary>The reviewed package script identifier accepted by the closed STEP actor.</summary>
    public const string ScriptId = "export-closed-step";

    /// <summary>The separately reviewed script that explicitly sets the STEP AP214 protocol.</summary>
    public const string PreferenceScriptId = "export-closed-step-ap214";

    /// <summary>The executable bytes produced for the reviewed body by the package builder.</summary>
    public const string SourceCode = ClosedStepPlan.SupportedCode + "\n";

    /// <summary>The alternate reviewed export body that explicitly scopes the STEP protocol.</summary>
    public const string PreferenceSourceCode = ClosedStepPlan.PreferenceCode + "\n";

    /// <summary>The script identifier from the exact checked metadata.</summary>
    [JsonIgnore]
    public string Id
    {
        get
        {
            using var document = JsonDocument.Parse(Metadata);
            return document.RootElement.GetProperty("id").GetString()!;
        }
    }

    /// <summary>Checks the executable body, bound file hash and expected package parameter roles.</summary>
    public string Validate(string? code)
    {
        if (code is not (SourceCode or PreferenceSourceCode) || string.IsNullOrWhiteSpace(PackageVersion) || !IsDigest(ManifestSha256) ||
            !IsDigest(ScriptSha256) || string.IsNullOrWhiteSpace(Metadata) ||
            VerifiedMajors is null || VerifiedMajors.Any(major => major <= 0) || VerifiedMajors.Distinct().Count() != VerifiedMajors.Count)
            throw Invalid();

        if (!MatchesCode(code))
            throw Invalid();

        using var document = JsonDocument.Parse(Metadata);
        var metadata = SnippetRequest.Fields(document.RootElement, VerifiedScriptRequest.PackageTool);
        var title = SnippetRequest.Text(metadata.GetValueOrDefault("title"), "title", 4096, VerifiedScriptRequest.PackageTool);
        var status = String(metadata, "status");
        var id = String(metadata, "id");
        if (!(id == ScriptId && code == SourceCode || id == PreferenceScriptId && code == PreferenceSourceCode) ||
            String(metadata, "effects") != "writes-new-files" ||
            status is not ("unverified" or "partly-verified" or "verified") ||
            metadata.GetValueOrDefault("openTargets").ValueKind != JsonValueKind.False ||
            metadata.GetValueOrDefault("supportsDryRun").ValueKind != JsonValueKind.False ||
            metadata.GetValueOrDefault("irreversible").ValueKind != JsonValueKind.False ||
            metadata.GetValueOrDefault("params") is not { ValueKind: JsonValueKind.Array } declarations ||
            declarations.GetArrayLength() != 3)
            throw Invalid();

        var expected = new Dictionary<string, (string Type, string? Role)>(StringComparer.Ordinal)
        {
            ["targets"] = ("files", "targets"),
            ["output"] = ("folder", "output"),
            ["fileName"] = ("string", null),
        };
        foreach (var declaration in declarations.EnumerateArray())
        {
            var parameter = SnippetRequest.Fields(declaration, VerifiedScriptRequest.PackageTool);
            if (String(parameter, "name") is not { } name || !expected.Remove(name, out var role) ||
                String(parameter, "type") != role.Type || String(parameter, "role") != role.Role ||
                (role.Role is null && parameter.ContainsKey("role")) ||
                parameter.GetValueOrDefault("required").ValueKind != JsonValueKind.True || parameter.ContainsKey("default"))
                throw Invalid();
        }
        return title;
    }

    /// <summary>Checks the installation's passing evidence for an attached SolidWorks revision major.</summary>
    public bool IsVerifiedOn(int major)
    {
        using var document = JsonDocument.Parse(Metadata);
        return document.RootElement.GetProperty("status").GetString() == "verified" && VerifiedMajors.Contains(major);
    }

    internal void ValidateArchived()
    {
        _ = Validate(MatchesCode(SourceCode) ? SourceCode : PreferenceSourceCode);
    }

    private bool MatchesCode(string code)
    {
        if (Metadata is null)
            return false;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(Metadata));
        hash.AppendData(Encoding.UTF8.GetBytes(code));
        return Convert.ToHexStringLower(hash.GetHashAndReset()) == ScriptSha256;
    }

    private static string? String(Dictionary<string, JsonElement> fields, string key) =>
        fields.GetValueOrDefault(key) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

    private static bool IsDigest(string value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    private static ArgumentException Invalid() =>
        new("The packaged export must match the reviewed closed STEP body, metadata and required parameter roles.");
}
