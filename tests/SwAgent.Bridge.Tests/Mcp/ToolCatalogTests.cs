using System.Text.Json;
using SwAgent.Bridge.Mcp;
using Xunit;

namespace SwAgent.Bridge.Tests.Mcp;

/// <summary>
/// The bridge serves src/Shared/mcp-tools.json as it is (SPEC/01 §11). The process-level comparison
/// of <c>--dump-tools</c> with the file is <see cref="Tools.SharedToolListTests"/>.
/// </summary>
public sealed class ToolCatalogTests
{
    private static string SharedToolListPath => Path.Combine(TestPaths.RepoRoot, "src", "Shared", "mcp-tools.json");

    [Fact]
    public void The_served_list_is_the_embedded_shared_file()
    {
        using var shared = JsonDocument.Parse(File.ReadAllBytes(SharedToolListPath));
        using var served = JsonDocument.Parse(ToolCatalog.Shared().ToJson());
        Assert.True(JsonElement.DeepEquals(shared.RootElement, served.RootElement));
    }

    [Fact]
    public void Every_definition_is_one_the_argument_checker_supports_and_fits_the_description_limit()
    {
        var catalog = ToolCatalog.Shared(); // CheckSchema runs for each tool
        foreach (var tool in catalog.List.Tools)
        {
            Assert.True(tool.Description!.Length < 2048, tool.Name);
            Assert.True(tool.Annotations?.ReadOnlyHint, tool.Name);
        }
        Assert.True(ToolCatalog.Instructions.Length < 2048);
    }

    [Fact]
    public void Test_sleep_is_listed_only_when_asked()
    {
        Assert.Null(ToolCatalog.Shared().Find(ToolCatalog.TestSleepTool));
        Assert.Null(ToolCatalog.ForBridge(includeTestSleep: false).Find(ToolCatalog.TestSleepTool));
        var withSleep = ToolCatalog.ForBridge(includeTestSleep: true);
        Assert.NotNull(withSleep.Find(ToolCatalog.TestSleepTool));
        Assert.Equal(ToolCatalog.Shared().List.Tools.Count + 1, withSleep.List.Tools.Count);
    }
}
