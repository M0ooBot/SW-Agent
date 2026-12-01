using System.Globalization;
using System.IO;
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
/// (<see cref="ResultText"/>) and arrive here within the cap. A failure's error is never cut: a failure over the cap leaves out
/// its other fields, largest first (the evidence a write report carries, such as a worker receipt), until it fits.
/// </summary>
/// <param name="resultsDir">The data root's <c>results</c> folder.</param>
/// <param name="drives">Mapped-drive answers for rendering the path for WSL callers; null treats every drive as fixed.</param>
/// <param name="capCharacters">The cap.</param>
internal sealed class ResultCut(string resultsDir, IPathSystem? drives, int capCharacters = ResultText.MaxResultChars)
{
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
        var cap = Math.Min(maxCharacters ?? capCharacters, capCharacters);
        var whole = result.ToJsonString();
        if (whole.Length <= cap)
            return result;
        if (!result.Ok)
            return CutFailure(result, whole, fileName, caller, cap);

        if (result.FitText is { } fitText)
        {
            var fitted = fitText(cap);
            if (fitted.ToJsonString().Length <= cap)
                return fitted;
        }

        var body = result.ToJson();
        var summary = body["summary"]!.GetValue<string>();
        var fullPath = body["fullResultPath"]?.GetValue<string>() ?? WriteWhole(whole, fileName, caller);
        var fields = body.Where(p => p.Key is not ("ok" or "summary" or "truncated" or "fullResultPath"))
            .Select(p => (p.Key, Value: p.Value?.DeepClone()))
            .ToList();

        var listKey = body["rows"] is JsonArray ? "rows" : body["value"] is JsonArray ? "value" : null;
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

        var note = maxCharacters is null
            ? string.Create(CultureInfo.InvariantCulture, $" The result is {whole.Length} characters, over the {cap}-character cap; the whole result is at fullResultPath.")
            : " The inline result was shortened for the hint, and the whole result is at fullResultPath.";
        var originalCharacters = result.OriginalCharacters ?? whole.Length;
        // Keep what the caller acts on, most first: a change's receipt fields, then the document observation with the
        // queue receipt, then the observation alone, then only the contributable flag.
        if (body["changeId"] is JsonValue && Fit(summary, note, [.. fields.Where(field => field.Key is "changeId" or "outcome" or
                "actDispatched" or "writeContract" or "recoveryPolicy" or "recoveryGuarantee" or "checkpointId" or "stage" or
                "undo" or "queueReceipt")], fullPath, cap) is { } change)
            return change.WithOriginalCharacters(originalCharacters);
        (string Key, JsonNode? Value)[] withObservation = [.. fields.Where(field => field.Key == "contributable" ||
            field is { Key: "observation", Value: JsonObject observation } && observation["stateToken"] is JsonValue)];
        var clipped = Fit(summary, note, [.. withObservation, .. fields.Where(field => field.Key == "queueReceipt")], fullPath, cap)
            ?? Fit(summary, note, withObservation, fullPath, cap)
            ?? Fit(summary, note, [.. fields.Where(field => field.Key == "contributable")], fullPath, cap, lastResort: true)!;
        return clipped.WithOriginalCharacters(originalCharacters);
    }

    // The failure with its largest fields left out until it fits. The error and summary stay whole, so a failure whose error alone
    // is over the cap is sent over it, as is one with nothing else to leave out.
    private ToolResult CutFailure(ToolResult result, string whole, string fileName, CallerInfo caller, int cap)
    {
        var body = result.ToJson();
        var optional = body.Where(field => field.Key is not ("ok" or "summary" or "error" or "truncated" or "fullResultPath"))
            .Select(field => (field.Key, Length: field.Value?.ToJsonString(ToolResult.WireOptions).Length ?? 4))
            .OrderByDescending(field => field.Length).Select(field => field.Key).ToArray();
        if (optional.Length == 0)
            return result;

        var summary = body["summary"]!.GetValue<string>();
        var fullPath = body["fullResultPath"]?.GetValue<string>() ?? WriteWhole(whole, fileName, caller);
        var cut = body;
        for (var leftOut = 1; leftOut <= optional.Length; leftOut++)
        {
            cut = (JsonObject)body.DeepClone();
            foreach (var key in optional[..leftOut])
                cut.Remove(key);
            cut.Remove("truncated");
            cut.Remove("fullResultPath");
            var note = string.Create(CultureInfo.InvariantCulture,
                $" The result is {whole.Length} characters, over the {cap}-character cap: {string.Join(", ", optional[..leftOut])} {(leftOut == 1 ? "is" : "are")} left out; the whole result is at fullResultPath.");
            cut["summary"] = summary + (fullPath is null
                ? note.Replace("the whole result is at fullResultPath", "the whole result could not be saved", StringComparison.Ordinal)
                : note);
            cut["truncated"] = true;
            if (fullPath is not null)
                cut["fullResultPath"] = fullPath;
            if (cut.ToJsonString(ToolResult.WireOptions).Length <= cap)
                break;
        }
        return ToolResult.FromPersisted(cut, result.Error).WithOriginalCharacters(result.OriginalCharacters ?? whole.Length);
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
