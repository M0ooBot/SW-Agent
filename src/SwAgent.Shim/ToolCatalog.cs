using System.Text.Json;

namespace SwAgent.Shim;

/// <summary>
/// The embedded tool list (SPEC/01 §11): <c>src/Shared/mcp-tools.json</c>, a <c>tools/list</c>
/// result, embedded in the shim so a session without a bridge still lists every tool. The bridge's
/// own <c>tools/list</c> must equal it; <c>SwAgent.Bridge.Tests</c> compares the two once the
/// bridge has <c>--dump-tools</c> (build step 5).
/// </summary>
internal sealed class ToolCatalog
{
    /// <summary>The manifest resource name of the embedded list (the shim's project file sets it).</summary>
    public const string ResourceName = "SwAgent.Shim.mcp-tools.json";

    private readonly HashSet<string> _names;

    private ToolCatalog(JsonElement listResult, HashSet<string> names)
    {
        ListResult = listResult;
        _names = names;
    }

    /// <summary>The <c>tools/list</c> result: an object with a <c>tools</c> array.</summary>
    public JsonElement ListResult { get; }

    /// <summary>The tool names, in list order.</summary>
    public IEnumerable<string> Names => ListResult.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()!);

    /// <summary>Whether a tool of that name is listed.</summary>
    /// <param name="name">A tool name.</param>
    /// <returns>True when listed.</returns>
    public bool Contains(string name) => _names.Contains(name);

    /// <summary>The list embedded in this assembly.</summary>
    /// <returns>The catalog.</returns>
    /// <exception cref="InvalidDataException">The resource is missing or not a valid tool list (a build fault).</exception>
    public static ToolCatalog LoadEmbedded()
    {
        using var stream = typeof(ToolCatalog).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidDataException($"The embedded tool list '{ResourceName}' is missing from the shim.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return Parse(copy.ToArray());
    }

    /// <summary>Reads a tool list and checks its shape: a <c>tools</c> array of objects, each with a unique string <c>name</c> and an object <c>inputSchema</c>.</summary>
    /// <param name="json">The <c>tools/list</c> result as UTF-8 JSON.</param>
    /// <returns>The catalog.</returns>
    /// <exception cref="InvalidDataException">The JSON is not a valid tool list.</exception>
    public static ToolCatalog Parse(ReadOnlySpan<byte> json)
    {
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(json.ToArray());
            root = document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("The tool list is not JSON: " + ex.Message, ex);
        }

        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("tools", out var tools) || tools.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The tool list is not an object with a \"tools\" array.");

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in tools.EnumerateArray())
        {
            if (tool.ValueKind != JsonValueKind.Object
                || !tool.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String
                || string.IsNullOrEmpty(name.GetString()))
                throw new InvalidDataException("A tool in the list has no name.");
            if (!tool.TryGetProperty("inputSchema", out var schema) || schema.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"Tool '{name.GetString()}' has no inputSchema object.");
            if (!names.Add(name.GetString()!))
                throw new InvalidDataException($"Tool '{name.GetString()}' is listed twice.");
        }
        return new ToolCatalog(root, names);
    }
}
