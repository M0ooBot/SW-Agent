using System.Text.Json;
using System.Text.Json.Serialization;
using SwAgent.Core.Paths;

namespace SwAgent.Core.Ipc;

/// <summary>Inspection scope of an export snippet. Its code stays in the bridge's durable record.</summary>
public sealed record WritePreflightRequest(InstanceRef? Instance, IReadOnlyList<string> Targets, string OutputFolder, string? StepFileName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ClosedPartEdit? NativeEdit = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool NativeBatch = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NeutralSource = null)
{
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
        var batch = effect == "modifies-models" && code.Trim() == ClosedPartEdit.BatchCode;
        if (targets.ValueKind != JsonValueKind.Array || (!batch && targets.GetArrayLength() > 1) ||
            (batch && targets.GetArrayLength() < 2))
            throw Invalid("Supply explicit saved part targets matching the approved single-file or batch body.");
        var paths = targets.EnumerateArray()
            .Select(item => AsWindows(SnippetRequest.Text(item, "target", 32_767), caller, "target"))
            .ToArray();
        if (paths.Any(path => !string.Equals(Path.GetExtension(path), ".sldprt", StringComparison.OrdinalIgnoreCase)))
            throw Invalid("This export preflight accepts a saved SolidWorks part target.");

        if (fields.TryGetValue("newDocument", out var creation) && creation.ValueKind != JsonValueKind.Null)
            throw Invalid("A file export cannot create a visible SolidWorks document.");
        var parameters = SnippetRequest.ParseParameters(fields.GetValueOrDefault("params"));
        if (effect == "modifies-models")
        {
            if (paths.Length == 0 || (!batch && code.Trim() != ClosedPartEdit.Code) ||
                paths.Distinct(PathIdentity.Comparer).Count() != paths.Length ||
                fields.GetValueOrDefault("outputFolder").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) ||
                parameters.Count != 2 || !parameters.TryGetValue("dimension", out var name) || name is not string dimension ||
                !parameters.TryGetValue("metres", out var rawMetres) || rawMetres is not (double or int or long))
                throw Invalid("The closed native edit requires distinct part paths, the supported body, and params.dimension and params.metres.");
            var edit = new ClosedPartEdit(dimension, Convert.ToDouble(rawMetres, System.Globalization.CultureInfo.InvariantCulture));
            edit.Validate();
            var part = paths[0];
            return new(null, paths, Path.GetDirectoryName(part)!, Path.GetFileName(part), edit, batch);
        }
        var output = SnippetRequest.Text(fields.GetValueOrDefault("outputFolder"), "outputFolder", 32_767);
        var stepFileName = ClosedStepPlan.SupportsCode(code) ? ReadStepFileName() : null;
        return new(null, paths, AsWindows(output, caller, "outputFolder"), stepFileName);

        string ReadStepFileName()
        {
            if (paths.Length != 1 || parameters.Count != 1 ||
                !parameters.TryGetValue("fileName", out var raw) || raw is not string leaf || !ClosedStepPlan.IsStepLeaf(leaf))
                throw Invalid("The closed STEP export requires one target and params.fileName set to a single STEP filename.");
            return leaf;
        }
    }

    /// <summary>Binds the exact public parameters of the reviewed packaged closed STEP export.</summary>
    public static WritePreflightRequest FromPackagedExport(JsonElement parameters, CallerInfo caller)
    {
        const string tool = VerifiedScriptRequest.PackageTool;
        var fields = SnippetRequest.Fields(parameters, tool);
        var targets = fields.GetValueOrDefault("targets");
        var output = SnippetRequest.Text(fields.GetValueOrDefault("output"), "output", 32_767, tool);
        var leaf = SnippetRequest.Text(fields.GetValueOrDefault("fileName"), "fileName", 255, tool);
        if (fields.Count != 3 || targets.ValueKind != JsonValueKind.Array || targets.GetArrayLength() != 1 ||
            !ClosedStepPlan.IsStepLeaf(leaf))
            throw new ArgumentException($"{tool}: export-closed-step requires one saved part, an output folder and a single STEP filename.");
        var source = SnippetRequest.Text(targets[0], "targets", 32_767, tool);
        if (!PathTranslator.TryToWindows(source, caller, out var target, out _) ||
            !string.Equals(Path.GetExtension(target), ".sldprt", StringComparison.OrdinalIgnoreCase) ||
            !PathTranslator.TryToWindows(output, caller, out var folder, out _))
            throw new ArgumentException($"{tool}: export-closed-step requires a path to a saved part and an absolute output folder.");
        return new(null, [target!], folder!, leaf);
    }

    /// <summary>Binds an existing neutral input and an ordinary new native leaf with no model targets.</summary>
    public static WritePreflightRequest FromPackagedImport(JsonElement parameters, CallerInfo caller)
    {
        const string tool = VerifiedScriptRequest.PackageTool;
        var fields = SnippetRequest.Fields(parameters, tool);
        var input = SnippetRequest.Text(fields.GetValueOrDefault("source"), "source", 32_767, tool);
        var output = SnippetRequest.Text(fields.GetValueOrDefault("output"), "output", 32_767, tool);
        var leaf = SnippetRequest.Text(fields.GetValueOrDefault("fileName"), "fileName", 255, tool);
        if (fields.Count != 3 || !ClosedStepPlan.IsPartLeaf(leaf) ||
            !PathTranslator.TryToWindows(input, caller, out var source, out _) ||
            !ClosedStepPlan.IsStepLeaf(Path.GetFileName(source)) ||
            !PathTranslator.TryToWindows(output, caller, out var folder, out _))
            throw new ArgumentException($"{tool}: convert-step-part requires a STEP source, output folder and new native part filename.");
        return new(null, [], folder!, leaf, NeutralSource: source);
    }

    /// <summary>Binds the declared target and typed action of a reviewed native part script.</summary>
    public static WritePreflightRequest FromPackagedNative(string id, JsonElement parameters, CallerInfo caller)
    {
        const string tool = VerifiedScriptRequest.PackageTool;
        var fields = SnippetRequest.Fields(parameters, tool);
        var targets = fields.GetValueOrDefault("targets");
        if (!PackagedFileProvenance.IsNativeScript(id) || fields.Count != 3 ||
            targets.ValueKind != JsonValueKind.Array || targets.GetArrayLength() != 1)
            throw new ArgumentException($"{tool}: '{id}' requires one saved part and its declared edit parameters.");
        var source = SnippetRequest.Text(targets[0], "targets", 32_767, tool);
        if (!PathTranslator.TryToWindows(source, caller, out var target, out _) || target is null ||
            !ClosedStepPlan.IsPartLeaf(Path.GetFileName(target)))
            throw new ArgumentException($"{tool}: '{id}' requires an absolute path to a saved part.");
        ClosedPartEdit edit;
        if (id is PackagedFileProvenance.NativeDimensionScriptId or PackagedFileProvenance.LinkedDimensionScriptId)
        {
            var name = SnippetRequest.Text(fields.GetValueOrDefault("dimension"), "dimension", 255, tool);
            var metres = fields.GetValueOrDefault("metres");
            if (metres.ValueKind != JsonValueKind.Number || !metres.TryGetDouble(out var value))
                throw new ArgumentException($"{tool}: '{id}' requires a driving dimension and numeric value in metres.");
            edit = new(name, value);
        }
        else
        {
            var operation = id == PackagedFileProvenance.RenameScriptId ? ClosedPartFeatureEdit.Rename : ClosedPartFeatureEdit.Group;
            var destinationField = operation == ClosedPartFeatureEdit.Rename ? "newName" : "folder";
            var name = SnippetRequest.Text(fields.GetValueOrDefault("feature"), "feature", 255, tool);
            var destination = SnippetRequest.Text(fields.GetValueOrDefault(destinationField), destinationField, 255, tool);
            edit = new(null, null, new(operation, name, destination));
        }
        edit.Validate();
        return new(null, [target], Path.GetDirectoryName(target)!, Path.GetFileName(target), edit);
    }

    /// <summary>Send only the inspection scope to the worker.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.WritePreflightRequest);

    /// <summary>Read and validate the internal worker request.</summary>
    public static WritePreflightRequest Parse(JsonElement payload)
    {
        var fields = SnippetRequest.Fields(payload, Tool);
        if (fields.Keys.Any(field => field is not ("instance" or "targets" or "outputFolder" or "stepFileName" or "nativeEdit" or "nativeBatch" or "neutralSource")) ||
            !fields.ContainsKey("instance") || !fields.ContainsKey("targets") || !fields.ContainsKey("outputFolder"))
            throw new ArgumentException("Expected only the bound instance, targets and output folder.");
        var request = payload.Deserialize(IpcJsonContext.Default.WritePreflightRequest);
        if (request is null || request.Instance is not { Pid: > 0, Start: var start } || start == default ||
            request.Targets is null || string.IsNullOrWhiteSpace(request.OutputFolder) ||
            (request.NativeBatch ? request.Targets.Count < 2 || request.NativeEdit is not { Feature: null } : request.Targets.Count > 1))
            throw new ArgumentException("The bound export preflight scope is invalid.");
        if (request.NeutralSource is { } source)
        {
            if (request.Targets.Count != 0 || request.NativeEdit is not null || request.NativeBatch ||
                !Path.IsPathFullyQualified(source) || !ClosedStepPlan.IsStepLeaf(Path.GetFileName(source)) ||
                !ClosedStepPlan.IsPartLeaf(request.StepFileName))
                throw new ArgumentException("The neutral import scope must bind one STEP source and a new native part with no native targets.");
        }
        else if (request.NativeEdit is { } edit)
        {
            edit.Validate();
            if (request.Targets.Count == 0 || !ClosedStepPlan.IsPartLeaf(request.StepFileName) ||
                !PathIdentity.Comparer.Equals(request.Targets[0], Path.Combine(request.OutputFolder, request.StepFileName!)) ||
                (request.NativeBatch && (request.Targets.Any(path => !Path.IsPathFullyQualified(path) ||
                    !ClosedStepPlan.IsPartLeaf(Path.GetFileName(path))) ||
                    request.Targets.Distinct(PathIdentity.Comparer).Count() != request.Targets.Count)))
                throw new ArgumentException("The bound native preflight scope is invalid.");
        }
        else if (request.StepFileName is { } leaf && (request.Targets.Count != 1 || !ClosedStepPlan.IsStepLeaf(leaf)))
            throw new ArgumentException("The bound export preflight scope is invalid.");
        return request;
    }

    private static string AsWindows(string path, CallerInfo caller, string field)
    {
        if (PathTranslator.TryToWindows(path, caller, out var windows, out var reason) && windows is not null)
            return windows;
        throw Invalid($"Invalid {field}: {SnippetWireLimits.Clip(reason, 512)}");
    }

    private static ArgumentException Invalid(string message) => new($"{SnippetRequest.Tool}: {message}");
}
