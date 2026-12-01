using System.Text.Json.Nodes;
using SwAgent.Core;

namespace SwAgent.Host.Jobs;

/// <summary>A query's value after the size cap.</summary>
/// <param name="Value">What the agent sees inline (JSON null is null).</param>
/// <param name="Truncated">Whether the value (an array) was cut; the full value then goes to the results file.</param>
internal sealed record ShapedQueryValue(JsonNode? Value, bool Truncated);

/// <summary>A tool's value after the size cap.</summary>
/// <param name="Value">What the agent sees inline.</param>
/// <param name="Truncated">Whether rows were cut; the full value then goes to the results file.</param>
internal sealed record ShapedResult(JsonObject Value, bool Truncated);

/// <summary>
/// The size cap on results (DESIGN.md §10.1): past 20,000 characters of JSON (measured as written,
/// with <see cref="ResultJson.Options"/>) the rows of a
/// <c>{columns, rows}</c> list are cut, keeping valid JSON and the first rows that fit; the
/// caller writes the full value to <c>results\&lt;jobId&gt;.json</c> and returns its path.
/// </summary>
internal static class ResultShaper
{
    /// <summary>The default cap: 20,000 characters.</summary>
    public const int DefaultCapCharacters = ResultJson.CapCharacters;

    /// <summary>
    /// Room left in the cap for what the bridge puts around a query's value (<c>ok</c>, the summary,
    /// <c>truncated</c>, <c>fullResultPath</c>), so a cut value is not cut again there.
    /// </summary>
    public const int QueryEnvelopeCharacters = 1_000;

    /// <summary>
    /// Applies the cap to a query's value (SPEC/01 §7.1, §8.2 'Run'): an array over the cap is cut
    /// to its first elements that fit, leaving room for the result's envelope, and is truncated (the
    /// caller writes it in full to <c>results\&lt;jobId&gt;.json</c>). Any other value is sent whole:
    /// when it is over the cap, the bridge's cut reduces the result to its summary and writes the
    /// whole result itself.
    /// </summary>
    /// <param name="value">The full value; not changed.</param>
    /// <param name="capCharacters">The cap in characters of compact JSON.</param>
    /// <returns>The value to send, and whether it was cut.</returns>
    public static ShapedQueryValue ShapeQuery(JsonNode? value, int capCharacters = DefaultCapCharacters)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capCharacters, QueryEnvelopeCharacters + 2);
        if (value is not JsonArray items || items.ToJsonString(ResultJson.Options).Length <= capCharacters)
            return new ShapedQueryValue(value, false);

        var allowance = capCharacters - QueryEnvelopeCharacters;
        var kept = new JsonArray();
        var size = 2; // []
        foreach (var item in items)
        {
            var cost = (item?.ToJsonString(ResultJson.Options).Length ?? 4) + (kept.Count > 0 ? 1 : 0);
            if (size + cost > allowance)
                break;
            kept.Add(item?.DeepClone());
            size += cost;
        }
        return new ShapedQueryValue(kept, true);
    }

    /// <summary>Applies the cap to a tool's value.</summary>
    /// <param name="value">The full value; not changed.</param>
    /// <param name="capCharacters">The cap in characters of compact JSON.</param>
    /// <returns>The value to show, and whether rows were cut.</returns>
    public static ShapedResult Shape(JsonObject value, int capCharacters = DefaultCapCharacters)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentOutOfRangeException.ThrowIfLessThan(capCharacters, 1);
        var text = value.ToJsonString(ResultJson.Options);
        if (text.Length <= capCharacters || value["rows"] is not JsonArray rows || rows.Count == 0)
            return new ShapedResult(value, false);

        // The value without rows, then as many rows as fit: each costs its own JSON and a comma.
        var shown = (JsonObject)value.DeepClone();
        var kept = new JsonArray();
        shown["rows"] = kept;
        var size = shown.ToJsonString(ResultJson.Options).Length;
        foreach (var row in rows)
        {
            var rowText = row?.ToJsonString(ResultJson.Options) ?? "null";
            var cost = rowText.Length + (kept.Count > 0 ? 1 : 0);
            if (size + cost > capCharacters)
                break;
            kept.Add(row?.DeepClone());
            size += cost;
        }
        return new ShapedResult(shown, true);
    }
}
