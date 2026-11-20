using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;

namespace SwAgent.Bridge.Mcp;

/// <summary>An argument the definition refuses; the call answers <c>invalid_argument</c> with the message.</summary>
internal sealed class ToolArgumentException(string message) : Exception(message);

/// <summary>
/// A tool call's arguments, checked against the tool's <c>inputSchema</c> from the shared definitions
/// (<see cref="ToolCatalog"/>): types, <c>enum</c>, <c>minimum</c>/<c>maximum</c>, <c>maxLength</c>,
/// string-array <c>items</c>, <c>required</c>, and no argument the schema does not name. Absent
/// arguments take the schema's <c>default</c>. The checker knows only the keywords the shared file
/// uses; <see cref="CheckSchema"/> refuses any other at start, so a new keyword cannot be silently
/// ignored.
/// </summary>
internal sealed class ToolArguments
{
    private static readonly HashSet<string> RootKeywords = new(StringComparer.Ordinal) { "type", "properties", "required" };
    private static readonly HashSet<string> PropertyKeywords = new(StringComparer.Ordinal)
    {
        "type", "description", "enum", "default", "minimum", "maximum", "maxLength", "items", "maxItems",
    };

    private static readonly HashSet<string> ItemKeywords = new(StringComparer.Ordinal) { "type", "maxLength" };

    private readonly string _tool;
    private readonly JsonElement _properties;
    private readonly Dictionary<string, JsonElement> _given;

    private ToolArguments(string tool, JsonElement properties, Dictionary<string, JsonElement> given)
    {
        _tool = tool;
        _properties = properties;
        _given = given;
    }

    /// <summary>Checks a call's arguments against its tool's definition.</summary>
    /// <param name="tool">The tool's definition.</param>
    /// <param name="arguments">The call's arguments; null when the call sent none.</param>
    /// <returns>The checked arguments.</returns>
    /// <exception cref="ToolArgumentException">An argument is missing, unknown, or not what the schema allows.</exception>
    public static ToolArguments Bind(Tool tool, IDictionary<string, JsonElement>? arguments)
    {
        ArgumentNullException.ThrowIfNull(tool);
        var properties = Properties(tool.InputSchema);
        var given = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (name, value) in arguments ?? new Dictionary<string, JsonElement>())
        {
            if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                continue; // an explicit null is the argument left out
            if (!properties.TryGetProperty(name, out var schema))
                throw new ToolArgumentException($"{tool.Name}: unknown argument '{name}'. It takes: {Names(properties)}.");
            Check(tool.Name, name, schema, value);
            given[name] = value;
        }
        if (tool.InputSchema.TryGetProperty("required", out var required))
        {
            foreach (var name in required.EnumerateArray().Select(r => r.GetString()!))
            {
                if (!given.ContainsKey(name))
                    throw new ToolArgumentException($"{tool.Name}: '{name}' is required.");
            }
        }
        return new ToolArguments(tool.Name, properties, given);
    }

    /// <summary>Refuses a definition using a schema keyword the checker does not know (called at start).</summary>
    /// <param name="tool">The definition.</param>
    /// <exception cref="InvalidOperationException">The definition is outside what the checker supports.</exception>
    public static void CheckSchema(Tool tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        var root = tool.InputSchema;
        foreach (var keyword in root.EnumerateObject())
        {
            if (!RootKeywords.Contains(keyword.Name))
                throw new InvalidOperationException($"Tool {tool.Name}: the argument checker does not know the schema keyword '{keyword.Name}'.");
        }
        foreach (var property in Properties(root).EnumerateObject())
        {
            foreach (var keyword in property.Value.EnumerateObject())
            {
                if (!PropertyKeywords.Contains(keyword.Name))
                    throw new InvalidOperationException($"Tool {tool.Name}: the argument checker does not know the keyword '{keyword.Name}' on '{property.Name}'.");
            }
            var type = property.Value.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (type is not ("string" or "integer" or "boolean" or "array" or "object"))
                throw new InvalidOperationException($"Tool {tool.Name}: '{property.Name}' has type '{type}', which the argument checker does not support.");
            if (type == "array" && (!property.Value.TryGetProperty("items", out var items) || items.GetProperty("type").GetString() != "string"))
                throw new InvalidOperationException($"Tool {tool.Name}: '{property.Name}' is an array of something other than strings.");
            if (property.Value.TryGetProperty("items", out var itemSchema))
            {
                foreach (var keyword in itemSchema.EnumerateObject())
                {
                    if (!ItemKeywords.Contains(keyword.Name))
                        throw new InvalidOperationException($"Tool {tool.Name}: the argument checker does not know the keyword '{keyword.Name}' on the items of '{property.Name}'.");
                }
            }
        }
    }

    /// <summary>Whether the call gave the argument (not counting a default).</summary>
    /// <param name="name">The argument name.</param>
    /// <returns>True when given.</returns>
    public bool Has(string name) => _given.ContainsKey(name);

    /// <summary>A string argument, or its default, or null.</summary>
    /// <param name="name">The argument name.</param>
    /// <returns>The value.</returns>
    public string? String(string name) => Get(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    /// <summary>A JSON object argument, or its default.</summary>
    public JsonElement ObjectValue(string name) => Get(name) ?? EmptyObject;

    /// <summary>An integer argument, or its default.</summary>
    /// <param name="name">The argument name.</param>
    /// <param name="fallback">The value when neither given nor defaulted.</param>
    /// <returns>The value.</returns>
    public int Int(string name, int fallback) => Get(name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : fallback;

    /// <summary>A Boolean argument, or its default.</summary>
    /// <param name="name">The argument name.</param>
    /// <param name="fallback">The value when neither given nor defaulted.</param>
    /// <returns>The value.</returns>
    public bool Bool(string name, bool fallback) => Get(name) is { ValueKind: JsonValueKind.True or JsonValueKind.False } value ? value.GetBoolean() : fallback;

    /// <summary>A string-array argument, or null.</summary>
    /// <param name="name">The argument name.</param>
    /// <returns>The values.</returns>
    public IReadOnlyList<string>? Strings(string name) =>
        Get(name) is { ValueKind: JsonValueKind.Array } value ? [.. value.EnumerateArray().Select(v => v.GetString()!)] : null;

    /// <summary>The arguments the call gave, as a JSON object (the payload of a worker job).</summary>
    /// <param name="except">Arguments the bridge itself takes and the worker never sees (the Debug <c>slot</c>).</param>
    /// <returns>A JSON object element.</returns>
    public JsonElement ToPayload(params string[] except)
    {
        var payload = new JsonObject();
        foreach (var (name, value) in _given)
        {
            if (!except.Contains(name, StringComparer.Ordinal))
                payload[name] = JsonNode.Parse(value.GetRawText());
        }
        using var document = JsonDocument.Parse(payload.ToJsonString());
        return document.RootElement.Clone();
    }

    private JsonElement? Get(string name)
    {
        if (_given.TryGetValue(name, out var value))
            return value;
        if (!_properties.TryGetProperty(name, out var schema))
            throw new InvalidOperationException($"{_tool} has no argument '{name}'.");
        return schema.TryGetProperty("default", out var fallback) ? fallback : null;
    }

    private static JsonElement Properties(JsonElement schema) =>
        schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object
            ? properties
            : EmptyObject;

    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement.Clone();

    private static string Names(JsonElement properties)
    {
        var names = properties.EnumerateObject().Select(p => p.Name).ToList();
        return names.Count == 0 ? "no arguments" : string.Join(", ", names);
    }

    private static void Check(string tool, string name, JsonElement schema, JsonElement value)
    {
        var type = schema.GetProperty("type").GetString();
        switch (type)
        {
            case "string":
                if (value.ValueKind != JsonValueKind.String)
                    throw Bad(tool, name, "must be a string");
                var text = value.GetString()!;
                if (schema.TryGetProperty("maxLength", out var maxLength) && text.Length > maxLength.GetInt32())
                    throw Bad(tool, name, string.Create(CultureInfo.InvariantCulture, $"is {text.Length} characters long; at most {maxLength.GetInt32()} are accepted"));
                if (schema.TryGetProperty("enum", out var choices) && !choices.EnumerateArray().Any(c => c.GetString() == text))
                    throw Bad(tool, name, "must be one of: " + string.Join(", ", choices.EnumerateArray().Select(c => $"\"{c.GetString()}\"")));
                break;
            case "integer":
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var number))
                    throw Bad(tool, name, "must be a whole number");
                if (schema.TryGetProperty("minimum", out var min) && number < min.GetInt64())
                    throw Bad(tool, name, string.Create(CultureInfo.InvariantCulture, $"must be at least {min.GetInt64()}"));
                if (schema.TryGetProperty("maximum", out var max) && number > max.GetInt64())
                    throw Bad(tool, name, string.Create(CultureInfo.InvariantCulture, $"must be at most {max.GetInt64()}"));
                if (number is < int.MinValue or > int.MaxValue)
                    throw Bad(tool, name, "is out of range");
                break;
            case "boolean":
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw Bad(tool, name, "must be true or false");
                break;
            case "object":
                // Any JSON object (the Debug test_job's args, SPEC/02 §7.3): the worker checks what is inside.
                if (value.ValueKind != JsonValueKind.Object)
                    throw Bad(tool, name, "must be a JSON object");
                break;
            case "array":
                if (value.ValueKind != JsonValueKind.Array || value.EnumerateArray().Any(v => v.ValueKind != JsonValueKind.String))
                    throw Bad(tool, name, "must be an array of strings");
                if (schema.TryGetProperty("maxItems", out var maxItems) && value.GetArrayLength() > maxItems.GetInt32())
                    throw Bad(tool, name, string.Create(CultureInfo.InvariantCulture, $"has {value.GetArrayLength()} items; at most {maxItems.GetInt32()} are accepted"));
                if (schema.GetProperty("items").TryGetProperty("maxLength", out var itemLength)
                    && value.EnumerateArray().FirstOrDefault(v => v.GetString()!.Length > itemLength.GetInt32()) is { ValueKind: JsonValueKind.String } tooLong)
                    throw Bad(tool, name, string.Create(CultureInfo.InvariantCulture, $"has an item {tooLong.GetString()!.Length} characters long; at most {itemLength.GetInt32()} are accepted"));
                break;
            default:
                throw new InvalidOperationException($"{tool}: '{name}' has the unsupported type '{type}'.");
        }
    }

    private static ToolArgumentException Bad(string tool, string name, string why) => new($"{tool}: '{name}' {why}.");
}
