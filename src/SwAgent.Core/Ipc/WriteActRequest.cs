using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using SwAgent.Core.Jobs;

namespace SwAgent.Core.Ipc;

/// <summary>Volume and file ID evidence approved for a write path.</summary>
public sealed record WriteFileIdentity(ulong Volume, ulong Low, ulong High);

/// <summary>The approved identity and content of a file that already exists.</summary>
public sealed record WriteFileState(WriteFileIdentity Identity, long Length, string Sha256);

/// <summary>The approved scope and code of one guarded file write.</summary>
public sealed record ClosedStepPlan(InstanceRef Instance, string Code, string Source,
    WriteFileState SourceState, string OutputFolder, WriteFileIdentity OutputIdentity, string FileName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] WriteFileState? ExistingOutput, string Configuration,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<WriteOutputEntry>? OutputTree = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PackagedFileProvenance? Package = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ClosedPartEdit? NativeEdit = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ClosedStepInputs>? NativeBatch = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WriteNativeClosure? NativeClosure = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WriteScriptRoles? ScriptRoles = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LiveSourceToken = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NativePartVersion? Version = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ServiceOpenStepProvenance? ServiceOpenStep = null)
{
    /// <summary>The only snippet body accepted by this first file executor. It is compiled and invoked as C#.</summary>
    public const string SupportedCode = """Kit.Docs.Export(ctx.Params.GetFiles("targets")[0], Path.Combine(ctx.Params.GetFolder("output"), ctx.Params.GetString("fileName")));""";

    /// <summary>Reviewed AP214 export body using the journal-backed preference scope.</summary>
    public const string PreferenceCode =
        """Kit.Prefs.With(swUserPreferenceIntegerValue_e.swStepAP, 214, () => { """ + SupportedCode + " });";

    /// <summary>The separately reviewed package body for a standalone STEP-to-native conversion.</summary>
    public const string ImportPartCode =
        """Kit.Docs.ImportStepPart(ctx.Params.GetFile("source"), Path.Combine(ctx.Params.GetFolder("output"), ctx.Params.GetString("fileName")));""";

    /// <summary>Whether this exact package body creates a native part from a neutral source.</summary>
    [JsonIgnore]
    public bool ImportsPart => Code == PackagedFileProvenance.ImportPartSourceCode;

    /// <summary>The approved STEP protocol, including historical AP214 plans.</summary>
    [JsonIgnore]
    public int? StepProtocol => ScriptRoles is { } roles ? roles.StepProtocol : Code.Trim() == PreferenceCode ? 214 : null;

    /// <summary>Hashes the exact approved plan, including the original code and resolved argument paths.</summary>
    public string ComputeHash() => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(this, IpcJsonContext.Default.ClosedStepPlan)));

    internal void Validate()
    {
        if (Instance is not { Pid: > 0, Start: var start } || start == default ||
            string.IsNullOrWhiteSpace(Code) || Code.Length > VerifiedScriptRequest.MaxCodeLength ||
            string.IsNullOrWhiteSpace(Source) || string.IsNullOrWhiteSpace(OutputFolder) ||
            !Path.IsPathFullyQualified(Source) || !Path.IsPathFullyQualified(OutputFolder) ||
            (ImportsPart ? !IsStepLeaf(Path.GetFileName(Source)) :
                !string.Equals(Path.GetExtension(Source), ".sldprt", StringComparison.OrdinalIgnoreCase)) ||
            !string.Equals(Configuration, "Default", StringComparison.Ordinal) ||
            !IsIdentity(OutputIdentity) || !IsFingerprint(SourceState) ||
            (ExistingOutput is not null && !IsFingerprint(ExistingOutput)))
            throw new ArgumentException("The approved closed STEP scope or code is unsupported.");
        if (LiveSourceToken is { } liveToken &&
            (!IsLiveSourceToken(liveToken) || Code.Trim() != SupportedCode || Package is not null || ScriptRoles is not null ||
                NativeEdit is not null || NativeBatch is not null || NativeClosure is not null || OutputTree is null))
            throw new ArgumentException("Only the guarded built-in STEP export supports an approved open source.");
        if (ServiceOpenStep is { } service)
        {
            service.Validate();
            if (LiveSourceToken is null || Code != SupportedCode)
                throw new ArgumentException("Service provenance requires the fixed open STEP plan.");
        }
        if (NativeEdit?.UpgradeVersion == true
            ? Version is not { Saved: > 0 } version || version.Saved >= version.Latest || NativeBatch is not null || NativeClosure is not null ||
                Package?.Id != PackagedFileProvenance.UpgradePartScriptId ||
                Code is not (PackagedFileProvenance.UpgradePartSourceCode or OpenPartVersionUpgrade.Code)
            : Version is not null)
            throw new ArgumentException("The file-version details must bind the exact reviewed closed upgrade.");
        ScriptRoles?.Validate(NativeEdit is not null, NativeBatch is not null, "dimension", "metres",
            "feature", "newName", "folder", "fileName", "stepProtocol");
        if (NativeEdit is not null)
        {
            NativeEdit.Validate();
            if ((ScriptRoles is null && Code.Trim() != (NativeBatch is null ? NativeEdit.SupportedCode : ClosedPartEdit.BatchCode)) ||
                OutputTree is not null || !IsPartLeaf(FileName) || SourceState != ExistingOutput ||
                !string.Equals(Source, Path.Combine(OutputFolder, FileName), StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("The native model edit must replace its exact approved closed part.");
            if (NativeBatch is not null)
                ValidateNativeBatch();
            if (NativeClosure is not null)
            {
                if (NativeBatch is not null || NativeEdit.Feature is not null)
                    throw new ArgumentException("The native dependency closure is supported only for an individual closed dimension edit.");
                NativeClosure.Validate(Source, SourceState, OutputIdentity.Volume);
            }
            if (Package is { } nativePackage)
            {
                nativePackage.Validate(Code);
                nativePackage.RequireScope(ScriptRoles, NativeEdit, Code);
                if ((nativePackage.Id == PackagedFileProvenance.LinkedDimensionScriptId) != (NativeClosure is not null))
                    throw new ArgumentException("The native dependency closure differs from the reviewed package profile.");
            }
            return;
        }
        if (ImportsPart)
        {
            if (NativeBatch is not null || NativeClosure is not null || ScriptRoles is not null || Package is null ||
                Package.Id != PackagedFileProvenance.ImportPartScriptId || ExistingOutput is not null ||
                OutputTree is null || !IsPartLeaf(FileName))
                throw new ArgumentException("A STEP import must create one new native part under its inventoried output folder.");
            WriteOutputTree.RequireSelected(OutputTree, OutputIdentity, FileName, ExistingOutput);
            Package.Validate(Code);
            return;
        }
        if (NativeBatch is not null || NativeClosure is not null || !IsStepLeaf(FileName) ||
            (ScriptRoles is null && Code.Trim() is not (SupportedCode or PreferenceCode)))
            throw new ArgumentException("The approved closed STEP scope or code is unsupported.");
        if (OutputTree is not null)
            WriteOutputTree.RequireSelected(OutputTree, OutputIdentity, FileName, ExistingOutput);
        if (Package is { } exportPackage)
        {
            exportPackage.Validate(Code);
            exportPackage.RequireScope(ScriptRoles, edit: null, Code);
        }
    }

    private void ValidateNativeBatch()
    {
        if (NativeBatch is not { Count: >= 2 } items || Package is not null || NativeEdit?.Feature is not null ||
            items[0] != new ClosedStepInputs(Source, SourceState, OutputFolder, OutputIdentity, FileName, ExistingOutput, null) ||
            items.Any(item => item is null || string.IsNullOrWhiteSpace(item.Source) || string.IsNullOrWhiteSpace(item.OutputFolder) ||
                !Path.IsPathFullyQualified(item.OutputFolder) || !IsIdentity(item.OutputIdentity) ||
                item.OutputIdentity.Volume != OutputIdentity.Volume || !IsPartLeaf(item.FileName) ||
                !IsFingerprint(item.SourceState) || item.SourceState.Identity.Volume != OutputIdentity.Volume ||
                item.OutputTree is not null || item.NativeClosure is not null || item.LiveSourceToken is not null || item.ServiceOpenStep is not null ||
                item.ExistingOutput != item.SourceState ||
                !string.Equals(item.Source, Path.Combine(item.OutputFolder, item.FileName), StringComparison.OrdinalIgnoreCase)) ||
            items.Select(item => item.Source).Distinct(StringComparer.OrdinalIgnoreCase).Count() != items.Count ||
            items.Select(item => item.SourceState.Identity).Distinct().Count() != items.Count)
            throw new ArgumentException("The native batch must bind distinct independent closed parts on the private backup volume.");
    }

    /// <summary>Checks whether a file name alone denotes a STEP output.</summary>
    public static bool IsStepLeaf(string? value) => IsSafeLeaf(value) &&
        (value!.EndsWith(".step", StringComparison.OrdinalIgnoreCase) || value.EndsWith(".stp", StringComparison.OrdinalIgnoreCase));

    /// <summary>Checks whether a file name alone denotes a native part.</summary>
    public static bool IsPartLeaf(string? value) => IsSafeLeaf(value) && value!.EndsWith(".sldprt", StringComparison.OrdinalIgnoreCase);

    /// <summary>Checks whether a file name alone denotes a native assembly.</summary>
    public static bool IsAssemblyLeaf(string? value) => IsSafeLeaf(value) && value!.EndsWith(".sldasm", StringComparison.OrdinalIgnoreCase);

    private static bool IsSafeLeaf(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 255 ||
            value.IndexOfAny(['\\', '/', ':', '<', '>', '"', '|', '?', '*']) >= 0 ||
            value.Any(char.IsControl) || !value.Contains('.'))
            return false;
        var prefix = value[..value.IndexOf('.')].TrimEnd(' ').ToUpperInvariant();
        if (prefix.Length == 0 || prefix is "CON" or "NUL" or "PRN" or "AUX" or "CLOCK$" or "CONIN$" or "CONOUT$")
            return false;
        return !(prefix.Length == 4 && (prefix.StartsWith("COM", StringComparison.Ordinal) ||
            prefix.StartsWith("LPT", StringComparison.Ordinal)) &&
            (char.IsAsciiDigit(prefix[3]) || prefix[3] is '¹' or '²' or '³'));
    }

    private static bool IsLiveSourceToken(string token) =>
        token.Length == 64 && token.All(character => char.IsAsciiDigit(character) || character is >= 'a' and <= 'f');

    internal static bool IsIdentity(WriteFileIdentity? id) => id is not null && (id.Low != 0 || id.High != 0);

    internal static bool IsFingerprint(WriteFileState? state) =>
        state is { Length: >= 0, Sha256: { Length: 64 } digest } && IsIdentity(state.Identity) && digest.All(char.IsAsciiHexDigit);
}

/// <summary>Immutable bridge-to-worker scope and handshake credentials for a confirmed write.</summary>
public sealed record WriteActRequest(string ChangeId, string OwnerSessionId, string Nonce,
    string PlanHash, ClosedStepPlan Plan)
{
    /// <summary>Internal worker tool name, absent from public discovery.</summary>
    public const string Tool = "write_act";

    /// <summary>Writes the private worker payload.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.WriteActRequest);

    /// <summary>Validates the closed STEP plan and binds the exact approved hash.</summary>
    public static WriteActRequest Parse(JsonElement payload)
    {
        var fields = SnippetRequest.Fields(payload, Tool);
        if (fields.Count != 5)
            throw new ArgumentException("Unexpected confirmed write fields.");
        var request = payload.Deserialize(IpcJsonContext.Default.WriteActRequest);
        if (request?.Plan is null || !IsChangeId(request.ChangeId) ||
            string.IsNullOrWhiteSpace(request.OwnerSessionId) || !Guid.TryParseExact(request.Nonce, "N", out _) ||
            !string.Equals(request.PlanHash, request.Plan.ComputeHash(), StringComparison.Ordinal))
            throw new ArgumentException("The confirmed write credentials do not match their plan.");
        request.Plan.Validate();
        if (request.Plan.ServiceOpenStep is { } service && !service.Matches(request.ChangeId, request.OwnerSessionId))
            throw new ArgumentException("The confirmed service STEP plan belongs to a different service job.");
        return request;
    }

    internal static bool IsChangeId(string? id) =>
        id?.StartsWith("c_", StringComparison.Ordinal) == true && JobId.TryParse("j_" + id[2..], out _);
}
