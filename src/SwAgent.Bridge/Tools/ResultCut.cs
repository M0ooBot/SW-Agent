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
    /// <returns>The result to send: <paramref name="result"/> itself when it fits.</returns>
    public ToolResult Apply(ToolResult result, string fileName, CallerInfo caller)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(caller);
        var whole = result.ToJsonString();
        if (!result.Ok || whole.Length <= capCharacters)
            return result;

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
            var noun = listKey == "rows" ? "rows" : "items";
            var index = fields.FindIndex(f => f.Key == listKey);
            // Measure with the longest suffix the cut can give, so the final summary always fits.
            var widest = Suffix(items.Count, items.Count, noun);
            var kept = new JsonArray();
            fields[index] = (listKey, kept);
            var size = Build(summary + widest, fields, fullPath).ToJsonString().Length;
            foreach (var item in items)
            {
                var cost = (item?.ToJsonString(ToolResult.WireOptions).Length ?? 4) + (kept.Count > 0 ? 1 : 0);
                if (size + cost > capCharacters)
                    break;
                kept.Add(item?.DeepClone());
                size += cost;
            }
            var cut = Build(summary + Suffix(kept.Count, items.Count, noun), fields, fullPath);
            if (cut.ToJsonString().Length <= capCharacters)
                return cut;
        }

        var note = string.Create(CultureInfo.InvariantCulture, $" The result is {whole.Length} characters, over the {capCharacters}-character cap; the whole result is at fullResultPath.");
        if (body["changeId"] is JsonValue)
        {
            var kept = fields.Where(field => field.Key is "changeId" or "outcome" or "actDispatched" or "writeContract" or
                "recoveryPolicy" or "recoveryGuarantee" or "checkpointId" or "stage" or "undo" or "queueReceipt");
            var cut = Build(summary + note, kept, fullPath);
            if (cut.ToJsonString().Length <= capCharacters)
                return cut;
        }
        var essential = fields.Where(field => field.Key == "contributable");
        var withObservation = fields.Where(field => field.Key == "contributable" ||
            field is { Key: "observation", Value: JsonObject observation } && observation["stateToken"] is JsonValue);
        var withReceipt = Build(summary + note, withObservation.Concat(fields.Where(field => field.Key == "queueReceipt")), fullPath);
        if (withReceipt.ToJsonString().Length <= capCharacters)
            return withReceipt;
        var observed = Build(summary + note, withObservation, fullPath);
        return observed.ToJsonString().Length <= capCharacters ? observed : Build(summary + note, essential, fullPath);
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
