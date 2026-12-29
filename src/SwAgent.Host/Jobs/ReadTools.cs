using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Core.Ipc;

namespace SwAgent.Host.Jobs;

/// <summary>What a tool sees while it runs (on the STA thread, with the job's Kit runtime installed).</summary>
/// <param name="Caller">The job's caller: paths are read and rendered in its style.</param>
/// <param name="Cancel">The job's cancellation.</param>
internal sealed record ToolContext(CallerContext Caller, CancellationToken Cancel);

/// <summary>A tool the worker runs as a job.</summary>
internal interface IToolHandler
{
    /// <summary>The tool name in the <c>run</c> message.</summary>
    string Name { get; }

    /// <summary>Whether the tool needs an attached SolidWorks (else it fails with <c>sw_not_running</c> without running).</summary>
    bool NeedsSolidWorks { get; }

    /// <summary>Runs the tool on the STA thread.</summary>
    /// <param name="payload">The arguments.</param>
    /// <param name="context">The job's caller and cancellation.</param>
    /// <returns>The tool's fields: <c>summary</c> and, for lists, <c>columns</c>, <c>rows</c> and <c>total</c>.</returns>
    JsonObject Run(JsonElement payload, ToolContext context);
}

/// <summary>The Phase A read tools that run in the worker (SPEC/01 §7.2): thin wrappers over <see cref="Kit.Read"/>.</summary>
internal static class ReadTools
{
    /// <summary>The worker's tools.</summary>
    /// <param name="testSleepJob">Debug builds, <c>--test-sleep-job</c>: also offer <see cref="TestSleepTool"/>.</param>
    /// <returns>The tools by name.</returns>
    public static IReadOnlyDictionary<string, IToolHandler> Create(bool testSleepJob)
    {
        var tools = new List<IToolHandler> { new FeatureTreeTool(), new ReferencesTool() };
        if (testSleepJob)
            tools.Add(new TestSleepTool());
        return tools.ToDictionary(t => t.Name, StringComparer.Ordinal);
    }

    /// <summary>A list result: <c>{summary, columns, rows, total}</c>.</summary>
    internal static JsonObject Table(string summary, string[] columns, IEnumerable<JsonArray> rows, int total)
    {
        var columnArray = new JsonArray();
        foreach (var column in columns)
            columnArray.Add(column);
        var rowArray = new JsonArray();
        foreach (var row in rows)
            rowArray.Add(row);
        return new JsonObject
        {
            ["summary"] = summary,
            ["columns"] = columnArray,
            ["rows"] = rowArray,
            ["total"] = total,
        };
    }

    internal static string TypeName(DocType type) => type switch
    {
        DocType.Part => "part",
        DocType.Assembly => "assembly",
        DocType.Drawing => "drawing",
        _ => "other",
    };

    internal static DocumentKind KindOf(DocType type) => type switch
    {
        DocType.Part => DocumentKind.Part,
        DocType.Assembly => DocumentKind.Assembly,
        DocType.Drawing => DocumentKind.Drawing,
        _ => DocumentKind.Other,
    };
}

/// <summary>
/// <c>sw_feature_tree(file, filter?, detail = "summary")</c>: columns name, type, suppressed, error;
/// capped at 500 rows unless <c>detail: "full"</c>.
/// </summary>
internal sealed class FeatureTreeTool : IToolHandler
{
    /// <summary>The row cap with <c>detail: "summary"</c>.</summary>
    public const int SummaryRows = 500;

    /// <inheritdoc/>
    public string Name => ToolName;

    internal const string ToolName = "sw_feature_tree";

    /// <inheritdoc/>
    public bool NeedsSolidWorks => true;

    /// <inheritdoc/>
    public JsonObject Run(JsonElement payload, ToolContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var args = new Payload(payload, Name);
        var file = args.RequiredString("file");
        var filter = args.OptionalString("filter");
        var full = args.OptionalChoice("detail", "summary", "summary", "full") == "full";
        args.RejectUnknown();

        var path = SwPath.FromString(file);
        var features = Kit.Read.FeatureTree(path, string.IsNullOrEmpty(filter) ? null : filter);
        var shown = full ? features : features.Take(SummaryRows).ToList();
        var summary = $"{features.Count} feature{(features.Count == 1 ? "" : "s")} in {path.Name}"
            + (string.IsNullOrEmpty(filter) ? "" : $" matching '{filter}'")
            + (shown.Count < features.Count ? $"; the first {shown.Count} shown (detail: \"full\" for all)" : "");
        return ReadTools.Table(summary, ["name", "type", "suppressed", "error"],
            shown.Select(f => new JsonArray(f.Name, f.Type, f.Suppressed, f.ErrorCode)), features.Count);
    }
}

/// <summary><c>sw_references(file, traverse = "direct", search = false)</c>: columns path, type, exists.</summary>
internal sealed class ReferencesTool : IToolHandler
{
    /// <inheritdoc/>
    public string Name => "sw_references";

    /// <inheritdoc/>
    public bool NeedsSolidWorks => true;

    /// <inheritdoc/>
    public JsonObject Run(JsonElement payload, ToolContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var args = new Payload(payload, Name);
        var file = args.RequiredString("file");
        var traverse = args.OptionalChoice("traverse", "direct", "direct", "all") == "all" ? Traverse.All : Traverse.Direct;
        var search = args.OptionalBool("search", false);
        args.RejectUnknown();

        var path = SwPath.FromString(file);
        var references = Kit.Read.References(path, traverse, search);
        var missing = references.Count(r => !r.Exists);
        var summary = $"{references.Count} reference{(references.Count == 1 ? "" : "s")} of {path.Name}"
            + (traverse == Traverse.All ? ", all levels" : "")
            + (missing > 0 ? $"; {missing} missing" : "");
        return ReadTools.Table(summary, ["path", "type", "exists"],
            references.Select(r => new JsonArray(r.Path.ToString(context.Caller), ReadTools.TypeName(r.Type), r.Exists)), references.Count);
    }
}

/// <summary>
/// Debug builds with <c>--test-sleep-job</c> only: <c>test_sleep(seconds = 180)</c> holds the STA
/// thread for that long (or until cancelled), the synthetic long job of SPEC/01 §14 item 7.
/// </summary>
internal sealed class TestSleepTool : IToolHandler
{
    /// <inheritdoc/>
    public string Name => "test_sleep";

    /// <inheritdoc/>
    public bool NeedsSolidWorks => false;

    /// <inheritdoc/>
    public JsonObject Run(JsonElement payload, ToolContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var args = new Payload(payload, Name);
        var seconds = args.OptionalInt("seconds", 180, 0, 3600);
        args.RejectUnknown();
        context.Cancel.WaitHandle.WaitOne(TimeSpan.FromSeconds(seconds));
        context.Cancel.ThrowIfCancellationRequested();
        return new JsonObject { ["summary"] = $"slept {seconds} s" };
    }
}
