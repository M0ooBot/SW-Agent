using System.IO;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace SwAgent.Bridge.Mcp;

/// <summary>
/// The tools the bridge serves. Their definitions are <c>src/Shared/mcp-tools.json</c>, a
/// <c>tools/list</c> result embedded in the bridge as it is in the shim (SPEC/01 §11): the one source
/// of truth, so the bridge's list and the shim's no-bridge list cannot drift. The bridge never builds
/// a schema of its own; arguments are checked against these definitions (<see cref="ToolArguments"/>).
/// Debug builds started with <c>--test-sleep-job</c> add <c>test_sleep</c> (SPEC/01 §14 item 7), which
/// is never in the shared list or a dump.
/// </summary>
internal sealed class ToolCatalog
{
    /// <summary>The manifest resource name of the embedded shared tool list.</summary>
    public const string ResourceName = "SwAgent.Bridge.mcp-tools.json";

    /// <summary>The Debug-only synthetic long job's tool name (the worker's <c>--test-sleep-job</c>).</summary>
    public const string TestSleepTool = "test_sleep";

    /// <summary>
    /// The server instructions (SPEC/01 §7.1): what SW-Agent is, start with <c>sw_status</c>, use
    /// <c>sw_query</c> for reads, poll <c>sw_change</c> on <c>pending</c>. Under 2,048 characters.
    /// </summary>
    public const string Instructions =
        "SW-Agent connects you to the SolidWorks running on the user's Windows desktop, read-only. " +
        "Start with sw_status. Use sw_query for reads (C# over Kit.Read; kit_help documents it), or " +
        "sw_feature_tree and sw_references for those two. Before writing SolidWorks API code, look it " +
        "up: db_search then db_entry, api_status, gotchas_for. Every call is self-contained. A call " +
        "still running after 20 s answers {pending: true, id}: poll sw_change(id); sw_cancel(id) stops it. " +
        "Never read or edit .sldprt, .sldasm or .slddrw files directly: they are binary.";

    private readonly Dictionary<string, Tool> _byName;

    private ToolCatalog(ListToolsResult list)
    {
        List = list;
        _byName = list.Tools.ToDictionary(t => t.Name, StringComparer.Ordinal);
        foreach (var tool in list.Tools)
            ToolArguments.CheckSchema(tool);
    }

    /// <summary>The <c>tools/list</c> result the bridge answers.</summary>
    public ListToolsResult List { get; }

    /// <summary>The shared tool list as embedded (no test tools).</summary>
    /// <returns>The catalog.</returns>
    /// <exception cref="InvalidOperationException">The resource is missing or not a valid tool list.</exception>
    public static ToolCatalog Shared() => new(LoadShared());

    /// <summary>The catalog the running bridge serves: the shared list, plus <c>test_sleep</c> when asked.</summary>
    /// <param name="includeTestSleep">Debug builds with <c>--test-sleep-job</c>.</param>
    /// <returns>The catalog.</returns>
    public static ToolCatalog ForBridge(bool includeTestSleep)
    {
        var list = LoadShared();
        if (includeTestSleep)
            list.Tools.Add(TestSleepDefinition());
        return new ToolCatalog(list);
    }

    /// <summary>The definition of a tool, or null when the bridge has no such tool.</summary>
    /// <param name="name">The tool name.</param>
    /// <returns>The definition.</returns>
    public Tool? Find(string name) => _byName.GetValueOrDefault(name);

    /// <summary>The <c>tools/list</c> result as JSON, as the bridge sends it (<c>--dump-tools</c>).</summary>
    /// <returns>Indented JSON.</returns>
    public string ToJson()
    {
        var options = new JsonSerializerOptions(McpJsonUtilities.DefaultOptions) { WriteIndented = true };
        return JsonSerializer.Serialize(List, options.GetTypeInfo(typeof(ListToolsResult)));
    }

    private static ListToolsResult LoadShared()
    {
        using var stream = typeof(ToolCatalog).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"The bridge was built without its tool list (resource {ResourceName}).");
        try
        {
            var list = JsonSerializer.Deserialize(stream, McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(ListToolsResult))) as ListToolsResult;
            if (list is null || list.Tools.Count == 0)
                throw new InvalidOperationException($"The embedded tool list {ResourceName} has no tools.");
            return list;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"The embedded tool list {ResourceName} is not a tools/list result: {ex.Message}", ex);
        }
    }

    private static Tool TestSleepDefinition()
    {
        using var schema = JsonDocument.Parse("""
            {
              "type": "object",
              "properties": {
                "seconds": { "type": "integer", "default": 180, "minimum": 0, "maximum": 3600, "description": "How long the worker holds its STA thread; default 180." }
              }
            }
            """);
        return new Tool
        {
            Name = TestSleepTool,
            Title = "Test: sleep in the worker",
            Description = "Debug builds with --test-sleep-job only: a synthetic job that holds the worker for seconds (default 180). A call still running after 20 s returns {pending: true, id}: poll sw_change(id).",
            InputSchema = schema.RootElement.Clone(),
            Annotations = new ToolAnnotations { ReadOnlyHint = true },
        };
    }

    /// <summary>Writes the shared tool list to a file (<c>--dump-tools</c>).</summary>
    /// <param name="path">The file to write.</param>
    public static void Dump(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        if (Path.GetDirectoryName(full) is { Length: > 0 } directory)
            Directory.CreateDirectory(directory);
        File.WriteAllText(full, Shared().ToJson());
    }
}
