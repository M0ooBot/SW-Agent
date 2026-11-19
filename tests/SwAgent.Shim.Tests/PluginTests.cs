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
    private static readonly string GoldenDir = Path.Combine(
        typeof(PluginTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "RepoRoot").Value!,
        "tests", "SwAgent.Bridge.Tests", "Plugin", "golden");

    public static TheoryData<string> Sides => new() { "windows", "wsl", "test-instance/windows", "test-instance/wsl" };

    [Theory]
    [MemberData(nameof(Sides))]
    public void Deny_hook_matches_exactly_the_tools_the_check_reads(string side)
    {
        using var hooks = JsonDocument.Parse(File.ReadAllText(Path.Combine(GoldenDir, side, "sw-agent-1", "hooks", "hooks.json")));
        var group = Assert.Single(hooks.RootElement.GetProperty("hooks").GetProperty("PreToolUse").EnumerateArray());
        var matcher = group.GetProperty("matcher").GetString()!;
        // Letters and '|' only: Claude Code reads it as a list of exact tool names, not a regular expression.
        Assert.Matches("^[A-Za-z|]+$", matcher);
        Assert.Equal(DenyCheck.FileTools.Order(StringComparer.Ordinal), matcher.Split('|').Order(StringComparer.Ordinal));
    }
}
