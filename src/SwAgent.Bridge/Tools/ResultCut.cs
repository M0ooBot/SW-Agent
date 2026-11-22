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
/// (<see cref="ResultText"/>) and arrive here within the cap. Failures are never cut.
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
    /// <param name="deferWrite">Optionally defers persisting the whole result until after the caller publishes its measurement.</param>
    /// <returns>The result to send: <paramref name="result"/> itself when it fits.</returns>
    public ToolResult Apply(ToolResult result, string fileName, CallerInfo caller, int? maxCharacters = null,
        Action<Action>? deferWrite = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(caller);
        var cap = Math.Min(maxCharacters ?? capCharacters, capCharacters);
        var whole = result.ToJsonString();
        if (!result.Ok || whole.Length <= cap)
            return result;

        var body = result.ToJson();
        var summary = body["summary"]!.GetValue<string>();
        var fullPath = body["fullResultPath"]?.GetValue<string>() ?? SaveWhole(whole, fileName, caller, deferWrite);
        var fields = body.Where(p => p.Key is not ("ok" or "summary" or "truncated" or "fullResultPath"))
            .Select(p => (p.Key, p.Value?.DeepClone()))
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
            : " The remaining result is at fullResultPath.";
        var preserved = fields.Where(field => field.Key == "contributable").ToArray();
        var clipped = Build(summary + note, preserved, fullPath);
        if (clipped.ToJsonString().Length > cap)
        {
            // Summary-only payloads can be larger than the cap by themselves.
            var low = 0;
            var high = summary.Length;
            clipped = Build(note.TrimStart(), preserved, fullPath);
            while (low < high)
            {
                var take = low + (high - low + 1) / 2;
                var candidate = Build(summary[..take].TrimEnd() + "…" + note, preserved, fullPath);
                if (candidate.ToJsonString().Length <= cap)
                {
                    clipped = candidate;
                    low = take;
                }
                else
                    high = take - 1;
            }
        }
        return clipped.WithOriginalCharacters(result.OriginalCharacters ?? whole.Length);
    }

    private static string Suffix(int kept, int total, string noun) =>
        string.Create(CultureInfo.InvariantCulture, $" Cut to {kept} of {total} {noun} (the 20,000-character cap); the whole result is at fullResultPath.");

    // Without a path (the whole result could not be saved) the result is still cut, and says so.
    private static ToolResult Build(string summary, IEnumerable<(string Key, JsonNode? Value)> fields, string? fullPath) =>
        ToolResult.Success(
            fullPath is null ? summary.Replace("the whole result is at fullResultPath", "the whole result could not be saved", StringComparison.Ordinal) : summary,
            [.. fields.Select(f => (f.Key, f.Value?.DeepClone())), ("truncated", true), .. fullPath is null ? [] : new[] { ("fullResultPath", (JsonNode?)fullPath) }]);

    private string? SaveWhole(string json, string fileName, CallerInfo caller, Action<Action>? deferWrite)
    {
        var path = Path.Combine(resultsDir, fileName + ".json");
        if (deferWrite is null)
            return Write() ? PathTranslator.ToCaller(path, caller, drives) : null;
        deferWrite(() => Write());
        return PathTranslator.ToCaller(path, caller, drives);

        bool Write()
        {
            try
            {
                Directory.CreateDirectory(resultsDir);
                File.WriteAllText(path, json);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceWarning($"SwAgent.Bridge could not write {path}: {ex.Message}");
                return false;
            }
        }
    }
}
