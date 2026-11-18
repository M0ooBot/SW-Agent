using System.Text.Json.Nodes;
using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>The 20,000-character cap: rows are cut, the JSON stays valid (DESIGN.md §10.1).</summary>
public sealed class ResultShaperTests
{
    [Fact]
    public void A_value_under_the_cap_is_untouched()
    {
        var value = Table(10);
        var shaped = ResultShaper.Shape(value);
        Assert.False(shaped.Truncated);
        Assert.Same(value, shaped.Value);
    }

    [Fact]
    public void Rows_past_the_cap_are_cut_and_the_rest_fits()
    {
        var value = Table(2_000);
        var shaped = ResultShaper.Shape(value, 5_000);

        Assert.True(shaped.Truncated);
        var text = shaped.Value.ToJsonString();
        Assert.InRange(text.Length, 4_900, 5_000);
        var rows = shaped.Value["rows"]!.AsArray();
        Assert.True(rows.Count is > 0 and < 2_000);
        Assert.Equal(2_000, (int)shaped.Value["total"]!);
        Assert.Equal(value["rows"]![rows.Count - 1]!.ToJsonString(), rows[^1]!.ToJsonString()); // the first rows, in order
        Assert.Equal(2_000, value["rows"]!.AsArray().Count); // the full value is left for the results file
        Assert.NotNull(JsonNode.Parse(text));
    }

    [Fact]
    public void A_big_value_without_rows_is_left_whole()
    {
        var value = new JsonObject { ["summary"] = new string('x', 30_000) };
        Assert.False(ResultShaper.Shape(value).Truncated);
    }

    private static JsonObject Table(int rows) => ReadTools.Table(
        $"{rows} features in a.SLDPRT",
        ["name", "type", "suppressed", "error"],
        Enumerable.Range(0, rows).Select(i => new JsonArray($"Feature{i}", "Extrusion", false, 0)),
        rows);
}
