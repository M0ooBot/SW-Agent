using System.Text;
using System.Text.Json;
using SwAgent.Shim.Tests.Support;
using Xunit;

namespace SwAgent.Shim.Tests;

/// <summary><c>tools.json</c> as the shim reads it (SPEC/02 §11.4): validated, else the built-in answer.</summary>
public sealed class ShimCatalogTests
{
    private static string Valid(string schema = "1", string instructions = "\"From the bridge.\"") => $$"""
        {
          "schema": {{schema}},
          "bridge": "0.2.0",
          "writtenAt": "2026-11-19T10:00:00.0000000+00:00",
          "serverInfo": { "name": "sw-agent", "version": "0.2.0" },
          "instructions": {{instructions}},
          "tools": {{File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "src", "Shared", "mcp-tools.json"))}}
        }
        """;

    [Fact]
    public void A_valid_file_gives_its_server_info_instructions_and_tools()
    {
        var catalog = ShimCatalog.Parse(Encoding.UTF8.GetBytes(Valid()), "test");
        Assert.Equal("sw-agent", catalog.ServerName);
        Assert.Equal("0.2.0", catalog.ServerVersion);
        Assert.Equal("From the bridge.", catalog.Instructions);
        Assert.True(JsonElement.DeepEquals(ToolCatalog.LoadEmbedded().ListResult, catalog.Tools.ListResult));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"schema":2}""")]
    [InlineData("""{"schema":"1"}""")]
    public void A_file_without_the_schema_this_shim_reads_is_refused(string json) =>
        Assert.Throws<InvalidDataException>(() => ShimCatalog.Parse(Encoding.UTF8.GetBytes(json), "test"));

    [Fact]
    public void A_file_with_a_bad_shape_is_refused()
    {
        Assert.Throws<InvalidDataException>(() => ShimCatalog.Parse(Encoding.UTF8.GetBytes(Valid(schema: "2")), "test"));
        Assert.Throws<InvalidDataException>(() => ShimCatalog.Parse(Encoding.UTF8.GetBytes(Valid(instructions: "\"\"")), "test"));
        Assert.Throws<InvalidDataException>(() => ShimCatalog.Parse(Encoding.UTF8.GetBytes(Valid().Replace("\"inputSchema\"", "\"input\"", StringComparison.Ordinal)), "test"));
        Assert.Throws<InvalidDataException>(() => ShimCatalog.Parse("not json"u8, "test"));
    }

    [Fact]
    public void Load_falls_back_to_the_built_in_answer_and_says_why()
    {
        var folder = Path.Combine(Path.GetTempPath(), "swagent-catalog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "tools.json");
            using var log = new StringWriter();
            var missing = ShimCatalog.Load(path, "0.1.0", log);
            Assert.Equal("built in", missing.Source);
            Assert.Equal(ShimCatalog.EmbeddedInstructions, missing.Instructions);

            File.WriteAllText(path, """{"schema":7}""");
            Assert.Equal("built in", ShimCatalog.Load(path, "0.1.0", log).Source);
            Assert.Contains("schema is 7", log.ToString(), StringComparison.Ordinal);

            File.WriteAllText(path, Valid());
            var read = ShimCatalog.Load(path, "0.1.0", log);
            Assert.Equal(path, read.Source);
            Assert.Equal("From the bridge.", read.Instructions);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void The_built_in_instructions_are_the_shared_file_and_fit_the_client_limit()
    {
        var shared = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "src", "Shared", "mcp-instructions.md")).Trim();
        Assert.Equal(shared, ShimCatalog.EmbeddedInstructions);
        Assert.True(ShimCatalog.EmbeddedInstructions.Length < 2048);
    }
}
