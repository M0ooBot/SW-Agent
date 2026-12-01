using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using SwAgent.Core.Paths;

namespace SwAgent.Bridge.Tools;

/// <summary>
/// The 20,000-character cap of DESIGN.md §10.1 applied to every tool result before it goes to the
/// agent (SPEC/01 §7.1). A result over the cap keeps valid JSON: the rows of a <c>{columns, rows}</c>
/// list (or the elements of a query's array <c>value</c>) are cut to the first ones that fit,
/// <c>truncated: true</c> is set, and <c>fullResultPath</c> names a file with the whole result,
/// rendered for the caller: the one the result already names (the worker's
/// <c>results\&lt;jobId&gt;.json</c>, <c>db_entry</c>'s entry file), else
/// <c>&lt;data root&gt;\results\&lt;id&gt;.json</c> written here. A result with nothing to cut is reduced to
/// its summary and the path. Text results are cut at markdown boundaries by their tools
/// (<see cref="ResultText"/>) and arrive here within the cap. A failure or a change report over the cap keeps every receipt
/// field (its error, IDs, hashes, paths, the document and artifacts, the diagnostic): only its bulk, such as a snippet's
/// returned value or an embedded worker receipt, is left out, largest first, until it fits (issue #18). One that still does
/// not fit is sent with its bulk left out.
/// </summary>
/// <param name="resultsDir">The data root's <c>results</c> folder.</param>
/// <param name="drives">Mapped-drive answers for rendering the path for WSL callers; null treats every drive as fixed.</param>
/// <param name="capCharacters">The cap.</param>
internal sealed class ResultCut(string resultsDir, IPathSystem? drives, int capCharacters = ResultText.MaxResultChars)
{
    /// <summary>A field over this many characters of JSON is bulk, which a report may leave out. Smaller fields are receipt
    /// details (an ID, a hash, a path, a flag) a client may need, and are always kept.</summary>
    internal const int BulkCharacters = 1_000;

    // Fields a report keeps however long they are: what an agent acts on and the protocol a client or the bridge reads back.
    private static readonly HashSet<string> ReceiptFields = new(StringComparer.Ordinal)
    {
        "ok", "summary", "error", "truncated", "fullResultPath", "changeId", "outcome", "stage", "actDispatched",
        "requestedWriteCompleted", "writeContract", "recoveryPolicy", "recoveryGuarantee", "checkpointId", "checkpoint", "planHash",
        "route", "undo", "queueReceipt", "diagnostic", "retainedArtifacts", "artifacts", "document", "findings", "items", "outputs",
    };

    /// <summary>The result within the cap.</summary>
    /// <param name="result">The whole result.</param>
    /// <param name="fileName">The file name (without extension) for the whole result, when one must be written: the job or call id.</param>
    /// <param name="caller">Who reads the path.</param>
    /// <param name="maxCharacters">Optional smaller cap when separate hint text needs space.</param>
    /// <returns>The result to send: <paramref name="result"/> itself when it fits.</returns>
    public ToolResult Apply(ToolResult result, string fileName, CallerInfo caller, int? maxCharacters = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(caller);
        result = ForCaller(result, caller);
        var cap = Math.Min(maxCharacters ?? capCharacters, capCharacters);
        var whole = result.ToJsonString();
        if (whole.Length <= cap)
            return result;
        if (!result.Ok)
            return LeaveOutBulk(result, whole, fileName, caller, WithinCap(cap), CapText(cap));

        if (result.FitText is { } fitText)
        {
            var fitted = fitText(cap);
            if (fitted.ToJsonString().Length <= cap)
                return fitted;
        }

        var body = result.ToJson();
        var listKey = body["rows"] is JsonArray ? "rows" : body["value"] is JsonArray ? "value" : null;
        // A change report keeps every receipt field: only its bulk is left out (a list it carries is cut first, below).
        if (listKey is null && body["changeId"] is JsonValue)
            return LeaveOutBulk(result, whole, fileName, caller, WithinCap(cap), CapText(cap));
        var summary = body["summary"]!.GetValue<string>();
        var fullPath = body["fullResultPath"]?.GetValue<string>() ?? WriteWhole(whole, fileName, caller);
        var fields = body.Where(p => p.Key is not ("ok" or "summary" or "truncated" or "fullResultPath"))
            .Select(p => (p.Key, Value: p.Value?.DeepClone()))
            .ToList();

        if (listKey is not null)
        {
            var items = (JsonArray)body[listKey]!;
            var original = result.OriginalList ?? (summary, items.Count);
            var noun = listKey == "rows" ? "rows" : "items";
            var index = fields.FindIndex(f => f.Key == listKey);
            // Measure with the longest suffix the cut can give, so the final summary always fits.
            var widest = Suffix(items.Count, original.Count, noun);
            var kept = new JsonArray();
            fields[index] = (listKey, kept);
            var size = Build(original.Summary + widest, fields, fullPath).ToJsonString().Length;
            foreach (var item in items)
            {
                var cost = (item?.ToJsonString(ToolResult.WireOptions).Length ?? 4) + (kept.Count > 0 ? 1 : 0);
                if (size + cost > cap)
                    break;
                kept.Add(item?.DeepClone());
                size += cost;
            }
            var cut = Build(original.Summary + Suffix(kept.Count, original.Count, noun), fields, fullPath);
            if (cut.ToJsonString().Length <= cap)
                return cut.WithOriginalCharacters(result.OriginalCharacters ?? whole.Length, original);
        }

        if (body["changeId"] is JsonValue)
            return LeaveOutBulk(result, whole, fileName, caller, WithinCap(cap), CapText(cap));
        var note = maxCharacters is null
            ? string.Create(CultureInfo.InvariantCulture, $" The result is {whole.Length} characters, over the {cap}-character cap; the whole result is at fullResultPath.")
            : " The inline result was shortened for the hint, and the whole result is at fullResultPath.";
        var originalCharacters = result.OriginalCharacters ?? whole.Length;
        // Keep what the caller acts on, most first: the document observation with the queue receipt, then the observation
        // alone, then only the contributable flag.
        (string Key, JsonNode? Value)[] withObservation = [.. fields.Where(field => field.Key == "contributable" ||
            field is { Key: "observation", Value: JsonObject observation } && observation["stateToken"] is JsonValue)];
        var clipped = Fit(summary, note, [.. withObservation, .. fields.Where(field => field.Key == "queueReceipt")], fullPath, cap)
            ?? Fit(summary, note, withObservation, fullPath, cap)
            ?? Fit(summary, note, [.. fields.Where(field => field.Key == "contributable")], fullPath, cap, lastResort: true)!;
        return clipped.WithOriginalCharacters(originalCharacters);
    }

    /// <summary>
    /// A report to keep durably (a change record's report, interruption or recovery evidence) within the cap: only its bulk is
    /// left out, and the whole report goes to <c>results\&lt;name&gt;.json</c>, named by a Windows <c>fullResultPath</c> that
    /// <see cref="Apply"/> renders for each caller.
    /// </summary>
    /// <param name="report">The whole report.</param>
    /// <param name="fileName">The file name (without extension) for the whole report.</param>
    /// <returns>The report to keep: <paramref name="report"/> itself when it fits.</returns>
    public ToolResult Bound(ToolResult report, string fileName)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        var whole = report.ToJsonString();
        return whole.Length <= capCharacters ? report
            : LeaveOutBulk(report, whole, fileName, CallerInfo.Windows, WithinCap(capCharacters), CapText(capCharacters));
    }

    /// <summary>
    /// A result within a limit its reader sets and measures, such as an app's service frame in bytes: only bulk is left out,
    /// never a receipt field.
    /// </summary>
    /// <param name="result">The whole result.</param>
    /// <param name="fileName">The file name (without extension) for the whole result, when one must be written.</param>
    /// <param name="caller">Who reads the path.</param>
    /// <param name="fits">Whether a candidate result is within the limit.</param>
    /// <param name="limit">The limit, for the summary (for example "262144-byte service frame").</param>
    /// <returns>The result to send: <paramref name="result"/> itself when it fits.</returns>
    public ToolResult FitWithin(ToolResult result, string fileName, CallerInfo caller, Func<ToolResult, bool> fits, string limit)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(fits);
        result = ForCaller(result, caller);
        return fits(result) ? result
            : LeaveOutBulk(result, result.ToJsonString(), fileName, caller, body => fits(ToolResult.FromPersisted(body, result.Error)), limit);
    }

    private static Func<JsonObject, bool> WithinCap(int cap) => body => body.ToJsonString(ToolResult.WireOptions).Length <= cap;

    private static string CapText(int cap) => string.Create(CultureInfo.InvariantCulture, $"{cap}-character cap");

    // The result with its bulk left out, largest first, until it fits. Receipt fields and every field of at most BulkCharacters
    // stay, so a result whose kept fields alone are over the limit is sent with all its bulk left out; with no bulk, as it is.
    // Bulk inside an embedded object (a worker receipt's returned value or log) is left out rather than the whole object, so
    // the receipt's own fields stay.
    private ToolResult LeaveOutBulk(ToolResult result, string whole, string fileName, CallerInfo caller, Func<JsonObject, bool> fits,
        string limit)
    {
        var body = result.ToJson();
        var bulk = Bulk(body, []).OrderByDescending(field => field.Length).Select(field => field.Path).ToArray();
        if (bulk.Length == 0)
            return result;

        var summary = body["summary"]!.GetValue<string>();
        var fullPath = body["fullResultPath"]?.GetValue<string>() ?? WriteWhole(whole, fileName, caller);
        var cut = body;
        for (var leftOut = 1; leftOut <= bulk.Length; leftOut++)
        {
            cut = (JsonObject)body.DeepClone();
            foreach (var path in bulk[..leftOut])
                Remove(cut, path);
            cut.Remove("truncated");
            cut.Remove("fullResultPath");
            var note = string.Create(CultureInfo.InvariantCulture,
                $" The result is {whole.Length} characters, over the {limit}: {string.Join(", ", bulk[..leftOut].Select(path => string.Join('.', path)))} {(leftOut == 1 ? "is" : "are")} left out; the whole result is at fullResultPath.");
            cut["summary"] = summary + (fullPath is null
                ? note.Replace("the whole result is at fullResultPath", "the whole result could not be saved", StringComparison.Ordinal)
                : note);
            cut["truncated"] = true;
            if (fullPath is not null)
                cut["fullResultPath"] = fullPath;
            if (fits(cut))
                break;
        }
        return ToolResult.FromPersisted(cut, result.Error).WithOriginalCharacters(result.OriginalCharacters ?? whole.Length);
    }

    // The bulk fields of an object, by path: a large embedded object with bulk of its own gives that bulk instead.
    private static IEnumerable<(string[] Path, int Length)> Bulk(JsonObject body, string[] prefix)
    {
        foreach (var (key, value) in body)
        {
            var length = value?.ToJsonString(ToolResult.WireOptions).Length ?? 4;
            if (ReceiptFields.Contains(key) || length <= BulkCharacters)
                continue;
            var inner = value is JsonObject embedded ? Bulk(embedded, [.. prefix, key]).ToArray() : [];
            if (inner.Length > 0)
            {
                foreach (var field in inner)
                    yield return field;
            }
            else
                yield return ([.. prefix, key], length);
        }
    }

    private static void Remove(JsonObject body, string[] path)
    {
        var owner = body;
        foreach (var key in path[..^1])
            owner = (JsonObject)owner[key]!;
        owner.Remove(path[^1]);
    }

    // A kept report names its whole result by Windows path, since any caller reads it: render that path for this caller.
    private ToolResult ForCaller(ToolResult result, CallerInfo caller)
    {
        if (caller.Kind == CallerPlatform.Windows || !result.Has("fullResultPath") ||
            result.ToJson()["fullResultPath"] is not JsonValue value || !value.TryGetValue<string>(out var path) || path.StartsWith('/'))
            return result;
        try { return result.Edit(body => body["fullResultPath"] = PathTranslator.ToCaller(path, caller, drives)); }
        catch (PathFormatException) { return result; }
    }

    // The summary and note with these fields, the summary shortened when it alone breaks the cap. Null when even the
    // note does not fit beside the fields, except as the last resort, which returns the note alone.
    private static ToolResult? Fit(string summary, string note, (string Key, JsonNode? Value)[] fields, string? fullPath, int cap,
        bool lastResort = false)
    {
        var whole = Build(summary + note, fields, fullPath);
        if (whole.ToJsonString().Length <= cap)
            return whole;
        // Summary-only payloads can be larger than the cap by themselves.
        var clipped = Build(note.TrimStart(), fields, fullPath);
        if (!lastResort && clipped.ToJsonString().Length > cap)
            return null;
        var low = 0;
        var high = summary.Length;
        while (low < high)
        {
            var take = low + (high - low + 1) / 2;
            var candidate = Build(summary[..take].TrimEnd() + "…" + note, fields, fullPath);
            if (candidate.ToJsonString().Length <= cap)
            {
                clipped = candidate;
                low = take;
            }
            else
                high = take - 1;
        }
        return clipped;
    }

    private static string Suffix(int kept, int total, string noun) =>
        string.Create(CultureInfo.InvariantCulture, $" Cut to {kept} of {total} {noun} (the 20,000-character cap); the whole result is at fullResultPath.");

    // Without a path (the whole result could not be saved) the result is still cut, and says so.
    private static ToolResult Build(string summary, IEnumerable<(string Key, JsonNode? Value)> fields, string? fullPath) =>
        ToolResult.Success(
            fullPath is null ? summary.Replace("the whole result is at fullResultPath", "the whole result could not be saved", StringComparison.Ordinal) : summary,
            [.. fields.Select(f => (f.Key, f.Value?.DeepClone())), ("truncated", true), .. fullPath is null ? [] : new[] { ("fullResultPath", (JsonNode?)fullPath) }]);

    private string? WriteWhole(string json, string fileName, CallerInfo caller)
    {
        var path = Path.Combine(resultsDir, fileName + ".json");
        try
        {
            Directory.CreateDirectory(resultsDir);
            // A result read again (a polled change, a reconnected app) is not written again.
            if (!File.Exists(path) || new FileInfo(path).Length != Encoding.UTF8.GetByteCount(json) || File.ReadAllText(path) != json)
                File.WriteAllText(path, json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning($"SwAgent.Bridge could not write {path}: {ex.Message}");
            return null;
        }
        return PathTranslator.ToCaller(path, caller, drives);
    }
}
