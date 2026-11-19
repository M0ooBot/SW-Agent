using System.Diagnostics;
using System.Text.Json;
using SwAgent.Bridge.Mcp;
using Xunit;

namespace SwAgent.Bridge.Tests.Mcp;

/// <summary><c>tools.json</c> (SPEC/02 §11.4): what the shim answers with, written by the bridge at start and by <c>--write-tools-json</c>.</summary>
public sealed class ToolsJsonTests
{
    private static string Shared(string name) => Path.Combine(TestPaths.RepoRoot, "src", "Shared", name);

    internal static void AssertValid(JsonElement root, string? bridgeVersion = null)
    {
        Assert.Equal(["schema", "bridge", "writtenAt", "serverInfo", "instructions", "tools"], root.EnumerateObject().Select(p => p.Name));
        Assert.Equal(ToolsJson.Schema, root.GetProperty("schema").GetInt32());
        if (bridgeVersion is not null)
        {
            Assert.Equal(bridgeVersion, root.GetProperty("bridge").GetString());
            Assert.Equal(bridgeVersion, root.GetProperty("serverInfo").GetProperty("version").GetString());
        }
        Assert.Equal(McpSessionHost.ServerName, root.GetProperty("serverInfo").GetProperty("name").GetString());
        Assert.Equal(File.ReadAllText(Shared("mcp-instructions.md")).Trim(), root.GetProperty("instructions").GetString());
        using var shared = JsonDocument.Parse(File.ReadAllBytes(Shared("mcp-tools.json")));
        // The shared catalog as served: never the Debug-only test tools.
        Assert.True(JsonElement.DeepEquals(shared.RootElement, root.GetProperty("tools")), "tools.json's tools differ from src/Shared/mcp-tools.json");
    }

    [Fact]
    public void Its_content_is_the_shared_catalog_with_server_info_and_instructions()
    {
        using var document = JsonDocument.Parse(ToolsJson.Build("1.2.3", DateTimeOffset.UtcNow));
        AssertValid(document.RootElement, "1.2.3");
    }

    [Fact]
    public void The_instructions_are_the_shared_file()
    {
        Assert.Equal(File.ReadAllText(Shared("mcp-instructions.md")).Trim(), ToolCatalog.Instructions);
        Assert.True(ToolCatalog.Instructions.Length < 2048);
    }

    [Fact]
    public async Task Write_tools_json_writes_the_file_and_exits_before_anything_else()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempFolder();
        var path = Path.Combine(temp.Path, "sub", "tools.json");
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "SwAgent.Bridge.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "--write-tools-json", path },
        };
        using (var bridge = Process.Start(start)!)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(60));
            await bridge.WaitForExitAsync(limit.Token);
            Assert.Equal(0, bridge.ExitCode);
        }
        using var written = JsonDocument.Parse(await File.ReadAllBytesAsync(path, ct));
        AssertValid(written.RootElement);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }
}
