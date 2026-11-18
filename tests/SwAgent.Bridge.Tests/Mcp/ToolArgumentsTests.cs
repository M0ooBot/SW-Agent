using System.Text.Json;
using SwAgent.Bridge.Mcp;
using Xunit;

namespace SwAgent.Bridge.Tests.Mcp;

/// <summary>Arguments are checked against the shared definitions (src/Shared/mcp-tools.json).</summary>
public sealed class ToolArgumentsTests
{
    private static readonly ToolCatalog Catalog = ToolCatalog.Shared();

    private static ToolArguments Bind(string tool, string json) =>
        ToolArguments.Bind(Catalog.Find(tool)!, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));

    [Fact]
    public void Defaults_come_from_the_schema()
    {
        var args = Bind("sw_feature_tree", """{"file":"C:\\a.sldprt"}""");
        Assert.Equal("summary", args.String("detail"));
        Assert.Equal(45, Bind("sw_change", """{"id":"j_x"}""").Int("waitSeconds", 0));
        Assert.Equal(5, Bind("db_search", """{"query":"x"}""").Int("k", 0));
        Assert.False(Bind("sw_references", """{"file":"/mnt/c/a.sldasm"}""").Bool("search", true));
    }

    [Fact]
    public void The_payload_holds_only_what_the_call_gave()
    {
        var payload = Bind("sw_references", """{"file":"/mnt/c/a.sldasm","traverse":"all","search":null}""").ToPayload();
        Assert.Equal("""{"file":"/mnt/c/a.sldasm","traverse":"all"}""", payload.GetRawText());
    }

    [Theory]
    [InlineData("sw_feature_tree", "{}", "'file' is required")]
    [InlineData("sw_feature_tree", """{"file":"a","depth":3}""", "unknown argument 'depth'")]
    [InlineData("sw_feature_tree", """{"file":3}""", "'file' must be a string")]
    [InlineData("sw_feature_tree", """{"file":"a","detail":"all"}""", "'detail' must be one of")]
    [InlineData("sw_query", """{"code":"1","timeoutSeconds":301}""", "at most 300")]
    [InlineData("sw_query", """{"code":"1","timeoutSeconds":0}""", "at least 1")]
    [InlineData("sw_query", """{"code":"1","timeoutSeconds":1.5}""", "whole number")]
    [InlineData("sw_references", """{"file":"a","search":"yes"}""", "true or false")]
    [InlineData("gotchas_for", """{"members":["a",1]}""", "array of strings")]
    [InlineData("db_search", """{"k":3}""", "'query' is required")]
    [InlineData("sw_status", """{"x":1}""", "It takes: no arguments")]
    public void Arguments_outside_the_definition_are_refused_by_name(string tool, string json, string expected)
    {
        var ex = Assert.Throws<ToolArgumentException>(() => Bind(tool, json));
        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
        Assert.StartsWith(tool + ":", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Text_longer_than_max_length_is_refused()
    {
        var ex = Assert.Throws<ToolArgumentException>(() => Bind("db_search", JsonSerializer.Serialize(new { query = new string('a', 2001) })));
        Assert.Contains("at most 2000", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_call_without_arguments_is_an_empty_object()
    {
        var args = ToolArguments.Bind(Catalog.Find("scripts_list")!, null);
        Assert.Equal("{}", args.ToPayload().GetRawText());
    }
}
