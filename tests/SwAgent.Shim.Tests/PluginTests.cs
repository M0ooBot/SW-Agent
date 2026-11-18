using System.Text.Json;
using Xunit;

namespace SwAgent.Shim.Tests;

/// <summary>
/// The Claude Code plugin source, plugin/ (SPEC/01 §10): both builds' deny hooks run the shim's check
/// for exactly the tools it reads, in exec form, and the names that make the tool prefix
/// mcp__plugin_sw-agent_swagent__ stay put. tools/dev-install.ps1 fills in the paths;
/// tools/test-deny-hook.ps1 runs the installed hooks.
/// </summary>
public sealed class PluginTests
{
    private static readonly string PluginDir = Path.Combine(FindRepoRoot(), "plugin");

    public static TheoryData<string> Sides => new() { "windows", "wsl" };

    [Theory]
    [MemberData(nameof(Sides))]
    public void Deny_hook_matches_exactly_the_tools_the_check_reads(string side)
    {
        var group = Assert.Single(ReadJson(side, "sw-agent", "hooks", "hooks.json").GetProperty("hooks").GetProperty("PreToolUse").EnumerateArray());
        var matcher = group.GetProperty("matcher").GetString()!;
        // Letters and '|' only: Claude Code reads it as a list of exact tool names, not a regular expression.
        Assert.Matches("^[A-Za-z|]+$", matcher);
        Assert.Equal(DenyCheck.FileTools.Order(StringComparer.Ordinal), matcher.Split('|').Order(StringComparer.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Sides))]
    public void Deny_hook_runs_the_check_in_exec_form_without_on_failure(string side)
    {
        var group = Assert.Single(ReadJson(side, "sw-agent", "hooks", "hooks.json").GetProperty("hooks").GetProperty("PreToolUse").EnumerateArray());
        var hook = Assert.Single(group.GetProperty("hooks").EnumerateArray());
        Assert.Equal("command", hook.GetProperty("type").GetString());
        // No onFailure "block": a hook that cannot start must not stop every file tool (SPEC/01 §10).
        Assert.False(hook.TryGetProperty("onFailure", out _));
        var args = hook.GetProperty("args").EnumerateArray().Select(a => a.GetString()).ToArray();
        if (side == "windows")
        {
            Assert.Equal(["--deny-check"], args);
        }
        else
        {
            Assert.Equal("sh", hook.GetProperty("command").GetString());
            Assert.Equal(["${CLAUDE_PLUGIN_ROOT}/hooks/deny-check.sh"], args);
        }
    }

    [Theory]
    [MemberData(nameof(Sides))]
    public void Mcp_server_is_swagent_stating_its_caller(string side)
    {
        var servers = ReadJson(side, "sw-agent", ".mcp.json").GetProperty("mcpServers");
        var server = Assert.Single(servers.EnumerateObject());
        Assert.Equal("swagent", server.Name);
        var args = server.Value.GetProperty("args").EnumerateArray().Select(a => a.GetString()).ToArray();
        if (side == "windows")
        {
            Assert.Equal(["--caller", "windows"], args);
        }
        else
        {
            Assert.Equal("sh", server.Value.GetProperty("command").GetString());
            Assert.Equal(["-c", "exec \"$HOME/.local/bin/sw-agent-shim\""], args);
        }
    }

    [Fact]
    public void Plugin_and_marketplace_names_make_the_tool_prefix()
    {
        Assert.Equal("sw-agent", ReadJson("common", "sw-agent", ".claude-plugin", "plugin.json").GetProperty("name").GetString());
        var marketplace = ReadJson("common", ".claude-plugin", "marketplace.json");
        Assert.Equal("sw-agent-local", marketplace.GetProperty("name").GetString());
        var entry = Assert.Single(marketplace.GetProperty("plugins").EnumerateArray());
        Assert.Equal("sw-agent", entry.GetProperty("name").GetString());
        Assert.Equal("./sw-agent", entry.GetProperty("source").GetString());
        var skill = File.ReadAllText(Path.Combine(PluginDir, "common", "sw-agent", "skills", "sw-agent", "SKILL.md"));
        Assert.Contains("mcp__plugin_sw-agent_swagent__", skill, StringComparison.Ordinal);
    }

    private static JsonElement ReadJson(params string[] parts)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine([PluginDir, .. parts])));
        return document.RootElement.Clone();
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "SwAgent.sln")))
                return dir.FullName;
        }
        throw new InvalidOperationException($"No SwAgent.sln above {AppContext.BaseDirectory}.");
    }
}
