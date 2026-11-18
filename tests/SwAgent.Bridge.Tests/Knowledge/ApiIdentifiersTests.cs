using SwAgent.Bridge.Knowledge;
using Xunit;

namespace SwAgent.Bridge.Tests.Knowledge;

public sealed class ApiIdentifiersTests
{
    [Fact]
    public void Code_spans_follow_backtick_run_lengths() =>
        Assert.Equal(["x", "y`z", "w"], ApiIdentifiers.CodeSpans("a `x` b ``y`z`` c ``` unmatched `w`"));

    [Fact]
    public void Fenced_code_blocks_open_no_spans() =>
        Assert.Equal(["before", "after"], ApiIdentifiers.CodeSpans("`before`\n```vb\nx = `inside`\n```\n`after`"));

    [Fact]
    public void The_identifier_that_starts_each_span_is_taken() =>
        Assert.Equal(
            ["SaveAs", "IFace2.GetBox", "UseSheetScale", "Equation", "Name"],
            ApiIdentifiers.BacktickedIdentifiers("`SaveAs(path, 0, 1 | 2)` `IFace2.GetBox` `UseSheetScale = True` `Equation[i]` `(null, 3)` `0x80010105` `Name`"));

    [Fact]
    public void Interface_members_in_plain_text_are_found() =>
        Assert.Equal(
            ["Select4", "GetTitle"],
            ApiIdentifiers.QualifiedMembers("Use IEntity.Select4 here, then IModelDoc2.GetTitle. Not swApp.OpenDoc6, harness.py or a.IBody2.Name."));

    [Theory]
    [InlineData("GetTitle", "GetTitle")]
    [InlineData("IModelDoc2.GetTitle", "GetTitle")]
    [InlineData("  `IModelDoc2.GetTitle` ", "GetTitle")]
    [InlineData("_private2", "_private2")]
    public void A_member_query_is_a_member_or_Interface_dot_member(string text, string member)
    {
        Assert.True(ApiIdentifiers.TryParseMemberQuery(text, out var parsed));
        Assert.Equal(member, parsed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("a.b.c")]
    [InlineData("GetTitle()")]
    [InlineData("Get Title")]
    [InlineData("2GetTitle")]
    [InlineData("IModelDoc2.")]
    public void Anything_else_is_not_a_member_query(string? text) =>
        Assert.False(ApiIdentifiers.TryParseMemberQuery(text, out _));
}
