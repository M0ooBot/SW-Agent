using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using SwAgent.Bridge.Tools;
using SwAgent.Core.Errors;
using SwAgent.Core.Paths;
using SwAgent.Extensions.Packaging;

namespace SwAgent.Bridge.Mcp;

internal static class ExtensionToolPayload
{
    internal static Dictionary<string, object?> Arguments(ToolInfo tool, JsonElement arguments, CallerInfo caller)
    {
        var prepared = ExtensionPackage.PrepareArguments(tool, arguments, caller);
        if (prepared.Arguments is { } payload)
            return payload.EnumerateObject().ToDictionary(property => property.Name,
                property => (object?)property.Value, StringComparer.Ordinal);
        var problem = prepared.Problems[0];
        if (problem.Code == "invalid_schema")
            throw new ExtensionUnavailableException(ErrorCode.ExtensionInvalid, problem.Message);
        throw new ArgumentException(problem.Message);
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
