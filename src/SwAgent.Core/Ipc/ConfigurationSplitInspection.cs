using System.Text.Json;
using SwAgent.Core.Paths;

namespace SwAgent.Core.Ipc;

/// <summary>Binds a package dry run for one closed configuration master.</summary>
public sealed record ConfigurationSplitInspection(string Master, string OutputFolder, string NameFormat,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool IncludeWriteEvidence = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool AllowOpenMaster = false)
{
    /// <summary>The package-facing script identifier.</summary>
    public const string ScriptId = "split-configurations";

    /// <summary>The internal worker planning tool.</summary>
    public const string Tool = "inspect_configuration_split";

    /// <summary>Worker admission for reviewed closed configuration publication.</summary>
    public const string WriteCapability = "closed-configuration-split";

    /// <summary>The worker can capture and verify an already open standalone master.</summary>
    public const string OpenWriteCapability = "open-configuration-split-v1";

    /// <summary>The exact candidate Kit-only script body.</summary>
    public const string SourceCode = """Kit.Docs.SplitClosedPartConfigurations(ctx.Params.GetFiles("masters").Single(), ctx.Params.GetFolder("outputFolder"), ctx.Params.GetString("nameFormat"));""" + "\n";

    /// <summary>The reviewed body supporting either authorized master state.</summary>
    public const string OpenSourceCode = """Kit.Docs.SplitPartConfigurations(ctx.Params.GetFiles("masters").Single(), ctx.Params.GetFolder("outputFolder"), ctx.Params.GetString("nameFormat"));""" + "\n";

    /// <summary>Binds the exact public package parameters to canonical Windows paths.</summary>
    public static ConfigurationSplitInspection Bind(JsonElement parameters, CallerInfo caller)
    {
        var fields = SnippetRequest.Fields(parameters, VerifiedScriptRequest.PackageTool);
        if (fields.Keys.Any(key => key is not ("masters" or "outputFolder" or "nameFormat")) ||
            fields.GetValueOrDefault("masters") is not { ValueKind: JsonValueKind.Array } masters || masters.GetArrayLength() != 1)
            throw new ArgumentException("The reviewed split candidate requires exactly one saved standalone master.");
        var formatValue = fields.GetValueOrDefault("nameFormat");
        var format = formatValue.ValueKind == JsonValueKind.Undefined ? ConfigurationSplitOutputs.DefaultFormat :
            SnippetRequest.Text(formatValue, "nameFormat", 200, VerifiedScriptRequest.PackageTool);
        return Validate(new(ToWindows(masters[0], caller, "masters"),
            ToWindows(fields.GetValueOrDefault("outputFolder"), caller, "outputFolder"), format));
    }

    /// <summary>Serializes the inspection request.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.ConfigurationSplitInspection);

    /// <summary>Validates the internal bound worker payload.</summary>
    public static ConfigurationSplitInspection Parse(JsonElement payload) => Validate(
        payload.Deserialize(IpcJsonContext.Default.ConfigurationSplitInspection) ?? throw new ArgumentException("The split scope is missing."));

    internal static ConfigurationSplitInspection Validate(ConfigurationSplitInspection request)
    {
        if (!Path.IsPathFullyQualified(request.Master) || !ClosedStepPlan.IsPartLeaf(Path.GetFileName(request.Master)) ||
            !Path.IsPathFullyQualified(request.OutputFolder))
            throw new ArgumentException("The split candidate requires a saved part and an explicit Windows output directory.");
        _ = ConfigurationSplitOutputs.Plan(Path.GetFileNameWithoutExtension(request.Master), request.NameFormat, ["Default"]);
        return request;
    }

    private static string ToWindows(JsonElement value, CallerInfo caller, string field)
    {
        var supplied = SnippetRequest.Text(value, field, 32_767, VerifiedScriptRequest.PackageTool);
        if (!PathTranslator.TryToWindows(supplied, caller, out var windows, out _) || windows is null)
            throw new ArgumentException($"'{field}' must be an explicit saved Windows path.");
        return windows;
    }
}
