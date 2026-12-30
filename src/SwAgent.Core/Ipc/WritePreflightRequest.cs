using System.Text.Json;
using System.Text.Json.Serialization;
using SwAgent.Core.Paths;

namespace SwAgent.Core.Ipc;

/// <summary>Inspection scope of an export snippet. Its code stays in the bridge's durable record.</summary>
public sealed record WritePreflightRequest(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] InstanceRef? Instance, IReadOnlyList<string> Targets, string OutputFolder, string? StepFileName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ClosedPartEdit? NativeEdit = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool NativeBatch = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NeutralSource = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WriteScriptRoles? ScriptRoles = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ClosedTargetsOnly = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool AllowLiveSource = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ServiceOpenStepProvenance? ServiceOpenStep = null)
{
    /// <summary>Whether this scope has the single saved-part STEP profile available to the closed or open actor.</summary>
    [JsonIgnore]
    public bool SupportsLiveSource => Targets.Count == 1 && Path.IsPathFullyQualified(Targets[0]) &&
        ClosedStepPlan.IsPartLeaf(Path.GetFileName(Targets[0])) && Path.IsPathFullyQualified(OutputFolder) &&
        ClosedStepPlan.IsStepLeaf(StepFileName) && NativeEdit is null && !NativeBatch && NeutralSource is null &&
        ScriptRoles is null && !ClosedTargetsOnly;

    /// <summary>Internal worker tool. It is never listed as an MCP tool.</summary>
    public const string Tool = "write_preflight";

    /// <summary>Parse the supported write effect at the installed snippet boundary.</summary>
    public static WritePreflightRequest FromSnippet(JsonElement payload, CallerInfo caller)
    {
        var fields = SnippetRequest.Fields(payload);
        var code = SnippetRequest.Text(fields.GetValueOrDefault("code"), "code", VerifiedScriptRequest.MaxCodeLength);
        _ = SnippetRequest.Text(fields.GetValueOrDefault("purpose"), "purpose", 4096);
        var effect = SnippetRequest.Text(fields.GetValueOrDefault("effects"), "effects", 32);
        if (effect is not ("writes-new-files" or "modifies-models"))
            throw Invalid("Expected a supported file write effect.");
        var targets = fields.GetValueOrDefault("targets");
        var native = effect == "modifies-models";
        if (targets.ValueKind != JsonValueKind.Array || (native && targets.GetArrayLength() == 0) ||
            (!native && targets.GetArrayLength() > 1))
            throw Invalid("Supply saved part targets. This export profile accepts at most one target.");
        var paths = targets.EnumerateArray()
            .Select(item => AsWindows(SnippetRequest.Text(item, "target", 32_767), caller, "target"))
            .ToArray();
        if (paths.Any(path => !string.Equals(Path.GetExtension(path), ".sldprt", StringComparison.OrdinalIgnoreCase)))
            throw Invalid("This export preflight accepts a saved SolidWorks part target.");

        if (fields.TryGetValue("newDocument", out var creation) && creation.ValueKind != JsonValueKind.Null)
            throw Invalid("A file export cannot create a visible SolidWorks document.");
        var parameters = SnippetRequest.ParseParameters(fields.GetValueOrDefault("params"));
        if (native)
        {
            if (paths.Distinct(PathIdentity.Comparer).Count() != paths.Length ||
                fields.GetValueOrDefault("outputFolder").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                throw Invalid("The closed native edit requires distinct part paths and no separate output folder.");
            var edit = ReadNativeEdit(parameters, SnippetRequest.Tool);
            edit.Validate();
            var batch = paths.Length > 1;
            if (batch && edit.Feature is not null)
                throw Invalid("Feature rename and grouping require exactly one part.");
            var part = paths[0];
            return new(null, paths, Path.GetDirectoryName(part)!, Path.GetFileName(part), edit, batch,
                ScriptRoles: code.Trim() == (batch ? ClosedPartEdit.BatchCode : edit.SupportedCode) && edit.Feature is null
                    ? null : new("targets", false, null));
        }
        var output = SnippetRequest.Text(fields.GetValueOrDefault("outputFolder"), "outputFolder", 32_767);
        if (paths.Length == 0 && code.Trim() is not (ClosedStepPlan.SupportedCode or ClosedStepPlan.PreferenceCode))
            return new(null, [], AsWindows(output, caller, "outputFolder"));
        var leaf = ReadStepFileName(parameters, SnippetRequest.Tool);
        var protocol = ReadStepProtocol(parameters, code, SnippetRequest.Tool);
        return new(null, paths, AsWindows(output, caller, "outputFolder"), leaf,
            ScriptRoles: !parameters.ContainsKey("stepProtocol") && code.Trim() is ClosedStepPlan.SupportedCode or ClosedStepPlan.PreferenceCode
                ? null : new("targets", false, "output", protocol));
    }

    /// <summary>Binds the exact parameter roles and scoped operations of a reviewed packaged file script.</summary>
    public static WritePreflightRequest FromPackage(PackagedFileProvenance package, JsonElement parameters, CallerInfo caller)
    {
        const string tool = VerifiedScriptRequest.PackageTool;
        var fields = SnippetRequest.Fields(parameters, tool);
        if (package.Id == PackagedFileProvenance.ImportPartScriptId)
        {
            var input = AsWindows(SnippetRequest.Text(fields.GetValueOrDefault("source"), "source", 32_767, tool), caller, "source");
            var output = AsWindows(SnippetRequest.Text(fields.GetValueOrDefault("output"), "output", 32_767, tool), caller, "output");
            var leaf = SnippetRequest.Text(fields.GetValueOrDefault("fileName"), "fileName", 255, tool);
            if (fields.Count != 3 || !ClosedStepPlan.IsPartLeaf(leaf) || !ClosedStepPlan.IsStepLeaf(Path.GetFileName(input)))
                throw new ArgumentException($"{tool}: convert-step-part requires a STEP source, an output folder and a new native part filename.");
            return new(null, [], output, leaf, NeutralSource: input);
        }
        var declaration = package.ReadDeclaration();
        var roles = declaration.Roles;
        var wireRoles = package.Code is null ? null : roles;
        if (!declaration.Parameters.SetEquals(fields.Keys) || !fields.Remove(roles.Targets, out var targets))
            throw new ArgumentException($"{tool}: Supply exactly the declared scoped file parameters.");
        if (declaration.Signature == "upgrade" && (targets.ValueKind != JsonValueKind.Array || targets.GetArrayLength() != 1))
            throw new ArgumentException(package.Code == OpenPartVersionUpgrade.Code
                ? $"{tool}: The reviewed upgrade candidate requires exactly one standalone part."
                : $"{tool}: The reviewed upgrade candidate requires exactly one closed standalone part.");
        var targetValue = roles.SingleTarget ? targets :
            targets.ValueKind == JsonValueKind.Array && targets.GetArrayLength() == 1 ? targets[0] : default;
        var target = AsWindows(SnippetRequest.Text(targetValue, roles.Targets, 32_767, tool), caller, roles.Targets);
        if (!ClosedStepPlan.IsPartLeaf(Path.GetFileName(target)))
            throw new ArgumentException($"{tool}: The declared target must be one saved SolidWorks part.");
        if (roles.Output is { } outputRole)
        {
            var output = AsWindows(SnippetRequest.Text(fields[outputRole], outputRole, 32_767, tool), caller, outputRole);
            fields.Remove(outputRole);
            var scalar = SnippetRequest.BindParameterFields(fields);
            var leaf = ReadStepFileName(scalar, tool);
            if (scalar.ContainsKey("stepProtocol"))
                _ = ReadStepProtocol(scalar, string.Empty, tool);
            return new(null, [target], output, leaf, ScriptRoles: wireRoles);
        }
        var edit = declaration.Signature == "upgrade" ? new ClosedPartEdit(UpgradeVersion: true) :
            ReadNativeEdit(SnippetRequest.BindParameterFields(fields), tool);
        edit.Validate();
        return new(null, [target], Path.GetDirectoryName(target)!, Path.GetFileName(target), edit, ScriptRoles: wireRoles);
    }

    /// <summary>Send only the inspection scope to the worker.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.WritePreflightRequest);

    /// <summary>Read and validate the internal worker request.</summary>
    public static WritePreflightRequest Parse(JsonElement payload)
    {
        var fields = SnippetRequest.Fields(payload, Tool);
        if (fields.Keys.Any(field => field is not ("instance" or "targets" or "outputFolder" or "stepFileName" or "nativeEdit" or
            "nativeBatch" or "neutralSource" or "scriptRoles" or "closedTargetsOnly" or "allowLiveSource" or "serviceOpenStep")) ||
            !fields.ContainsKey("instance") || !fields.ContainsKey("targets") || !fields.ContainsKey("outputFolder"))
            throw new ArgumentException("Expected only the bound instance, targets and output folder.");
        var request = payload.Deserialize(IpcJsonContext.Default.WritePreflightRequest);
        if (request is null || request.Instance is not { Pid: > 0, Start: var start } || start == default ||
            request.Targets is null || string.IsNullOrWhiteSpace(request.OutputFolder) ||
            (request.NativeBatch ? request.Targets.Count < 2 || request.NativeEdit is not { Feature: null } : request.Targets.Count > 1))
            throw new ArgumentException("The bound export preflight scope is invalid.");
        if (request.AllowLiveSource && !request.SupportsLiveSource)
            throw new ArgumentException("The bound open STEP source preflight scope is invalid.");
        if (request.ServiceOpenStep is { } service)
        {
            service.Validate();
            if (!request.AllowLiveSource)
                throw new ArgumentException("Service provenance requires the fixed open STEP preflight.");
        }
        if (request.NeutralSource is { } source)
        {
            if (request.Targets.Count != 0 || request.NativeEdit is not null || request.NativeBatch || request.ScriptRoles is not null ||
                !Path.IsPathFullyQualified(source) || !ClosedStepPlan.IsStepLeaf(Path.GetFileName(source)) ||
                (request.StepFileName is not null && !ClosedStepPlan.IsPartLeaf(request.StepFileName)))
                throw new ArgumentException("The bound neutral import scope is invalid.");
            return request;
        }
        if (request.NativeEdit is { } edit)
        {
            edit.Validate();
            if (request.Targets.Count == 0 || edit.UpgradeVersion && request.NativeBatch || !ClosedStepPlan.IsPartLeaf(request.StepFileName) ||
                !PathIdentity.Comparer.Equals(request.Targets[0], Path.Combine(request.OutputFolder, request.StepFileName!)) ||
                (request.NativeBatch && (request.Targets.Any(path => !Path.IsPathFullyQualified(path) ||
                    !ClosedStepPlan.IsPartLeaf(Path.GetFileName(path))) ||
                    request.Targets.Distinct(PathIdentity.Comparer).Count() != request.Targets.Count)))
                throw new ArgumentException("The bound native preflight scope is invalid.");
        }
        else if (request.StepFileName is { } leaf && (request.Targets.Count != 1 || !ClosedStepPlan.IsStepLeaf(leaf)))
            throw new ArgumentException("The bound export preflight scope is invalid.");
        request.ScriptRoles?.Validate(request.NativeEdit is not null, request.NativeBatch, "dimension", "metres",
            "feature", "newName", "folder", "fileName", "stepProtocol");
        return request;
    }

    private static ClosedPartEdit ReadNativeEdit(IReadOnlyDictionary<string, object?> parameters, string tool)
    {
        if (parameters.Count == 2 && parameters.TryGetValue("dimension", out var name) && name is string dimension &&
            parameters.TryGetValue("metres", out var rawMetres) && rawMetres is double or int)
            return new(dimension, Convert.ToDouble(rawMetres, System.Globalization.CultureInfo.InvariantCulture));
        if (parameters.Count == 2 && parameters.TryGetValue("feature", out var rawFeature) && rawFeature is string feature)
        {
            if (parameters.TryGetValue("newName", out var rawName) && rawName is string newName)
                return new(Feature: new(ClosedPartFeatureEdit.Rename, feature, newName));
            if (parameters.TryGetValue("folder", out var rawFolder) && rawFolder is string folder)
                return new(Feature: new(ClosedPartFeatureEdit.Group, feature, folder));
        }
        throw new ArgumentException($"{tool}: A native edit needs dimension and metres, feature and newName, or feature and folder.");
    }

    private static string ReadStepFileName(IReadOnlyDictionary<string, object?> parameters, string tool)
    {
        if (parameters.Count != (parameters.ContainsKey("stepProtocol") ? 2 : 1) ||
            !parameters.TryGetValue("fileName", out var raw) || raw is not string leaf || !ClosedStepPlan.IsStepLeaf(leaf))
            throw new ArgumentException($"{tool}: The closed STEP export requires params.fileName set to a single STEP filename.");
        return leaf;
    }

    private static int? ReadStepProtocol(IReadOnlyDictionary<string, object?> parameters, string code, string tool)
    {
        if (!parameters.TryGetValue("stepProtocol", out var protocol))
            return code.Trim() == ClosedStepPlan.PreferenceCode ? 214 : null;
        return protocol is 214 ? 214 : throw new ArgumentException($"{tool}: The supported explicit STEP protocol is 214.");
    }

    private static string AsWindows(string path, CallerInfo caller, string field)
    {
        if (PathTranslator.TryToWindows(path, caller, out var windows, out var reason) && windows is not null)
            return windows;
        throw Invalid($"Invalid {field}: {SnippetWireLimits.Clip(reason, 512)}");
    }

    private static ArgumentException Invalid(string message) => new($"{SnippetRequest.Tool}: {message}");
}
