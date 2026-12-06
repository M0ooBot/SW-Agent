using System.Reflection;
using System.Text.Json;
using Xunit;

namespace SwAgent.Shim.Tests;

/// <summary>
/// The generated plugin's deny hooks (SPEC/01 §10, SPEC/03 §15) run the shim's check for exactly the
/// tools it reads. The bridge's PluginGenerator writes the hooks; its tests (SwAgent.Bridge.Tests,
/// Plugin/PluginTests) check the rest of its output against golden files under
/// tests/SwAgent.Bridge.Tests/Plugin/golden/, which this test reads.
/// </summary>
public sealed class PluginTests
{
    private static readonly string RepoRoot =
        typeof(PluginTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "RepoRoot").Value!;

    private static readonly string GoldenDir = Path.Combine(RepoRoot, "tests", "SwAgent.Bridge.Tests", "Plugin", "golden");

    public static TheoryData<string> Sides => new() { "windows", "wsl", "test-instance/windows", "test-instance/wsl" };

    [Theory]
    [MemberData(nameof(Sides))]
    public void Deny_hook_matches_exactly_the_tools_the_check_reads(string side)
    {
        using var hooks = JsonDocument.Parse(File.ReadAllText(Path.Combine(GoldenDir, side, "sw-agent-1", "hooks", "hooks.json")));
        var groups = hooks.RootElement.GetProperty("hooks").GetProperty("PreToolUse").EnumerateArray().ToArray();
        var group = Assert.Single(groups, group => group.GetProperty("matcher").GetString()!.StartsWith("Read|", StringComparison.Ordinal));
        var matcher = group.GetProperty("matcher").GetString()!;
        // Letters and '|' only: Claude Code reads it as a list of exact tool names, not a regular expression.
        Assert.Matches("^[A-Za-z|]+$", matcher);
        Assert.Equal(DenyCheck.FileTools.Order(StringComparer.Ordinal), matcher.Split('|').Order(StringComparer.Ordinal));
        var advisory = Assert.Single(groups, group => group.GetProperty("matcher").GetString()!.StartsWith("Bash", StringComparison.Ordinal));
        Assert.Equal(side.EndsWith("windows", StringComparison.Ordinal) ? "Bash|PowerShell" : "Bash", advisory.GetProperty("matcher").GetString());
        var command = Assert.Single(advisory.GetProperty("hooks").EnumerateArray());
        Assert.Equal("--shell-warning", command.GetProperty("args").EnumerateArray().Last().GetString());
    }

    [Theory]
    [InlineData("codex-windows")]
    [InlineData("codex-wsl")]
    [InlineData("test-instance/codex-windows")]
    [InlineData("test-instance/codex-wsl")]
    public void Codex_preserves_the_binary_guard_matcher(string side)
    {
        using var hooks = JsonDocument.Parse(File.ReadAllText(Path.Combine(GoldenDir, side, "sw-agent-1", "hooks", "hooks.json")));
        var group = Assert.Single(hooks.RootElement.GetProperty("hooks").GetProperty("PreToolUse").EnumerateArray());
        Assert.Equal("^(Bash|apply_patch)$", group.GetProperty("matcher").GetString());
    }

    [Fact]
    public void The_WSL_fallback_denies_with_the_shim_reason()
    {
        // When the Windows shim cannot run, the WSL hook script's extension check gives the same answer.
        var template = File.ReadAllLines(Path.Combine(RepoRoot, "src", "SwAgent.Shim", "wsl", "sw-agent-deny-check.sh"));
        Assert.Equal("deny='" + DenyCheck.DenyJson + "'", Assert.Single(template, line => line.StartsWith("deny='", StringComparison.Ordinal)));
        // The settings.json denial too, its apostrophes written for a single-quoted shell string.
        Assert.Equal("settings_deny='" + DenyCheck.SettingsDenyJson.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'",
            Assert.Single(template, line => line.StartsWith("settings_deny='", StringComparison.Ordinal)));
    }
}
