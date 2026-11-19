using System.Text.Json;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>
/// Reads a tool job's arguments (the <c>run</c> message's payload object). Every failure is a
/// <see cref="KitArgumentException"/> naming the argument, which the job reports as
/// <c>invalid_argument</c>; an argument the tool does not take is refused too.
/// </summary>
internal sealed class Payload
{
    private readonly JsonElement _payload;
    private readonly string _tool;
    private readonly HashSet<string> _read = new(StringComparer.Ordinal);

    /// <summary>Reads <paramref name="payload"/> for <paramref name="tool"/>.</summary>
    /// <param name="payload">A JSON object.</param>
    /// <param name="tool">The tool name, for messages.</param>
    public Payload(JsonElement payload, string tool)
    {
        if (payload.ValueKind != JsonValueKind.Object)
            throw new KitArgumentException($"{tool}: the arguments must be a JSON object.", nameof(payload));
        _payload = payload;
        _tool = tool;
    }

    /// <summary>A required string.</summary>
    /// <param name="name">The argument name.</param>
    /// <returns>Its value, not empty.</returns>
    public string RequiredString(string name) =>
        OptionalString(name) is { Length: > 0 } value ? value : throw Bad(name, "is required (a non-empty string)");

    /// <summary>An optional string.</summary>
    /// <param name="name">The argument name.</param>
    /// <returns>Its value, or null when absent or null.</returns>
    public string? OptionalString(string name) => Get(name) switch
    {
        null => null,
        { ValueKind: JsonValueKind.String } value => value.GetString(),
        _ => throw Bad(name, "must be a string"),
    };

    /// <summary>An optional Boolean.</summary>
    /// <param name="name">The argument name.</param>
    /// <param name="fallback">The value when absent.</param>
    /// <returns>Its value.</returns>
    public bool OptionalBool(string name, bool fallback) => Get(name) switch
    {
        null => fallback,
        { ValueKind: JsonValueKind.True } => true,
        { ValueKind: JsonValueKind.False } => false,
        _ => throw Bad(name, "must be true or false"),
    };

    /// <summary>An optional whole number within a range.</summary>
    /// <param name="name">The argument name.</param>
    /// <param name="fallback">The value when absent.</param>
    /// <param name="min">The smallest value allowed.</param>
    /// <param name="max">The largest value allowed.</param>
    /// <returns>Its value.</returns>
    public int OptionalInt(string name, int fallback, int min, int max) => Get(name) switch
    {
        null => fallback,
        { ValueKind: JsonValueKind.Number } value when value.TryGetInt32(out var number) && number >= min && number <= max => number,
        _ => throw Bad(name, $"must be a whole number from {min} to {max}"),
    };

    /// <summary>A required whole number within a range.</summary>
    /// <param name="name">The argument name.</param>
    /// <param name="min">The smallest value allowed.</param>
    /// <param name="max">The largest value allowed.</param>
    /// <returns>Its value.</returns>
    public int RequiredInt(string name, int min, int max) => Get(name) switch
    {
        { ValueKind: JsonValueKind.Number } value when value.TryGetInt32(out var number) && number >= min && number <= max => number,
        _ => throw Bad(name, $"is required (a whole number from {min} to {max})"),
    };

    /// <summary>A required value of any JSON kind but null.</summary>
    /// <param name="name">The argument name.</param>
    /// <returns>Its value.</returns>
    public JsonElement RequiredValue(string name) => Get(name) ?? throw Bad(name, "is required");

    /// <summary>An optional JSON object.</summary>
    /// <param name="name">The argument name.</param>
    /// <returns>Its value, or null when absent or null.</returns>
    public JsonElement? OptionalObject(string name) => Get(name) switch
    {
        null => null,
        { ValueKind: JsonValueKind.Object } value => value,
        _ => throw Bad(name, "must be a JSON object"),
    };

    /// <summary>An optional string from a fixed set (case ignored).</summary>
    /// <param name="name">The argument name.</param>
    /// <param name="fallback">The value when absent.</param>
    /// <param name="allowed">The values allowed.</param>
    /// <returns>Its value as written in <paramref name="allowed"/>.</returns>
    public string OptionalChoice(string name, string fallback, params string[] allowed)
    {
        var value = OptionalString(name);
        if (value is null)
            return fallback;
        return allowed.FirstOrDefault(a => a.Equals(value, StringComparison.OrdinalIgnoreCase))
            ?? throw Bad(name, "must be one of: " + string.Join(", ", allowed.Select(a => $"\"{a}\"")));
    }

    /// <summary>Refuses any argument the tool did not read.</summary>
    public void RejectUnknown()
    {
        foreach (var property in _payload.EnumerateObject())
        {
            if (!_read.Contains(property.Name))
                throw new KitArgumentException($"{_tool}: unknown argument '{property.Name}'.", property.Name);
        }
    }

    private JsonElement? Get(string name)
    {
        _read.Add(name);
        return _payload.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value : null;
    }

    private KitArgumentException Bad(string name, string why) => new($"{_tool}: '{name}' {why}.", name);
}
