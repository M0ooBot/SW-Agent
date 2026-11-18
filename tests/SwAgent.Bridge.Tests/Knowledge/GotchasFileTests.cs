using SwAgent.Bridge.Knowledge;
using Xunit;

namespace SwAgent.Bridge.Tests.Knowledge;

/// <summary>GOTCHAS.md parsing and member matching (SPEC/01 §9) against the fixture file.</summary>
public sealed class GotchasFileTests
{
    private static readonly string FixtureText = File.ReadAllText(
        Path.Combine(TestPaths.FixturePackage, "skills", "sw-macro-database", "GOTCHAS.md"));

    private static readonly IReadOnlyList<Gotcha> Gotchas = GotchasFile.Parse(FixtureText);

    [Fact]
    public void Sections_split_on_numbered_level_two_headings()
    {
        Assert.Equal([1, 2, 3, 4, 5, 10], Gotchas.Select(g => g.Number));
        Assert.Equal("The unversioned ProgID can point at the wrong SolidWorks", Gotchas[0].Title);
        Assert.Equal("`InsertCurveFile` is on the document, not the feature manager", Gotchas[2].Title);
        Assert.StartsWith("`GetObject(, ", Gotchas[0].Text, StringComparison.Ordinal);
        Assert.EndsWith("which\nversion answered.", Gotchas[0].Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_heading_inside_a_fence_does_not_split_and_an_unnumbered_heading_ends_a_gotcha()
    {
        Assert.Contains("## 99. Not a heading inside a fence", Gotchas[1].Text, StringComparison.Ordinal);
        Assert.EndsWith("Radians for angles.", Gotchas[1].Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Not a gotcha", Gotchas[5].Text, StringComparison.Ordinal);
    }

    [Fact]
    public void CRLF_and_LF_parse_the_same()
    {
        var crlf = GotchasFile.Parse(FixtureText.Replace("\n", "\r\n", StringComparison.Ordinal));
        Assert.Equal(Gotchas.Select(g => (g.Number, g.Title, g.Text)), crlf.Select(g => (g.Number, g.Title, g.Text)));
    }

    [Theory]
    [InlineData("GetObject", new[] { 1 })]
    [InlineData("RevisionNumber", new[] { 1 })]
    [InlineData("revisionnumber", new[] { 1 })]
    [InlineData("InsertCurveFile", new[] { 3 })]
    [InlineData("GetName", new[] { 4 })]
    [InlineData("Name", new[] { 5 })]
    [InlineData("Select4", new[] { 10 })]
    [InlineData("SelectByID2", new[] { 10 })]
    [InlineData("OpenDoc6", new int[0])]
    [InlineData("InsertCurveFilePoint", new int[0])]
    [InlineData("Title", new int[0])]
    public void A_member_matches_as_a_whole_backticked_identifier_or_Interface_dot_member(string member, int[] numbers) =>
        Assert.Equal(numbers, Gotchas.Where(g => g.Mentions(member)).Select(g => g.Number));

    [Fact]
    public void A_number_used_twice_is_an_error() =>
        Assert.Throws<FormatException>(() => GotchasFile.Parse("## 1. One\n\ntext\n\n## 1. Again\n\ntext\n"));
}
