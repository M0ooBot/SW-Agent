using System.Text.Json;
using SwAgent.Core.Paths;
using Xunit;
using SwAgent.Extensions.Packaging;

namespace SwAgent.Bridge.Tests.Mcp;

public sealed class ExtensionArgumentPreparationTests
{
    private static readonly ToolInfo Tool = new("test_paths", "Paths", "read-only", 1, false, JsonElement.Parse("""
        {"inputSchema":{"type":"object","required":["parts","note"],"additionalProperties":false,
         "properties":{"parts":{"type":"array","items":{"$ref":"#/$defs/part"}},"note":{"type":"string"}},
         "$defs":{"part":{"type":"object","required":["file"],"properties":{"file":{"type":"string","format":"sw-path"}}}}}}
        """));

    [Theory]
    [InlineData(@"C:\models\gear.sldprt", false)]
    [InlineData("/drives/c/models/gear.sldprt", true)]
    public void Translates_only_annotated_paths(string written, bool wsl)
    {
        var input = JsonSerializer.SerializeToElement(new { parts = new[] { new { file = written } }, note = written });
        var result = ExtensionPackage.PrepareArguments(Tool, input,
            wsl ? CallerInfo.Wsl("Ubuntu", "/drives") : CallerInfo.Windows);

        Assert.True(result.Accepted);
        Assert.Empty(result.Problems);
        var arguments = Assert.IsType<JsonElement>(result.Arguments);
        Assert.Equal(@"C:\models\gear.sldprt", arguments.GetProperty("parts")[0].GetProperty("file").GetString());
        Assert.Equal(written, arguments.GetProperty("note").GetString());
        Assert.Equal(written, input.GetProperty("parts")[0].GetProperty("file").GetString());
    }

    [Theory]
    [InlineData("[]", "invalid_arguments", null)]
    [InlineData("""{"parts":[{"file":"x","file":"y"}],"note":"test"}""", "invalid_arguments", null)]
    [InlineData("""{"parts":[{"file":1}],"note":"test"}""", "schema_mismatch", null)]
    [InlineData("""{"parts":[{"file":"relative.sldprt"}],"note":"test"}""", "invalid_path", "/parts/0/file")]
    public void Reports_argument_refusals_as_data(string payload, string code, string? path)
    {
        var result = ExtensionPackage.PrepareArguments(Tool, JsonElement.Parse(payload), CallerInfo.Wsl("Ubuntu"));

        Assert.False(result.Accepted);
        Assert.Null(result.Arguments);
        var problem = Assert.Single(result.Problems);
        Assert.Equal(code, problem.Code);
        Assert.Equal(path, problem.Path);
    }

    [Fact]
    public void Bad_schema_is_distinct_from_bad_input()
    {
        var tool = Tool with { Definition = JsonElement.Parse("""{"inputSchema":{"type":42}}""") };
        var result = ExtensionPackage.PrepareArguments(tool, JsonElement.Parse("{}"), CallerInfo.Windows);

        Assert.False(result.Accepted);
        Assert.Equal("invalid_schema", Assert.Single(result.Problems).Code);
    }
}
