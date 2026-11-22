using System.Text.Json;
using System.Text.Json.Serialization;
using SwAgent.Core.Paths;

namespace SwAgent.Core.Ipc;

/// <summary>The reviewed first save of one visible untitled part to one declared native filename.</summary>
public sealed record UntitledPartFirstSave(string Title, string OutputFolder, string FileName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Overwrite = false)
{
    /// <summary>The reviewed snippet body that invokes the exact approved native remap.</summary>
    public const string Code = """Kit.Docs.FirstSaveOpenPart(ctx.Params.GetString("untitledTitle"), ctx.Params.GetFile("destination"));""";

    /// <summary>The approved native destination.</summary>
    public string Destination => Path.Combine(OutputFolder, FileName);

    /// <summary>Recognizes the exact reviewed first-save body and binds its data-only input.</summary>
    public static UntitledPartFirstSave? Bind(JsonElement payload, DocumentWriteInspection scope, CallerInfo caller)
    {
        var fields = SnippetRequest.Fields(payload);
        if (scope.Effect != "writes-new-files" || fields.GetValueOrDefault("code").GetString()?.Trim() != Code)
            return null;
        if (scope.NewDocument is not null || scope.Targets is not [var target] ||
            !target.StartsWith("doc:", StringComparison.Ordinal))
            throw new ArgumentException("First save requires one existing untitled document selected by title.");
        var parameters = SnippetRequest.Fields(fields.GetValueOrDefault("params"));
        if (!parameters.TryGetValue("fileName", out var leaf) ||
            parameters.Keys.Any(key => key is not ("fileName" or "overwrite")))
            throw new ArgumentException("First save requires params.fileName, an optional params.overwrite Boolean and the declared output folder.");
        var overwrite = parameters.GetValueOrDefault("overwrite");
        if (overwrite.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.True or JsonValueKind.False))
            throw new ArgumentException("First save overwrite permission must be a Boolean.");
        var folder = SnippetRequest.Text(fields.GetValueOrDefault("outputFolder"), "outputFolder", 32_767);
        if (!PathTranslator.TryToWindows(folder, caller, out var output, out var reason) || output is null)
            throw new ArgumentException($"Invalid first-save output folder: {reason}");
        var operation = new UntitledPartFirstSave(target[4..], output, SnippetRequest.Text(leaf, "fileName", 255),
            overwrite.ValueKind == JsonValueKind.True);
        operation.Validate();
        return operation;
    }

    /// <summary>Validate the scope on both sides of the worker boundary.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Title) || Title.Length > 512 || Title.Any(char.IsControl) ||
            !PathTranslator.TryToWindows(OutputFolder, CallerInfo.Windows, out var output, out _) ||
            !PathIdentity.Comparer.Equals(output, OutputFolder) || !ClosedStepPlan.IsPartLeaf(FileName))
            throw new ArgumentException("First save requires an untitled part and a single native part filename under an existing output folder.");
    }
}
