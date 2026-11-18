using SwAgent.Bridge.Tools;
using Xunit;

namespace SwAgent.Bridge.Tests.Tools;

public sealed class ResultTextTests
{
    [Fact]
    public void Text_within_the_limit_is_unchanged()
    {
        Assert.Equal("short", ResultText.CutAtBoundary("short", 5));
        Assert.Equal("", ResultText.CutAtBoundary("", 0));
    }

    [Fact]
    public void The_cut_is_before_the_last_heading_that_fits()
    {
        var text = "# Title\n\nintro\n\n## One\n\n" + new string('a', 60) + "\n\n## Two\n\n" + new string('b', 60) + "\n";
        var cut = ResultText.CutAtBoundary(text, text.IndexOf("bbb", StringComparison.Ordinal) + 10);
        Assert.Equal(text[..text.IndexOf("## Two", StringComparison.Ordinal)], cut);
    }

    [Fact]
    public void Headings_inside_fenced_code_are_not_boundaries()
    {
        var text = "## Real\n\n" + new string('x', 30) + "\n```python\n# a comment, not a heading\nprint(1)\n```\n" + new string('y', 30);
        var cut = ResultText.CutAtBoundary(text, text.IndexOf("print", StringComparison.Ordinal) + 2);
        // "# a comment" would have been the last heading; the cut falls back to the last line end.
        Assert.Equal(text[..text.IndexOf("print(1)", StringComparison.Ordinal)], cut);
    }

    [Fact]
    public void Without_a_late_heading_the_cut_is_at_a_paragraph_break()
    {
        var text = "## Only heading\n" + new string('a', 100) + "\n\n" + new string('b', 100) + "\n\n" + new string('c', 100);
        var cut = ResultText.CutAtBoundary(text, 250);
        Assert.Equal(text[..(text.IndexOf("ccc", StringComparison.Ordinal) - 1)], cut);
    }

    [Fact]
    public void Without_a_late_paragraph_break_the_cut_is_at_a_line_end()
    {
        var text = string.Concat(Enumerable.Repeat(new string('a', 9) + "\r\n", 10));
        Assert.Equal(string.Concat(Enumerable.Repeat(new string('a', 9) + "\r\n", 4)), ResultText.CutAtBoundary(text, 50));
    }

    [Fact]
    public void A_line_end_before_half_the_allowance_is_not_used()
    {
        var text = "short\n" + new string('a', 100);
        Assert.Equal(text[..40], ResultText.CutAtBoundary(text, 40));
    }

    [Fact]
    public void Text_without_line_ends_is_cut_without_splitting_a_surrogate_pair()
    {
        Assert.Equal("abc", ResultText.CutAtBoundary("abcdef", 3));
        Assert.Equal("ab", ResultText.CutAtBoundary("ab\U0001F600cd", 3));
    }

    [Fact]
    public void Fit_keeps_the_whole_result_within_the_cap_despite_json_escaping()
    {
        var text = string.Concat(Enumerable.Range(0, 400).Select(i => $"## H{i}\n\"quoted\" \\ text\n\n"));
        var (result, truncated) = ResultText.Fit(text, (t, cut) => ToolResult.Success(cut ? "Cut." : "Whole.", ("text", t)), 2_000);

        Assert.True(truncated);
        var json = result.ToJsonString();
        Assert.True(json.Length <= 2_000, $"{json.Length} characters");
        var shown = (string)result.ToJson()["text"]!;
        Assert.StartsWith(shown, text, StringComparison.Ordinal);
        Assert.StartsWith("## H", text[shown.Length..], StringComparison.Ordinal);
    }

    [Fact]
    public void Fit_leaves_a_result_within_the_cap_alone()
    {
        var (result, truncated) = ResultText.Fit("small", (t, cut) => ToolResult.Success(cut ? "Cut." : "Whole.", ("text", t)));
        Assert.False(truncated);
        Assert.Equal("small", (string?)result.ToJson()["text"]);
    }
}
