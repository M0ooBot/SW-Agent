using System.Diagnostics;
using System.Text.Json;
using SwAgent.Bridge.Mcp;
using Xunit;

namespace SwAgent.Bridge.Tests.Mcp;

/// <summary>
/// The bridge serves src/Shared/mcp-tools.json as it is (SPEC/01 §11): the dump is what tools/list
/// answers, and it equals the shared file tool for tool. (SharedToolListTests on phaseA-shim makes the
/// same comparison; when that branch merges, its Skip comes off and this process test can go.)
/// </summary>
public sealed class ToolCatalogTests
{
    private static string SharedToolListPath => Path.Combine(TestPaths.RepoRoot, "src", "Shared", "mcp-tools.json");

    [Fact]
    public async Task Dump_tools_writes_exactly_the_shared_tool_list()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempFolder();
        var dump = Path.Combine(temp.Path, "out", "tools.json");
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "SwAgent.Bridge.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "--dump-tools", dump },
        };
        using (var bridge = Process.Start(start)!)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(60));
            await bridge.WaitForExitAsync(limit.Token);
            Assert.Equal(0, bridge.ExitCode);
        }

        using var shared = JsonDocument.Parse(await File.ReadAllBytesAsync(SharedToolListPath, ct));
        using var dumped = JsonDocument.Parse(await File.ReadAllBytesAsync(dump, ct));
        var expected = ByName(shared.RootElement);
        var actual = ByName(dumped.RootElement);
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), actual.Keys.Order(StringComparer.Ordinal));
        foreach (var (name, tool) in expected)
            Assert.True(JsonElement.DeepEquals(tool, actual[name]), $"Tool {name} differs.\nShared: {tool}\nBridge: {actual[name]}");
        Assert.Equal(["tools"], dumped.RootElement.EnumerateObject().Select(p => p.Name));
    }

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

    private static Dictionary<string, JsonElement> ByName(JsonElement listResult) =>
        listResult.GetProperty("tools").EnumerateArray().ToDictionary(t => t.GetProperty("name").GetString()!, t => t.Clone(), StringComparer.Ordinal);
}
