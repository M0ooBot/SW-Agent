using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SwAgent.Core.Ipc;

/// <summary>The verified installation receipt and exact script metadata bound to a closed file change.</summary>
public sealed record PackagedFileProvenance(string PackageVersion, string ManifestSha256, string ScriptSha256,
    string Metadata, IReadOnlyList<int> VerifiedMajors)
{
    /// <summary>The reviewed package script identifier accepted by the closed STEP actor.</summary>
    public const string ScriptId = "export-closed-step";

    /// <summary>The separately reviewed script that explicitly sets the STEP AP214 protocol.</summary>
    public const string PreferenceScriptId = "export-closed-step-ap214";

    /// <summary>The reviewed zero-model-target neutral conversion script.</summary>
    public const string ImportPartScriptId = "convert-step-part";

    /// <summary>The reviewed script for one approved native part dimension edit.</summary>
    public const string NativeDimensionScriptId = "set-closed-part-dimension";

    /// <summary>The reviewed dimension edit for a closed native part with a clean linked closure.</summary>
    public const string LinkedDimensionScriptId = "set-linked-part-dimension";

    /// <summary>The reviewed script for one top-level feature rename.</summary>
    public const string RenameScriptId = "rename-closed-part-feature";

    /// <summary>The reviewed script for putting one feature into one new folder.</summary>
    public const string GroupScriptId = "group-closed-part-feature";

    /// <summary>The exact packaged native rename body.</summary>
    public const string RenameSourceCode = ClosedPartEdit.RenameCode + "\n";

    /// <summary>The exact packaged native grouping body.</summary>
    public const string GroupSourceCode = ClosedPartEdit.GroupCode + "\n";

    /// <summary>The exact packaged native dimension body.</summary>
    public const string NativeDimensionSourceCode = ClosedPartEdit.Code + "\n";

    /// <summary>The executable bytes produced for the reviewed body by the package builder.</summary>
    public const string SourceCode = ClosedStepPlan.SupportedCode + "\n";

    /// <summary>The alternate reviewed export body that explicitly scopes the STEP protocol.</summary>
    public const string PreferenceSourceCode = ClosedStepPlan.PreferenceCode + "\n";

    /// <summary>The exact packaged native import body.</summary>
    public const string ImportPartSourceCode = ClosedStepPlan.ImportPartCode + "\n";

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
        if (code is not (SourceCode or PreferenceSourceCode or NativeDimensionSourceCode or RenameSourceCode or GroupSourceCode or ImportPartSourceCode) || string.IsNullOrWhiteSpace(PackageVersion) || !IsDigest(ManifestSha256) ||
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
        var native = IsNativeScript(id);
        if (code != (id switch
            {
                ScriptId => SourceCode,
                PreferenceScriptId => PreferenceSourceCode,
                ImportPartScriptId => ImportPartSourceCode,
                NativeDimensionScriptId or LinkedDimensionScriptId => NativeDimensionSourceCode,
                RenameScriptId => RenameSourceCode,
                GroupScriptId => GroupSourceCode,
                _ => null,
            }) ||
            String(metadata, "effects") != (native ? "modifies-models" : "writes-new-files") ||
            status is not ("unverified" or "partly-verified" or "verified") ||
            metadata.GetValueOrDefault("openTargets").ValueKind != JsonValueKind.False ||
            metadata.GetValueOrDefault("supportsDryRun").ValueKind != JsonValueKind.False ||
            metadata.GetValueOrDefault("irreversible").ValueKind != JsonValueKind.False ||
            metadata.GetValueOrDefault("params") is not { ValueKind: JsonValueKind.Array } declarations ||
            declarations.GetArrayLength() != 3)
            throw Invalid();

        var expected = new Dictionary<string, (string Type, string? Role)>(StringComparer.Ordinal)
        {
            [id == ImportPartScriptId ? "source" : "targets"] =
                id == ImportPartScriptId ? ("file", null) : ("files", "targets"),
        };
        switch (id)
        {
            case NativeDimensionScriptId:
            case LinkedDimensionScriptId:
                expected.Add("dimension", ("string", null));
                expected.Add("metres", ("number", null));
                break;
            case RenameScriptId:
            case GroupScriptId:
                expected.Add("feature", ("string", null));
                expected.Add(id == RenameScriptId ? "newName" : "folder", ("string", null));
                break;
            default:
                expected.Add("output", ("folder", "output"));
                expected.Add("fileName", ("string", null));
                break;
        }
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

    /// <summary>Whether this is a recognized packaged native part edit.</summary>
    public static bool IsNativeScript(string? id) => id is NativeDimensionScriptId or LinkedDimensionScriptId or RenameScriptId or GroupScriptId;

    internal void ValidateArchived()
    {
        string[] supported = [SourceCode, PreferenceSourceCode, NativeDimensionSourceCode, RenameSourceCode, GroupSourceCode, ImportPartSourceCode];
        _ = Validate(supported.FirstOrDefault(MatchesCode));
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
        new("The packaged file write must match the reviewed body, metadata and required parameter roles.");
}
