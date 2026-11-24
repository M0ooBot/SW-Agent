using System.Text;
using System.Text.Json;
using Xunit;

namespace SwAgent.Shim.Tests;

/// <summary>
/// The public tool list embedded from src/Shared/mcp-tools.json (SPEC/01 §7, §11), with effect
/// hints, descriptions under 2,048 characters and object input schemas.
/// </summary>
public sealed class ToolCatalogTests
{
    /// <summary>Public tools from SPEC/01 and SPEC/04.</summary>
    private static readonly string[] PublicTools =
    [
        "sw_status", "sw_query", "sw_run_snippet", "sw_run_script", "sw_feature_tree", "sw_references", "kit_help", "sw_changes_list", "sw_change", "sw_undo_change", "sw_cancel",
        "sw_describe_document", "sw_checkpoint_document", "sw_cleanup_change", "db_search", "db_entry", "api_status", "gotchas_for", "scripts_list",
    ];

    private static readonly ToolCatalog Catalog = ToolCatalog.LoadEmbedded();

    private static IEnumerable<JsonElement> Tools => Catalog.ListResult.GetProperty("tools").EnumerateArray();

    [Fact]
    public void Lists_exactly_the_public_tools() =>
        Assert.Equal(PublicTools.Order(StringComparer.Ordinal), Catalog.Names.Order(StringComparer.Ordinal));

    [Fact]
    public void Write_tools_have_destructive_hints_and_all_descriptions_are_within_the_limit()
    {
        foreach (var tool in Tools)
        {
            var name = tool.GetProperty("name").GetString();
            var description = tool.GetProperty("description").GetString();
            Assert.False(string.IsNullOrWhiteSpace(description), name);
            Assert.True(description!.Length < 2048, $"{name}: description is {description.Length} characters");
            var annotations = tool.GetProperty("annotations");
            var destructive = name is "sw_run_script" or "sw_run_snippet" or "sw_undo_change" or "sw_cleanup_change";
            Assert.Equal(!destructive && name != "sw_checkpoint_document", annotations.GetProperty("readOnlyHint").GetBoolean());
            if (destructive || name == "sw_checkpoint_document")
                Assert.Equal(destructive, annotations.GetProperty("destructiveHint").GetBoolean());
        }
    }

    [Fact]
    public void Every_input_schema_is_an_object_whose_required_properties_exist()
    {
        foreach (var tool in Tools)
        {
            var name = tool.GetProperty("name").GetString();
            var schema = tool.GetProperty("inputSchema");
            Assert.Equal("object", schema.GetProperty("type").GetString());
            var properties = schema.GetProperty("properties");
            Assert.Equal(JsonValueKind.Object, properties.ValueKind);
            foreach (var property in properties.EnumerateObject())
                Assert.True(property.Value.TryGetProperty("description", out _), $"{name}.{property.Name} has no description");
            if (schema.TryGetProperty("required", out var required))
            {
                foreach (var field in required.EnumerateArray())
                    Assert.True(properties.TryGetProperty(field.GetString()!, out _), $"{name}: required '{field}' is not a property");
            }
        }
    }

    [Fact]
    public void Contains_matches_names_exactly()
    {
        Assert.True(Catalog.Contains("sw_status"));
        Assert.False(Catalog.Contains("SW_STATUS"));
        Assert.False(Catalog.Contains("sw_"));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"tools":{}}""")]
    [InlineData("""{"tools":[{"inputSchema":{"type":"object"}}]}""")]
    [InlineData("""{"tools":[{"name":"","inputSchema":{"type":"object"}}]}""")]
    [InlineData("""{"tools":[{"name":"a"}]}""")]
    [InlineData("""{"tools":[{"name":"a","inputSchema":{}},{"name":"a","inputSchema":{}}]}""")]
    public void Parse_refuses_what_is_not_a_tool_list(string json) =>
        Assert.Throws<InvalidDataException>(() => ToolCatalog.Parse(Encoding.UTF8.GetBytes(json)));
}
