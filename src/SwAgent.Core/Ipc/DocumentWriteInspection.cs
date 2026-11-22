using System.Text.Json;
using SwAgent.Core.Paths;

namespace SwAgent.Core.Ipc;

/// <summary>Read-only admission scope for a document write. The original code never reaches this worker job.</summary>
public sealed record DocumentWriteInspection(string Effect, string[] Targets, string? NewDocument = null, string? ClosedProfileError = null,
    InstanceRef? Instance = null)
{
    /// <summary>The internal ownership inspection tool.</summary>
    public const string Tool = "inspect_document_write";

    /// <summary>Bind the model identities and operation declared by a snippet.</summary>
    public static DocumentWriteInspection Bind(JsonElement payload, CallerInfo caller, string? closedProfileError)
    {
        var fields = SnippetRequest.Fields(payload);
        _ = SnippetRequest.Text(fields.GetValueOrDefault("code"), "code", VerifiedScriptRequest.MaxCodeLength);
        _ = SnippetRequest.Text(fields.GetValueOrDefault("purpose"), "purpose", 4096);
        _ = SnippetRequest.ParseParameters(fields.GetValueOrDefault("params"));
        var inspection = Create(fields.GetValueOrDefault("effects"), fields.GetValueOrDefault("targets"),
            fields.GetValueOrDefault("newDocument"), caller, closedProfileError);
        var output = fields.GetValueOrDefault("outputFolder");
        if (inspection.Effect == "writes-new-files")
        {
            var path = SnippetRequest.Text(output, "outputFolder", 32_767);
            if (!PathTranslator.TryToWindows(path, caller, out _, out var reason))
                throw new ArgumentException($"Invalid output folder: {reason}");
        }
        else if (output.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            throw new ArgumentException("Only writes-new-files may declare a separate output folder.");
        return inspection;
    }

    /// <summary>Build the inspection payload without code, parameters, or a destination.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.DocumentWriteInspection);

    /// <summary>Validate the internal request on the worker.</summary>
    public static DocumentWriteInspection Parse(JsonElement payload)
    {
        var fields = SnippetRequest.Fields(payload, Tool);
        if (fields.Keys.Any(field => field is not ("effect" or "targets" or "newDocument" or "closedProfileError" or "instance")))
            throw new ArgumentException("Unexpected document write inspection field.");
        var wire = payload.Deserialize(IpcJsonContext.Default.DocumentWriteInspection)
            ?? throw new ArgumentException("Missing document write inspection.");
        var fallback = fields.GetValueOrDefault("closedProfileError");
        return Create(fields.GetValueOrDefault("effect"), fields.GetValueOrDefault("targets"),
            fields.GetValueOrDefault("newDocument"), CallerInfo.Windows,
            fallback.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null :
                SnippetRequest.Text(fallback, "closedProfileError", 8192)) with { Instance = wire.Instance };
    }

    private static DocumentWriteInspection Create(JsonElement effectValue, JsonElement targetValues, JsonElement creation,
        CallerInfo caller, string? closedProfileError)
    {
        var effect = SnippetRequest.Text(effectValue, "effects", 32);
        if (effect is not ("edits-open-document" or "modifies-models" or "writes-new-files"))
            throw new ArgumentException("Expected a document write effect.");
        var newDocument = creation.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
            ? null : SnippetRequest.Text(creation, "newDocument", 8);
        if (newDocument is not (null or "part" or "assembly" or "drawing") ||
            (newDocument is not null && effect != "edits-open-document"))
            throw new ArgumentException("newDocument requires edits-open-document and must be part, assembly, or drawing.");
        if (targetValues.ValueKind != JsonValueKind.Array &&
            !(targetValues.ValueKind == JsonValueKind.Undefined && newDocument is not null))
            throw new ArgumentException("Document write targets must be an array.");

        var targets = targetValues.ValueKind == JsonValueKind.Undefined ? [] : targetValues.EnumerateArray().Select(value =>
        {
            var name = SnippetRequest.Text(value, "target", 32_767);
            SnippetRequest.ValidateTarget(name, caller);
            if (name.StartsWith("doc:", StringComparison.OrdinalIgnoreCase))
                return "doc:" + name[4..];
            _ = PathTranslator.TryToWindows(name, caller, out var path, out _);
            return path!;
        }).ToArray();
        if (targets.Length == 0 && newDocument is null)
            throw new ArgumentException(closedProfileError ?? "Specify at least one live target or newDocument.");
        return new(effect, targets, newDocument, closedProfileError);
    }
}
