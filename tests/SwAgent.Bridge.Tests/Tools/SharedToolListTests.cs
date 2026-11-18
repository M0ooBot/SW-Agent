using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace SwAgent.Bridge.Tests.Tools;

/// <summary>
/// src/Shared/mcp-tools.json is the single source of truth for the tool definitions: the shim
/// embeds it and answers tools/list with it when no bridge runs (SPEC/01 §11), so the bridge's own
/// tools/list must be the same, tool for tool: the bridge serves the embedded file as it is, and
/// <c>--dump-tools</c> writes what it serves.
/// </summary>
/// <remarks>
/// The <c>sw_query</c> description must not depend on whether SwAgent.Kit.xml is installed
/// (SPEC/01 §3), or the dump would differ between machines; the bridge dumps its fixed text.
/// </remarks>
public sealed class SharedToolListTests
{
    private static string SharedToolListPath => Path.Combine(TestPaths.RepoRoot, "src", "Shared", "mcp-tools.json");

    [Fact]
    public async Task The_bridge_lists_exactly_the_shared_tools()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempFolder();
        var dump = Path.Combine(temp.Path, "tools.json");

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
        Assert.Equal(["tools"], dumped.RootElement.EnumerateObject().Select(p => p.Name)); // nothing besides the list
    }

    [Fact]
    public void The_shared_tool_list_is_a_tools_list_result()
    {
        using var shared = JsonDocument.Parse(File.ReadAllBytes(SharedToolListPath));
        Assert.NotEmpty(ByName(shared.RootElement));
    }

    private static Dictionary<string, JsonElement> ByName(JsonElement listResult) =>
        listResult.GetProperty("tools").EnumerateArray().ToDictionary(t => t.GetProperty("name").GetString()!, t => t.Clone(), StringComparer.Ordinal);
}
