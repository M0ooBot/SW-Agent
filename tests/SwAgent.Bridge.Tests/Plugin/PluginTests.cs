using System.Text;
using System.Text.Json;
using SwAgent.Bridge.Knowledge;
using SwAgent.Bridge.Plugin;
using SwAgent.Core;
using Xunit;

namespace SwAgent.Bridge.Tests.Plugin;

/// <summary>
/// The generated plugin (SPEC/01 §10, SPEC/03 §15), moved here from the shim's tests when the
/// generation moved into the bridge: both sides' deny hooks run the check for exactly the file tools,
/// in exec form, with no <c>onFailure</c>; the server key and the names that make the tool prefix
/// <c>mcp__plugin_sw-agent_swagent__</c>; the three skill folders; the always-list rendered; no
/// <c>{{</c> left in SW-Agent's own files. The shim's tests check the golden hooks' matcher against
/// the deny check's own tool list; tools/test-deny-hook.ps1 runs the installed hooks.
/// </summary>
public sealed class PluginTests : IClassFixture<PluginTests.Generated>
{
    private static readonly string[] FileTools = ["Read", "Edit", "MultiEdit", "Write", "NotebookEdit", "Grep"];

    private readonly Generated _generated;

    public PluginTests(Generated generated) => _generated = generated;

    public static TheoryData<string, bool> Sides => new()
    {
        { "windows", false },
        { "wsl", false },
        { "windows", true },
        { "wsl", true },
    };

    public static TheoryData<string, bool> CodexSides => new()
    {
        { "codex-windows", false },
        { "codex-wsl", false },
        { "codex-windows", true },
        { "codex-wsl", true },
    };

    [Theory]
    [MemberData(nameof(CodexSides))]
    public void Codex_marketplace_manifest_launcher_and_hook_match_the_native_client_contract(string side, bool instance)
    {
        var plugin = _generated.Plugin(side, instance);
        var marketplace = ReadJson(_generated.Side(side, instance), ".agents", "plugins", "marketplace.json");
        Assert.Equal(instance ? "sw-agent-codex-devtest" : "sw-agent-codex", marketplace.GetProperty("name").GetString());
        var entry = Assert.Single(marketplace.GetProperty("plugins").EnumerateArray());
        Assert.Equal("sw-agent", entry.GetProperty("name").GetString());
        Assert.Equal("local", entry.GetProperty("source").GetProperty("source").GetString());
        Assert.Equal("./" + Path.GetFileName(plugin), entry.GetProperty("source").GetProperty("path").GetString());

        var manifest = ReadJson(plugin, ".codex-plugin", "plugin.json");
        Assert.Equal("sw-agent", manifest.GetProperty("name").GetString());
        Assert.Equal("0.1.0+8de34d4.k2.0.0", manifest.GetProperty("version").GetString());
        Assert.Equal("./skills/", manifest.GetProperty("skills").GetString());
        Assert.Equal("./.mcp.json", manifest.GetProperty("mcpServers").GetString());
        Assert.True(manifest.GetProperty("requires_local_executor").GetBoolean());
        var server = Assert.Single(ReadJson(plugin, ".mcp.json").GetProperty("mcpServers").EnumerateObject());
        Assert.Equal("swagent", server.Name);
        var args = server.Value.GetProperty("args").EnumerateArray().Select(arg => arg.GetString()).ToArray();
        var group = Assert.Single(ReadJson(plugin, "hooks", "hooks.json").GetProperty("hooks").GetProperty("PreToolUse").EnumerateArray());
        Assert.Equal("^(Bash|apply_patch)$", group.GetProperty("matcher").GetString());
        var hook = Assert.Single(group.GetProperty("hooks").EnumerateArray());
        Assert.Equal("command", hook.GetProperty("type").GetString());
        var command = hook.GetProperty("command").GetString()!;
        string[] instanceArgs = instance ? ["--instance", Generated.Instance] : [];
        if (side == "codex-windows")
        {
            var shim = _generated.Root(instance).ShimPath;
            Assert.Equal(shim, server.Value.GetProperty("command").GetString());
            Assert.Equal(["--caller", "windows", .. instanceArgs], args);
            const string prefix = "powershell.exe -NoLogo -NoProfile -NonInteractive -EncodedCommand ";
            Assert.StartsWith(prefix, command, StringComparison.Ordinal);
            Assert.Equal($"& '{shim.Replace("'", "''", StringComparison.Ordinal)}' --codex-deny-check",
                Encoding.Unicode.GetString(Convert.FromBase64String(command[prefix.Length..])));
        }
        else
        {
            var launcher = instance ? "$HOME/.local/bin/sw-agent-shim-devtest" : "$HOME/.local/bin/sw-agent-shim";
            Assert.Equal("/bin/sh", server.Value.GetProperty("command").GetString());
            Assert.Equal(["-c", string.Join(' ', [$"exec \"{launcher}\"", .. instanceArgs])], args);
            Assert.Equal($"\"{launcher}\" --codex-deny-check", command);
        }

        The_three_skill_folders_are_present(side, instance);
        The_always_list_is_rendered(side, instance);
        No_placeholder_is_left_in_SW_Agent_s_own_files(side, instance);
    }

    [Theory]
    [MemberData(nameof(Sides))]
    public void Deny_hook_matches_exactly_the_file_tools(string side, bool instance)
    {
        var group = ClaudeHookGroup(side, instance, "Read");
        var matcher = group.GetProperty("matcher").GetString()!;
        // Letters and '|' only: Claude Code reads it as a list of exact tool names, not a regular expression.
        Assert.Matches("^[A-Za-z|]+$", matcher);
        Assert.Equal(FileTools.Order(StringComparer.Ordinal), matcher.Split('|').Order(StringComparer.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Sides))]
    public void Deny_hook_runs_the_check_in_exec_form_without_on_failure(string side, bool instance)
    {
        var group = ClaudeHookGroup(side, instance, "Read");
        var hook = Assert.Single(group.GetProperty("hooks").EnumerateArray());
        Assert.Equal("command", hook.GetProperty("type").GetString());
        Assert.Equal(30, hook.GetProperty("timeout").GetInt32());
        // No onFailure "block": a hook that cannot start must not stop every file tool (SPEC/01 §10).
        Assert.False(hook.TryGetProperty("onFailure", out _));
        var args = hook.GetProperty("args").EnumerateArray().Select(a => a.GetString()).ToArray();
        if (side == "windows")
        {
            Assert.Equal(_generated.Root(instance).ShimPath, hook.GetProperty("command").GetString());
            Assert.Equal(["--deny-check"], args);
        }
        else
        {
            Assert.Equal("sh", hook.GetProperty("command").GetString());
            Assert.Equal(["${CLAUDE_PLUGIN_ROOT}/hooks/deny-check.sh"], args);
            var script = File.ReadAllBytes(Path.Combine(_generated.Plugin(side, instance), "hooks", "deny-check.sh"));
            Assert.DoesNotContain((byte)'\r', script);
            Assert.False(script.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]));
            var shim = Generated.WslRoot(instance).Replace("'", "'\\''", StringComparison.Ordinal) + "/bin/SwAgent.Shim.exe";
            Assert.Contains($"shim='{shim}'\n", Encoding.UTF8.GetString(script), StringComparison.Ordinal);
        }
    }

    [Theory]
    [MemberData(nameof(Sides))]
    public void Generated_shell_hook_runs_the_advisory_once(string side, bool instance)
    {
        var group = ClaudeHookGroup(side, instance, "Bash");
        var hook = Assert.Single(group.GetProperty("hooks").EnumerateArray());
        Assert.Equal(5, hook.GetProperty("timeout").GetInt32());
        Assert.False(hook.TryGetProperty("onFailure", out _));
        var args = hook.GetProperty("args").EnumerateArray().Select(arg => arg.GetString()).ToArray();
        if (side == "windows")
        {
            Assert.Equal("Bash|PowerShell", group.GetProperty("matcher").GetString());
            Assert.Equal(_generated.Root(instance).ShimPath, hook.GetProperty("command").GetString());
            Assert.Equal(["--shell-warning"], args);
        }
        else
        {
            Assert.Equal("Bash", group.GetProperty("matcher").GetString());
            Assert.Equal("sh", hook.GetProperty("command").GetString());
            Assert.Equal(["${CLAUDE_PLUGIN_ROOT}/hooks/deny-check.sh", "--shell-warning"], args);
        }
    }

    private JsonElement ClaudeHookGroup(string side, bool instance, string tool) =>
        Assert.Single(ReadJson(_generated.Plugin(side, instance), "hooks", "hooks.json").GetProperty("hooks")
            .GetProperty("PreToolUse").EnumerateArray(), group =>
                group.GetProperty("matcher").GetString()!.Split('|').Contains(tool, StringComparer.Ordinal));

    [Theory]
    [MemberData(nameof(Sides))]
    public void Mcp_server_is_swagent_stating_its_caller(string side, bool instance)
    {
        var servers = ReadJson(_generated.Plugin(side, instance), ".mcp.json").GetProperty("mcpServers");
        var server = Assert.Single(servers.EnumerateObject());
        Assert.Equal("swagent", server.Name);
        var args = server.Value.GetProperty("args").EnumerateArray().Select(a => a.GetString()).ToArray();
        string[] instanceArgs = instance ? ["--instance", Generated.Instance] : [];
        if (side == "windows")
        {
            Assert.Equal(_generated.Root(instance).ShimPath, server.Value.GetProperty("command").GetString());
            Assert.Equal(["--caller", "windows", .. instanceArgs], args);
        }
        else
        {
            Assert.Equal("sh", server.Value.GetProperty("command").GetString());
            var launcher = instance ? "sw-agent-shim-" + Generated.Instance : "sw-agent-shim";
            Assert.Equal(["-c", string.Join(' ', ["exec \"$HOME/.local/bin/" + launcher + "\"", .. instanceArgs])], args);
        }
    }

    [Theory]
    [MemberData(nameof(Sides))]
    public void Plugin_and_marketplace_names_make_the_tool_prefix(string side, bool instance)
    {
        Assert.Equal("sw-agent", ReadJson(_generated.Plugin(side, instance), ".claude-plugin", "plugin.json").GetProperty("name").GetString());
        var marketplace = ReadJson(_generated.Side(side, instance), ".claude-plugin", "marketplace.json");
        Assert.Equal(instance ? "sw-agent-local-" + Generated.Instance : "sw-agent-local", marketplace.GetProperty("name").GetString());
        var entry = Assert.Single(marketplace.GetProperty("plugins").EnumerateArray());
        Assert.Equal("sw-agent", entry.GetProperty("name").GetString());
        Assert.Equal("./" + Path.GetFileName(_generated.Plugin(side, instance)), entry.GetProperty("source").GetString());
        Assert.Contains("mcp__plugin_sw-agent_swagent__", Skill(side, instance), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Sides))]
    public void The_three_skill_folders_are_present(string side, bool instance)
    {
        var skills = Path.Combine(_generated.Plugin(side, instance), "skills");

        Assert.Equal(["sw-agent", "sw-macro-contribute", "sw-macro-database"], Directory.GetDirectories(skills).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        foreach (var name in new[] { "sw-agent", "sw-macro-contribute", "sw-macro-database" })
        {
            var skill = File.ReadAllText(Path.Combine(skills, name, "SKILL.md"));
            Assert.StartsWith($"---\nname: {name}\n", skill, StringComparison.Ordinal);
        }
    }

    [Theory]
    [MemberData(nameof(Sides))]
    public void The_always_list_is_rendered(string side, bool instance)
    {
        var skill = Skill(side, instance);

        foreach (var gotcha in _generated.Package.Gotchas)
        {
            var line = $"- **G{gotcha.Number}** [{gotcha.Title}](../sw-macro-database/{gotcha.Path})";
            if (gotcha.Always)
                Assert.Contains(line + "\n", skill, StringComparison.Ordinal);
            else
                Assert.DoesNotContain($"**G{gotcha.Number}**", skill, StringComparison.Ordinal);
        }
        Assert.Contains(_generated.Package.Gotchas, g => g.Always);
        Assert.Contains("Knowledge package: SW-Macro-Database 2.0.0.", skill, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Sides))]
    public void No_placeholder_is_left_in_SW_Agent_s_own_files(string side, bool instance)
    {
        var dir = _generated.Side(side, instance);
        var own = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
            .Where(f => Golden.IsOwnFile(Path.GetRelativePath(dir, f).Replace('\\', '/')))
            .ToList();

        Assert.Contains(own, f => f.EndsWith("SKILL.md", StringComparison.Ordinal));
        Assert.All(own, f =>
        {
            var text = File.ReadAllText(f);
            Assert.DoesNotContain("{{", text, StringComparison.Ordinal);
            Assert.DoesNotContain("@SHIM@", text, StringComparison.Ordinal);
            Assert.DoesNotContain(WslTemplate.Placeholder, text, StringComparison.Ordinal);
        });
    }

    private string Skill(string side, bool instance) =>
        File.ReadAllText(Path.Combine(_generated.Plugin(side, instance), "skills", "sw-agent", "SKILL.md"));

    private static JsonElement ReadJson(string dir, params string[] parts)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine([dir, .. parts])));
        return document.RootElement.Clone();
    }

    /// <summary>Both sides generated once with the standard test package, for the default instance and a test instance.</summary>
    public sealed class Generated : IDisposable
    {
        public const string Instance = "devtest";

        private readonly PluginScratch _product = new();
        private readonly PluginScratch _test = new(Instance);

        public Generated()
        {
            _product.WriteSides(codexWindows: true, codexWsl: true);
            Package = _product.Package();
            _product.Generate(Package);
            _test.WriteSides(wslDataRoot: WslRoot(instance: true), codexWindows: true, codexWsl: true);
            _test.Generate(_test.Package());
        }

        internal KnowledgePackage Package { get; }

        public DataRoot Root(bool instance) => (instance ? _test : _product).DataRoot;

        public string Side(string side, bool instance) => (instance ? _test : _product).Side(side);

        public string Plugin(string side, bool instance) => (instance ? _test : _product).Plugin(side);

        public static string WslRoot(bool instance) => instance ? "/mnt/c/Users/test/AppData/Local/SwAgentData-" + Instance : PluginScratch.WslDataRoot;

        public void Dispose()
        {
            _product.Dispose();
            _test.Dispose();
        }
    }
}
