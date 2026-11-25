using System.Globalization;

namespace SwAgent;

/// <summary>
/// Typed access to the snippet's <c>params</c> object or the packaged script's inputs.
/// For packaged scripts, the worker validates against <c>script.json</c> and fills in defaults.
/// Paths arrive as Windows paths.
/// </summary>
public sealed class ScriptParams
{
    private readonly IReadOnlyDictionary<string, object?> _values;

    /// <summary>Wraps validated values: strings, booleans, 32-bit integers, doubles, and string lists for <c>files</c>.</summary>
    internal ScriptParams(IReadOnlyDictionary<string, object?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        _values = values;
    }

    /// <summary>A <c>string</c> parameter.</summary>
    /// <param name="name">The parameter name.</param>
    /// <returns>Its value.</returns>
    /// <exception cref="KeyNotFoundException">The script has no such parameter, or it has no value.</exception>
    /// <exception cref="InvalidCastException">The parameter is of another type.</exception>
    public string GetString(string name) => Get<string>(name, "string");

    /// <summary>A <c>bool</c> parameter.</summary>
    /// <param name="name">The parameter name.</param>
    /// <returns>Its value.</returns>
    /// <exception cref="KeyNotFoundException">The script has no such parameter, or it has no value.</exception>
    /// <exception cref="InvalidCastException">The parameter is of another type.</exception>
    public bool GetBool(string name) => Get<bool>(name, "bool");

    /// <summary>An <c>int</c> parameter.</summary>
    /// <param name="name">The parameter name.</param>
    /// <returns>Its value.</returns>
    /// <exception cref="KeyNotFoundException">The script has no such parameter, or it has no value.</exception>
    /// <exception cref="InvalidCastException">The parameter is of another type.</exception>
    public int GetInt(string name) => Get<int>(name, "int");

    /// <summary>A <c>number</c> parameter.</summary>
    /// <param name="name">The parameter name.</param>
    /// <returns>Its value.</returns>
    /// <exception cref="KeyNotFoundException">The script has no such parameter, or it has no value.</exception>
    /// <exception cref="InvalidCastException">The parameter is of another type.</exception>
    public double GetNumber(string name) => Lookup(name) switch
    {
        double d => d,
        int i => i,
        var other => throw WrongType(name, "number", other),
    };

    /// <summary>A <c>file</c> parameter: one Windows path.</summary>
    /// <param name="name">The parameter name.</param>
    /// <returns>Its value.</returns>
    /// <exception cref="KeyNotFoundException">The script has no such parameter, or it has no value.</exception>
    /// <exception cref="InvalidCastException">The parameter is of another type.</exception>
    public string GetFile(string name) => Get<string>(name, "file");

    /// <summary>A <c>files</c> parameter: Windows paths.</summary>
    /// <param name="name">The parameter name.</param>
    /// <returns>Its value.</returns>
    /// <exception cref="KeyNotFoundException">The script has no such parameter, or it has no value.</exception>
    /// <exception cref="InvalidCastException">The parameter is of another type.</exception>
    public IReadOnlyList<string> GetFiles(string name) => Get<IReadOnlyList<string>>(name, "files");

    /// <summary>A <c>folder</c> parameter: one Windows path.</summary>
    /// <param name="name">The parameter name.</param>
    /// <returns>Its value.</returns>
    /// <exception cref="KeyNotFoundException">The script has no such parameter, or it has no value.</exception>
    /// <exception cref="InvalidCastException">The parameter is of another type.</exception>
    public string GetFolder(string name) => Get<string>(name, "folder");

    private T Get<T>(string name, string type) =>
        Lookup(name) is T value ? value : throw WrongType(name, type, Lookup(name));

    private object Lookup(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (!_values.TryGetValue(name, out var value) || value is null)
            throw new KeyNotFoundException($"The script has no value for parameter '{name}'.");
        return value;
    }

    private static InvalidCastException WrongType(string name, string type, object? value) =>
        new(string.Create(CultureInfo.InvariantCulture, $"Parameter '{name}' is a {value?.GetType().Name ?? "null"}, not a {type}."));
}
