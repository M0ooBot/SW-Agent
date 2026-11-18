using SwAgent.Bridge.Knowledge;
using Xunit;

namespace SwAgent.Bridge.Tests.Knowledge;

/// <summary>API-LEDGER.md parsing (SPEC/01 §9, §13) against the fixture ledger, which has every edge.</summary>
public sealed class ApiLedgerTests
{
    private static readonly string FixtureText = File.ReadAllText(
        Path.Combine(TestPaths.FixturePackage, "skills", "sw-macro-database", "API-LEDGER.md"));

    private static readonly ApiLedger Ledger = ApiLedger.Parse(FixtureText);

    [Fact]
    public void The_fixture_keeps_its_CRLF_line_ends() =>
        Assert.Contains("\r\n", FixtureText, StringComparison.Ordinal);

    [Fact]
    public void CRLF_and_LF_parse_the_same()
    {
        var lf = ApiLedger.Parse(FixtureText.Replace("\r\n", "\n", StringComparison.Ordinal));
        Assert.Equal(Describe(lf), Describe(Ledger));
        Assert.DoesNotContain(Ledger.Rows, r => r.Member.Contains('\r', StringComparison.Ordinal) || r.Status.Contains('\r', StringComparison.Ordinal));
    }

    [Fact]
    public void Only_tables_under_a_section_with_a_delimiter_row_are_read()
    {
        Assert.Equal(12, Ledger.Rows.Count);
        Assert.Empty(Ledger.Find("BeforeAnySection"));
        Assert.Empty(Ledger.Find("NotInATable"));
        Assert.Empty(Ledger.Find("sgCOINCIDENT"));
    }

    [Theory]
    [InlineData("| `A` | x \\| y | Verified |", new[] { "`A`", "x | y", "Verified" })]
    [InlineData("|a|b|", new[] { "a", "b" })]
    [InlineData("  | a |  | c |  ", new[] { "a", "", "c" })]
    [InlineData("| a | ends with an escaped pipe \\|", new[] { "a", "ends with an escaped pipe |" })]
    public void Rows_split_on_unescaped_pipes(string line, string[] cells) =>
        Assert.Equal(cells, ApiLedger.SplitRow(line));

    [Fact]
    public void An_escaped_pipe_stays_in_its_cell()
    {
        var plane = Assert.Single(Ledger.Find("InsertRefPlane"));
        Assert.Equal("`InsertRefPlane(8 | 256, d, 0, 0, 0, 0)`", plane.Member);
        Assert.Equal("Plane at a distance, flipped", plane.Purpose);
        Assert.Equal("Verified, SW 2026 (34.0.0)", plane.Status);

        var history = Assert.Single(Ledger.Find("VersionHistory"));
        Assert.Equal("Saved versions of a closed file, `11000[2018/134] | 14000[2021/85]`", history.Purpose);
        Assert.Equal("Verified, SW 2026 SP1.1", history.Status);
    }

    [Fact]
    public void Every_backticked_identifier_in_a_multi_member_cell_is_indexed()
    {
        var close = Assert.Single(Ledger.Find("CloseDoc"));
        Assert.Same(close, Assert.Single(Ledger.Find("QuitDoc")));
        Assert.Equal("`CloseDoc(title)` / `QuitDoc(title)` on an assembly with unsaved changes", close.Member);

        var transform = Assert.Single(Ledger.Find("Transform"));
        Assert.Same(transform, Assert.Single(Ledger.Find("ArrayData")));
        Assert.Single(Ledger.Find("CommandInProgress"));
    }

    [Fact]
    public void Matching_is_on_the_whole_member_part_ignoring_case()
    {
        Assert.Equal("`GetTitle`", Assert.Single(Ledger.Find("gettitle")).Member);
        Assert.Equal("`GetTitle2`", Assert.Single(Ledger.Find("GETTITLE2")).Member);
        Assert.Empty(Ledger.Find("Title"));
        Assert.Empty(Ledger.Find("Name"));
        Assert.Equal("`IFace2.GetBox`", Assert.Single(Ledger.Find("GetBox")).Member);
        Assert.Empty(Ledger.Find("IFace2"));
    }

    [Fact]
    public void The_On_column_is_read_where_the_table_has_it()
    {
        var point = Assert.Single(Ledger.Find("GetPoint"));
        Assert.Equal("IVertex, IRefPoint", point.On);
        Assert.Equal("Geometry interrogation", point.Section);
        Assert.Equal("A point's coordinates, in metres", point.Purpose);
        Assert.Equal("Verified", point.Status);

        Assert.Null(Assert.Single(Ledger.Find("GetTitle")).On);
    }

    [Fact]
    public void The_header_row_names_the_columns_and_headings_name_the_sections()
    {
        var text = Assert.Single(Ledger.Find("GetText"));
        Assert.Equal("INote, IAnnotation and ICenterMark (drawing annotations)", text.Section);
        Assert.Equal("Unverified", text.Status);
        Assert.Equal("The note's text, `a | b`", text.Purpose);
        Assert.Equal("ISldWorks (the application)", Assert.Single(Ledger.Find("RevisionNumber")).Section);
    }

    private static string[] Describe(ApiLedger ledger) =>
        [.. ledger.Rows.Select(r => string.Join(" ¦ ", r.Section, r.Member, r.Status, r.Purpose, r.On ?? "-", string.Join(",", r.Members)))];
}
