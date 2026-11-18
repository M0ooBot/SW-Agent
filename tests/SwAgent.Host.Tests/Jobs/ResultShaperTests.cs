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
    public void Non_ascii_text_costs_its_own_length_against_the_cap()
    {
        // Measured as written (ResultJson.Options), a Japanese name is not six characters a letter.
        var value = ReadTools.Table("many", ["name"], Enumerable.Range(0, 2_000).Select(i => new JsonArray($"押し出し{i}")), 2_000);
        var shaped = ResultShaper.Shape(value, 5_000);

        Assert.True(shaped.Truncated);
        var text = shaped.Value.ToJsonString(SwAgent.Core.ResultJson.Options);
        Assert.InRange(text.Length, 4_900, 5_000);
        Assert.Contains("押し出し0", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_cut_query_list_of_non_ascii_text_fills_its_allowance()
    {
        var value = new JsonArray([.. Enumerable.Range(0, 5_000).Select(i => (JsonNode?)$"部品{i}")]);
        var shaped = ResultShaper.ShapeQuery(value);

        Assert.True(shaped.Truncated);
        var length = shaped.Value!.ToJsonString(SwAgent.Core.ResultJson.Options).Length;
        Assert.InRange(length, ResultShaper.DefaultCapCharacters - ResultShaper.QueryEnvelopeCharacters - 20, ResultShaper.DefaultCapCharacters - ResultShaper.QueryEnvelopeCharacters);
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
