using System.Text.Json;
using SwAgent.Core.Paths;

namespace SwAgent.Core.Ipc;

/// <summary>Inspection scope of an export snippet. Its code stays in the bridge's durable record.</summary>
public sealed record WritePreflightRequest(InstanceRef? Instance, IReadOnlyList<string> Targets, string OutputFolder, string? StepFileName = null)
{
    /// <summary>Internal worker tool. It is never listed as an MCP tool.</summary>
    public const string Tool = "write_preflight";

    /// <summary>Parse the supported write effect at the installed snippet boundary.</summary>
    public static WritePreflightRequest FromSnippet(JsonElement payload, CallerInfo caller)
    {
        var fields = SnippetRequest.Fields(payload);
        var code = SnippetRequest.Text(fields.GetValueOrDefault("code"), "code", VerifiedScriptRequest.MaxCodeLength);
        _ = SnippetRequest.Text(fields.GetValueOrDefault("purpose"), "purpose", 4096);
        if (SnippetRequest.Text(fields.GetValueOrDefault("effects"), "effects", 32) != "writes-new-files")
            throw Invalid("Expected the writes-new-files effect.");
        var targets = fields.GetValueOrDefault("targets");
        if (targets.ValueKind != JsonValueKind.Array || targets.GetArrayLength() > 1)
            throw Invalid("This export preflight accepts zero or one explicit saved part target.");
        var paths = targets.EnumerateArray()
            .Select(item => AsWindows(SnippetRequest.Text(item, "target", 32_767), caller, "target"))
            .ToArray();
        if (paths.Any(path => !string.Equals(Path.GetExtension(path), ".sldprt", StringComparison.OrdinalIgnoreCase)))
            throw Invalid("This export preflight accepts a saved SolidWorks part target.");

        if (fields.TryGetValue("newDocument", out var creation) && creation.ValueKind != JsonValueKind.Null)
            throw Invalid("A file export cannot create a visible SolidWorks document.");
        var parameters = SnippetRequest.ParseParameters(fields.GetValueOrDefault("params"));
        var output = SnippetRequest.Text(fields.GetValueOrDefault("outputFolder"), "outputFolder", 32_767);
        var stepFileName = string.Equals(code.Trim(), ClosedStepPlan.SupportedCode, StringComparison.Ordinal) ? ReadStepFileName() : null;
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

    /// <summary>Send only the inspection scope to the worker.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.WritePreflightRequest);

    /// <summary>Read and validate the internal worker request.</summary>
    public static WritePreflightRequest Parse(JsonElement payload)
    {
        var fields = SnippetRequest.Fields(payload, Tool);
        if (fields.Keys.Any(field => field is not ("instance" or "targets" or "outputFolder" or "stepFileName")) ||
            !fields.ContainsKey("instance") || !fields.ContainsKey("targets") || !fields.ContainsKey("outputFolder"))
            throw new ArgumentException("Expected only the bound instance, targets and output folder.");
        var request = payload.Deserialize(IpcJsonContext.Default.WritePreflightRequest);
        if (request is null || request.Instance is not { Pid: > 0, Start: var start } || start == default ||
            request.Targets is not { Count: <= 1 } || string.IsNullOrWhiteSpace(request.OutputFolder) ||
            (request.StepFileName is { } leaf && (request.Targets.Count != 1 || !ClosedStepPlan.IsStepLeaf(leaf))))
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
