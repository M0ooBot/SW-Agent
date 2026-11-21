using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SwAgent.Core.Ipc;

/// <summary>The verified installation receipt and exact script metadata bound to a closed file change.</summary>
public sealed record PackagedFileProvenance(string PackageVersion, string ManifestSha256, string ScriptSha256,
    string Metadata, IReadOnlyList<int> VerifiedMajors,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Code = null)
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

    /// <summary>The exact package operation for upgrading a closed native part.</summary>
    public const string UpgradePartScriptId = UpgradeTargetInspection.ScriptId;

    /// <summary>The reviewed upgrade script body, including its final newline.</summary>
    public const string UpgradePartSourceCode = ClosedPartEdit.UpgradeCode + "\n";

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

    /// <summary>The exact packaged standalone neutral import body.</summary>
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

    /// <summary>Whether the exact reviewed metadata requires an irreversible-change confirmation.</summary>
    [JsonIgnore]
    public bool Irreversible
    {
        get
        {
            using var document = JsonDocument.Parse(Metadata);
            return document.RootElement.GetProperty("irreversible").GetBoolean();
        }
    }

    /// <summary>Whether the reviewed package declares a native closed-part edit.</summary>
    [JsonIgnore]
    public bool ModifiesModels => Id != ImportPartScriptId && ReadDeclaration().Native;

    /// <summary>Omits redundant archived code only when an older worker can reconstruct the same exact grant.</summary>
    public PackagedFileProvenance PreserveHistoricalWire(string code)
    {
        var id = Id;
        if (code != (id switch
            {
                ScriptId => SourceCode,
                PreferenceScriptId => PreferenceSourceCode,
                ImportPartScriptId => ImportPartSourceCode,
                NativeDimensionScriptId or LinkedDimensionScriptId => NativeDimensionSourceCode,
                RenameScriptId => RenameSourceCode,
                GroupScriptId => GroupSourceCode,
                _ => null,
            }) || Irreversible)
            return this;
        if (id == ImportPartScriptId)
            return this with { Code = null };
        var declaration = ReadDeclaration();
        var expected = new WriteScriptRoles("targets", false, declaration.Native ? null : "output",
            id == PreferenceScriptId ? 214 : null);
        if (declaration.Roles != expected || declaration.Parameters.Contains("stepProtocol"))
            return this;
        using var document = JsonDocument.Parse(Metadata);
        return document.RootElement.GetProperty("supportsDryRun").GetBoolean() ? this : this with { Code = null };
    }

    /// <summary>Checks the executable body, bound file hash and expected package parameter roles.</summary>
    public string Validate(string? code)
    {
        if (string.IsNullOrWhiteSpace(code) || code.Length > VerifiedScriptRequest.MaxCodeLength ||
            (Code is not null && code != Code) || string.IsNullOrWhiteSpace(PackageVersion) || !IsDigest(ManifestSha256) ||
            !IsDigest(ScriptSha256) || string.IsNullOrWhiteSpace(Metadata) ||
            VerifiedMajors is null || VerifiedMajors.Any(major => major <= 0) || VerifiedMajors.Distinct().Count() != VerifiedMajors.Count)
            throw Invalid();

        if (!MatchesCode(code) || (Id == UpgradePartScriptId && code is not (UpgradePartSourceCode or OpenPartVersionUpgrade.Code)))
            throw Invalid();

        return Id == ImportPartScriptId ? ReadImportDeclaration(code) : ReadDeclaration().Title;
    }

    internal FileScriptDeclaration ReadDeclaration()
    {
        using var document = JsonDocument.Parse(Metadata);
        var metadata = SnippetRequest.Fields(document.RootElement, VerifiedScriptRequest.PackageTool);
        var title = SnippetRequest.Text(metadata.GetValueOrDefault("title"), "title", 4096, VerifiedScriptRequest.PackageTool);
        var status = String(metadata, "status");
        var id = SnippetRequest.Text(metadata.GetValueOrDefault("id"), "id", 150, VerifiedScriptRequest.PackageTool);
        var effect = String(metadata, "effects");
        var native = effect == "modifies-models";
        var upgrade = id == UpgradePartScriptId;
        var openUpgrade = upgrade && Code == OpenPartVersionUpgrade.Code;
        if (effect is not ("modifies-models" or "writes-new-files") ||
            status is not ("unverified" or "partly-verified" or "verified") ||
            metadata.GetValueOrDefault("openTargets").ValueKind != (openUpgrade ? JsonValueKind.True : JsonValueKind.False) ||
            (openUpgrade && metadata.GetValueOrDefault("supportsDryRun").ValueKind != JsonValueKind.True) ||
            metadata.GetValueOrDefault("supportsDryRun").ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            metadata.GetValueOrDefault("irreversible").ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            metadata.GetValueOrDefault("params") is not { ValueKind: JsonValueKind.Array } declarations ||
            (upgrade ? declarations.GetArrayLength() != 1 || !native || !Irreversible : declarations.GetArrayLength() is < 3 or > 4))
            throw Invalid();

        string? target = null;
        string? output = null;
        var single = false;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var declaration in declarations.EnumerateArray())
        {
            var parameter = SnippetRequest.Fields(declaration, VerifiedScriptRequest.PackageTool);
            if (String(parameter, "name") is not { } name || !WriteScriptRoles.IsName(name) || !names.Add(name) ||
                String(parameter, "type") is not { } type ||
                parameter.GetValueOrDefault("required").ValueKind != JsonValueKind.True || parameter.ContainsKey("default"))
                throw Invalid();
            switch (String(parameter, "role"))
            {
                case "targets" when target is null && type is "file" or "files":
                    target = name;
                    single = type == "file";
                    break;
                case "output" when output is null && type == "folder":
                    output = name;
                    break;
                case null when !parameter.ContainsKey("role"):
                    fields.Add(name, type);
                    break;
                default:
                    throw Invalid();
            }
        }
        if (target is null || (native ? output is not null : output is null))
            throw Invalid();
        if (upgrade && (target != "targets" || single || fields.Count != 0 ||
            metadata.GetValueOrDefault("supportsDryRun").ValueKind != JsonValueKind.True))
            throw Invalid();
        var signature = upgrade ? "upgrade" : native ? NativeSignature(fields) : StepSignature(fields, id);
        var roles = new WriteScriptRoles(target, single, output, signature == "ap214" ? 214 : null);
        roles.Validate(native, batch: false, fields.Keys.ToArray());
        return new(title, native, roles, signature, names);
    }

    private static string NativeSignature(Dictionary<string, string> fields)
    {
        if (fields.Count != 2)
            throw Invalid();
        if (fields.GetValueOrDefault("dimension") == "string" && fields.GetValueOrDefault("metres") == "number")
            return "dimension";
        if (fields.GetValueOrDefault("feature") == "string")
        {
            if (fields.GetValueOrDefault("newName") == "string")
                return ClosedPartFeatureEdit.Rename;
            if (fields.GetValueOrDefault("folder") == "string")
                return ClosedPartFeatureEdit.Group;
        }
        throw Invalid();
    }

    private static string StepSignature(Dictionary<string, string> fields, string id)
    {
        if (fields.GetValueOrDefault("fileName") != "string")
            throw Invalid();
        if ((fields.Count == 2 && fields.GetValueOrDefault("stepProtocol") == "int") ||
            (fields.Count == 1 && id == PreferenceScriptId))
            return "ap214";
        return fields.Count == 1 ? "step" : throw Invalid();
    }

    internal void RequireScope(WriteScriptRoles? roles, ClosedPartEdit? edit, string code)
    {
        var declaration = ReadDeclaration();
        var effective = roles ?? new WriteScriptRoles("targets", false, edit is null ? "output" : null,
            code.Trim() == ClosedStepPlan.PreferenceCode ? 214 : null);
        if (effective != declaration.Roles || declaration.Native != (edit is not null) ||
            (edit is not null && declaration.Signature != (edit.UpgradeVersion ? "upgrade" : edit.Feature?.Operation ?? "dimension")))
            throw Invalid();
    }

    internal sealed record FileScriptDeclaration(string Title, bool Native, WriteScriptRoles Roles,
        string Signature, IReadOnlySet<string> Parameters);

    private string ReadImportDeclaration(string code)
    {
        if (code != ImportPartSourceCode)
            throw Invalid();
        using var document = JsonDocument.Parse(Metadata);
        var metadata = SnippetRequest.Fields(document.RootElement, VerifiedScriptRequest.PackageTool);
        if (String(metadata, "effects") != "writes-new-files" ||
            String(metadata, "status") is not ("unverified" or "partly-verified" or "verified") ||
            metadata.GetValueOrDefault("openTargets").ValueKind != JsonValueKind.False ||
            metadata.GetValueOrDefault("supportsDryRun").ValueKind != JsonValueKind.False ||
            metadata.GetValueOrDefault("irreversible").ValueKind != JsonValueKind.False ||
            metadata.GetValueOrDefault("params") is not { ValueKind: JsonValueKind.Array } parameters ||
            parameters.GetArrayLength() != 3)
            throw Invalid();
        var expected = new Dictionary<string, (string Type, string? Role)>(StringComparer.Ordinal)
        {
            ["source"] = ("file", null),
            ["output"] = ("folder", "output"),
            ["fileName"] = ("string", null),
        };
        foreach (var row in parameters.EnumerateArray())
        {
            var field = SnippetRequest.Fields(row, VerifiedScriptRequest.PackageTool);
            if (String(field, "name") is not { } name || !expected.Remove(name, out var shape) ||
                String(field, "type") != shape.Type || String(field, "role") != shape.Role ||
                (shape.Role is null && field.ContainsKey("role")) ||
                field.GetValueOrDefault("required").ValueKind != JsonValueKind.True || field.ContainsKey("default"))
                throw Invalid();
        }
        return SnippetRequest.Text(metadata.GetValueOrDefault("title"), "title", 4096, VerifiedScriptRequest.PackageTool);
    }

    /// <summary>Checks the installation's passing evidence for an attached SolidWorks revision major.</summary>
    public bool IsVerifiedOn(int major)
    {
        using var document = JsonDocument.Parse(Metadata);
        return document.RootElement.GetProperty("status").GetString() == "verified" && VerifiedMajors.Contains(major);
    }

    /// <summary>Whether this is a recognized packaged native part edit.</summary>
    public static bool IsNativeScript(string? id) => id is NativeDimensionScriptId or LinkedDimensionScriptId or RenameScriptId or GroupScriptId or UpgradePartScriptId;

    internal void ValidateArchived()
    {
        string[] supported = [SourceCode, PreferenceSourceCode, NativeDimensionSourceCode, RenameSourceCode, GroupSourceCode,
            ImportPartSourceCode, UpgradePartSourceCode, OpenPartVersionUpgrade.Code];
        _ = Validate(Code ?? supported.FirstOrDefault(MatchesCode));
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
