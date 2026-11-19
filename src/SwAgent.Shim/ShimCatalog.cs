using System.Text.Json;

namespace SwAgent.Shim;

/// <summary>
/// What the shim answers <c>initialize</c> and a bridge-less <c>tools/list</c> with (SPEC/02 §10.2, §11.4):
/// <c>serverInfo</c>, <c>instructions</c> and the tool list, from <c>&lt;data root&gt;\tools.json</c> when it is readable
/// and valid (the bridge's own answer, written at its last start or by the dev install), else built in:
/// the shim's name and version, <c>src/Shared/mcp-instructions.md</c> and <c>src/Shared/mcp-tools.json</c>.
/// </summary>
/// <param name="ServerName">The <c>serverInfo.name</c>.</param>
/// <param name="ServerVersion">The <c>serverInfo.version</c>.</param>
/// <param name="Instructions">The server instructions.</param>
/// <param name="Tools">The tool list.</param>
/// <param name="Source">Where it came from, for the log.</param>
internal sealed record ShimCatalog(string ServerName, string ServerVersion, string Instructions, ToolCatalog Tools, string Source)
{
    /// <summary>The server name in <c>serverInfo</c>.</summary>
    public const string DefaultServerName = "sw-agent";

    /// <summary>The <c>tools.json</c> schema this shim reads.</summary>
    public const int Schema = 1;

    /// <summary>The manifest resource name of the embedded instructions (the project file sets it).</summary>
    public const string InstructionsResourceName = "SwAgent.Shim.mcp-instructions.md";

    /// <summary>The longest <c>tools.json</c> read.</summary>
    private const int MaxFileBytes = 4 * 1024 * 1024;

    /// <summary>The instructions built into the shim.</summary>
    public static string EmbeddedInstructions { get; } = LoadInstructions();

    /// <summary>The answer built into the shim.</summary>
    /// <param name="version">The shim's version.</param>
    /// <returns>The catalog.</returns>
    public static ShimCatalog BuiltIn(string version) => new(DefaultServerName, version, EmbeddedInstructions, ToolCatalog.LoadEmbedded(), "built in");

    /// <summary>Reads <c>tools.json</c>, or falls back to the built-in answer, saying why on the log.</summary>
    /// <param name="path">The file.</param>
    /// <param name="version">The shim's version, for the built-in answer.</param>
    /// <param name="log">Diagnostics.</param>
    /// <returns>The catalog.</returns>
    public static ShimCatalog Load(string path, string version, TextWriter log)
    {
        ArgumentNullException.ThrowIfNull(log);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                log.WriteLine($"SwAgent.Shim: no {path}; using the built-in tool list.");
                return BuiltIn(version);
            }
            if (info.Length > MaxFileBytes)
                throw new InvalidDataException($"it is larger than {MaxFileBytes} bytes");
            return Parse(File.ReadAllBytes(path), path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            log.WriteLine($"SwAgent.Shim: {path} is not usable ({ex.Message}); using the built-in tool list.");
            return BuiltIn(version);
        }
    }

    /// <summary>Checks and reads a <c>tools.json</c>: the schema number, then the shape of <c>serverInfo</c>, <c>instructions</c> and <c>tools</c>.</summary>
    /// <param name="json">The file's bytes.</param>
    /// <param name="source">Where it came from.</param>
    /// <returns>The catalog.</returns>
    /// <exception cref="InvalidDataException">It is not a valid <c>tools.json</c>.</exception>
    public static ShimCatalog Parse(ReadOnlySpan<byte> json, string source)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json.ToArray());
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("it is not JSON: " + ex.Message, ex);
        }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("it is not a JSON object");
            if (!root.TryGetProperty("schema", out var schema) || schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var number))
                throw new InvalidDataException("it has no schema number");
            if (number != Schema)
                throw new InvalidDataException($"its schema is {number}; this shim reads {Schema}");
            if (!root.TryGetProperty("serverInfo", out var serverInfo) || serverInfo.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("it has no serverInfo object");
            var name = NonEmptyString(serverInfo, "name", "serverInfo.name");
            var version = NonEmptyString(serverInfo, "version", "serverInfo.version");
            var instructions = NonEmptyString(root, "instructions", "instructions");
            if (!root.TryGetProperty("tools", out var tools) || tools.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("it has no tools object (a tools/list result)");
            ToolCatalog catalog;
            try
            {
                catalog = ToolCatalog.Parse(System.Text.Encoding.UTF8.GetBytes(tools.GetRawText()));
            }
            catch (InvalidDataException ex)
            {
                throw new InvalidDataException("its tools are not a valid tools/list result: " + ex.Message, ex);
            }
            return new ShimCatalog(name, version, instructions, catalog, source);
        }
    }

    private static string NonEmptyString(JsonElement owner, string property, string what)
    {
        if (!owner.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"it has no {what} string");
        string? text;
        try
        {
            text = value.GetString();
        }
        catch (InvalidOperationException)
        {
            text = null;
        }
        return string.IsNullOrWhiteSpace(text) ? throw new InvalidDataException($"its {what} is empty or not valid text") : text;
    }

    private static string LoadInstructions()
    {
        using var stream = typeof(ShimCatalog).Assembly.GetManifestResourceStream(InstructionsResourceName)
            ?? throw new InvalidDataException($"The embedded instructions '{InstructionsResourceName}' are missing from the shim.");
        using var reader = new StreamReader(stream);
        var text = reader.ReadToEnd().Trim();
        return text.Length > 0 ? text : throw new InvalidDataException($"The embedded instructions '{InstructionsResourceName}' are empty.");
    }
}
