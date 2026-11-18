using System.Text.Json.Nodes;

namespace SwAgent.Host.Jobs;

/// <summary>A tool's value after the size cap.</summary>
/// <param name="Value">What the agent sees inline.</param>
/// <param name="Truncated">Whether rows were cut; the full value then goes to the results file.</param>
internal sealed record ShapedResult(JsonObject Value, bool Truncated);

/// <summary>
/// The size cap on results (DESIGN.md §10.1): past 20,000 characters of JSON the rows of a
/// <c>{columns, rows}</c> list are cut, keeping valid JSON and the first rows that fit; the
/// caller writes the full value to <c>results\&lt;jobId&gt;.json</c> and returns its path.
/// </summary>
internal static class ResultShaper
{
    /// <summary>The default cap: 20,000 characters.</summary>
    public const int DefaultCapCharacters = 20_000;

    /// <summary>Applies the cap to a tool's value.</summary>
    /// <param name="value">The full value; not changed.</param>
    /// <param name="capCharacters">The cap in characters of compact JSON.</param>
    /// <returns>The value to show, and whether rows were cut.</returns>
    public static ShapedResult Shape(JsonObject value, int capCharacters = DefaultCapCharacters)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentOutOfRangeException.ThrowIfLessThan(capCharacters, 1);
        var text = value.ToJsonString();
        if (text.Length <= capCharacters || value["rows"] is not JsonArray rows || rows.Count == 0)
            return new ShapedResult(value, false);

        // The value without rows, then as many rows as fit: each costs its own JSON and a comma.
        var shown = (JsonObject)value.DeepClone();
        var kept = new JsonArray();
        shown["rows"] = kept;
        var size = shown.ToJsonString().Length;
        foreach (var row in rows)
        {
            var rowText = row?.ToJsonString() ?? "null";
            var cost = rowText.Length + (kept.Count > 0 ? 1 : 0);
            if (size + cost > capCharacters)
                break;
            kept.Add(row?.DeepClone());
            size += cost;
        }
        return new ShapedResult(shown, true);
    }
}
