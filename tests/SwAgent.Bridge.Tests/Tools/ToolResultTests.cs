using SwAgent.Bridge.Tools;
using SwAgent.Core.Errors;
using Xunit;

namespace SwAgent.Bridge.Tests.Tools;

public sealed class ToolResultTests
{
    [Fact]
    public void A_success_starts_with_ok_and_summary_then_the_fields()
    {
        var result = ToolResult.Success("One thing.", ("id", "x"), ("count", 2), ("none", null));
        Assert.True(result.Ok);
        Assert.Null(result.Error);
        Assert.Equal("""{"ok":true,"summary":"One thing.","id":"x","count":2,"none":null}""", result.ToJsonString());
    }

    [Fact]
    public void A_list_puts_columns_and_rows_last()
    {
        var result = ToolResult.List("Two rows.", ["a", "b"], [[1, "x"], [2, null]], ("member", "m"));
        Assert.Equal("""{"ok":true,"summary":"Two rows.","member":"m","columns":["a","b"],"rows":[[1,"x"],[2,null]]}""", result.ToJsonString());
    }

    [Fact]
    public void A_row_must_have_one_value_per_column() =>
        Assert.Throws<ArgumentException>(() => ToolResult.List("Bad.", ["a", "b"], [[1]]));

    [Theory]
    [InlineData("ok")]
    [InlineData("summary")]
    [InlineData("error")]
    public void Reserved_field_names_are_refused(string name) =>
        Assert.Throws<ArgumentException>(() => ToolResult.Success("x", (name, 1)));

    [Fact]
    public void A_failure_carries_a_summary_the_wire_code_and_the_message()
    {
        var result = ToolResult.Failure(ErrorCode.NotFound, "No such entry.");
        Assert.False(result.Ok);
        Assert.Equal(ErrorCode.NotFound, result.Error);
        Assert.Equal("""{"ok":false,"summary":"not_found: No such entry.","error":{"code":"not_found","message":"No such entry."}}""", result.ToJsonString());
    }

    [Fact]
    public void A_failure_summary_is_the_first_line_of_the_message_unless_given() =>
        Assert.Equal("invalid_argument: First line.", (string?)ToolResult.Failure(ErrorCode.InvalidArgument, "First line.\r\nSecond line.").ToJson()["summary"]);

    [Fact]
    public void A_given_failure_summary_is_used() =>
        Assert.Equal("Nothing found.", (string?)ToolResult.Failure(ErrorCode.NotFound, "Long message.", "Nothing found.").ToJson()["summary"]);

    [Fact]
    public void A_summary_is_one_line()
    {
        Assert.Throws<ArgumentException>(() => ToolResult.Success("two\nlines"));
        Assert.Throws<ArgumentException>(() => ToolResult.Failure(ErrorCode.NotFound, "m", "two\nlines"));
    }

    [Fact]
    public void Text_is_not_html_escaped() =>
        Assert.Equal("""{"ok":true,"summary":"a <b> & 'c' é"}""", ToolResult.Success("a <b> & 'c' é").ToJsonString());

    [Fact]
    public void The_json_handed_out_is_a_copy()
    {
        var result = ToolResult.Success("x", ("id", "y"));
        result.ToJson()["id"] = "changed";
        Assert.Equal("y", (string?)result.ToJson()["id"]);
    }
}
