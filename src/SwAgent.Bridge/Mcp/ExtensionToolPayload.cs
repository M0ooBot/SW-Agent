using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using ModelContextProtocol.Protocol;
using SwAgent.Bridge.Tools;
using SwAgent.Core.Errors;
using SwAgent.Core.Paths;

namespace SwAgent.Bridge.Mcp;

internal static class ExtensionToolPayload
{
    internal static Dictionary<string, object?> Arguments(ExtensionToolDefinition tool, JsonElement arguments, CallerInfo caller)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Extension tool arguments must be an object.");
        RequireUniqueMembers(arguments);
        EvaluationResults evaluated;
        try
        {
            var schema = JsonSchema.FromText(tool.Definition.GetProperty("inputSchema").GetRawText(), new BuildOptions());
            evaluated = schema.Evaluate(arguments, new EvaluationOptions { OutputFormat = OutputFormat.Hierarchical });
        }
        catch (Exception error) when (error is JsonException or JsonSchemaException or ArgumentException or InvalidOperationException)
        {
            throw new ExtensionUnavailableException(ErrorCode.ExtensionInvalid, $"The schema for '{tool.Name}' cannot be evaluated.");
        }
        if (!evaluated.IsValid)
            throw new ArgumentException($"Arguments for '{tool.Name}' do not match its input schema. See extension_tools for the schema.");

        var result = JsonNode.Parse(arguments.GetRawText())!.AsObject();
        Translate(evaluated);
        return result.ToDictionary(pair => pair.Key, pair => (object?)pair.Value, StringComparer.Ordinal);

        void Translate(EvaluationResults node)
        {
            if (!node.IsValid)
                return;
            if (node.Annotations?.TryGetValue("format", out var format) == true && format.ValueKind == JsonValueKind.String &&
                format.GetString() == "sw-path" && node.InstanceLocation.TryEvaluate(result, out var found) &&
                found is JsonValue value && value.TryGetValue<string>(out var path))
            {
                if (!PathTranslator.TryToWindows(path, caller, out var windows, out var error))
                    throw new ArgumentException($"Path argument {node.InstanceLocation} is invalid. {error}");
                value.ReplaceWith(JsonValue.Create(windows));
            }
            foreach (var child in node.Details ?? [])
                Translate(child);
        }
    }

    internal static ToolResult Result(CallToolResult response, CallerInfo caller, IPathSystem? drives,
        string launchToken, string? grant)
    {
        JsonElement body;
        if (response.StructuredContent is { } structured)
            body = structured;
        else if (response.Content is [TextContentBlock { Text: { } text }])
        {
            try
            {
                body = JsonElement.Parse(text);
            }
            catch (JsonException) when (response.IsError == true)
            {
                var failure = ToolResult.Failure(ErrorCode.ExtensionFailed, "The front end reported a tool error.");
                // Keep raw diagnostics bounded and check the entire message before exposing any prefix.
                if (ContainsSecret(text, launchToken, grant))
                    return failure;
                const int limit = 2048;
                return failure.WithField("detail", text.Length > limit ? text[..limit] + "…" : text);
            }
        }
        else
            throw new InvalidDataException("The front end did not return one JSON tool result.");
        RequireUniqueMembers(body);
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("ok", out var ok) ||
            ok.ValueKind is not (JsonValueKind.True or JsonValueKind.False) || !body.TryGetProperty("summary", out var summary) ||
            summary.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(summary.GetString()) ||
            summary.GetString()!.AsSpan().IndexOfAny('\r', '\n') >= 0)
            throw new InvalidDataException("The front end returned an invalid result envelope.");

        ErrorCode? code = null;
        if (!ok.GetBoolean())
        {
            if (!body.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.Object ||
                !error.TryGetProperty("code", out var errorCode) || errorCode.ValueKind != JsonValueKind.String ||
                !error.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("The front end returned an invalid result error.");
            code = ErrorCodes.TryParse(errorCode.GetString(), out var known) ? known : ErrorCode.ExtensionFailed;
        }
        var translated = Translate(body).AsObject();
        // Validate object keys as well as values before anything can be cut into a file.
        if (ContainsSecret(translated.ToJsonString(), launchToken, grant))
            throw new InvalidDataException("The front end returned a credential.");
        return ToolResult.FromPersisted(translated, code);

        JsonNode Translate(JsonElement node)
        {
            if (node.ValueKind == JsonValueKind.Array)
                return new JsonArray([.. node.EnumerateArray().Select(element => element.ValueKind == JsonValueKind.Null ? null : Translate(element))]);
            if (node.ValueKind != JsonValueKind.Object)
                return JsonNode.Parse(node.GetRawText())!;
            if (node.TryGetProperty("swPath", out var path) && node.EnumerateObject().Count() == 1)
            {
                if (path.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("The front end returned an invalid swPath marker.");
                try { return JsonValue.Create(PathTranslator.ToCaller(path.GetString()!, caller, drives)); }
                catch (PathFormatException error) { throw new InvalidDataException("The front end returned an invalid swPath.", error); }
            }
            return new JsonObject(node.EnumerateObject().Select(pair => KeyValuePair.Create(pair.Name,
                pair.Value.ValueKind == JsonValueKind.Null ? null : Translate(pair.Value))));
        }
    }

    internal static bool ContainsSecret(string value, string launchToken, string? grant) =>
        value.Contains(launchToken, StringComparison.OrdinalIgnoreCase) ||
        grant is not null && value.Contains(grant, StringComparison.OrdinalIgnoreCase);

    private static void RequireUniqueMembers(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new ArgumentException("Duplicate JSON object member.");
                RequireUniqueMembers(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in value.EnumerateArray())
                RequireUniqueMembers(element);
        }
    }
}
