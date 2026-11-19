using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SwAgent.Bridge.Knowledge;
using SwAgent.Bridge.Plugin;
using SwAgent.Tests.Shared;
using Xunit;

namespace SwAgent.Bridge.Tests.Plugin;

/// <summary>
/// The plugin generator (SPEC/03 §15, §18.1): golden outputs for the Windows and WSL sides and a test
/// instance, the plugin version, the package's skills, generate.json, refusal without the ownership
/// marker, a failed swap leaving the old side, and the stale check.
/// </summary>
public sealed partial class PluginGeneratorTests
{
    [Fact]
    public void The_Windows_and_WSL_sides_equal_their_golden_outputs()
    {
        using var scratch = new PluginScratch();
        scratch.WriteSides();
        scratch.Generate(scratch.Package());

        Golden.Check("windows", scratch.Side("windows"), scratch.DataRoot);
        Golden.Check("wsl", scratch.Side("wsl"), scratch.DataRoot);
    }

    [Fact]
    public void A_test_instance_equals_its_golden_output()
    {
        using var scratch = new PluginScratch("devtest");
        scratch.WriteSides(wslDataRoot: "/mnt/c/Users/test/AppData/Local/SwAgentData-devtest");
        scratch.Generate(scratch.Package());

        Golden.Check("test-instance/windows", scratch.Side("windows"), scratch.DataRoot);
        Golden.Check("test-instance/wsl", scratch.Side("wsl"), scratch.DataRoot);
    }

    [Fact]
    public void The_package_skill_folders_are_copied_byte_for_byte()
    {
        using var scratch = new PluginScratch();
        scratch.WriteSides();
        var package = scratch.Package();
        scratch.Generate(package);

        foreach (var side in new[] { "windows", "wsl" })
        {
            var skills = Path.Combine(scratch.Side(side), "sw-agent");
            var copied = Directory.EnumerateFiles(Path.Combine(skills, "skills"), "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(skills, f).Replace('\\', '/'))
                .Where(f => !Golden.IsOwnFile("sw-agent/" + f))
                .Order(StringComparer.Ordinal);
            var listed = package.Files.Select(f => f.Path)
                .Where(p => PluginGenerator.PackageSkillFolders.Any(folder => p.StartsWith(folder, StringComparison.Ordinal)))
                .Order(StringComparer.Ordinal)
                .ToList();
            Assert.Equal(listed, copied);
            Assert.Contains("skills/sw-macro-contribute/SKILL.md", listed);
            Assert.All(listed, p => Assert.Equal(
                File.ReadAllBytes(Path.Combine(package.Root, p)),
                File.ReadAllBytes(Path.Combine(skills, p))));
        }
    }

    [Fact]
    public void The_always_list_links_resolve_to_the_copied_gotchas()
    {
        using var scratch = new PluginScratch();
        scratch.WriteSides();
        var package = scratch.Package();
        scratch.Generate(package);

        var skillDir = Path.Combine(scratch.Side("windows"), "sw-agent", "skills", "sw-agent");
        var skill = File.ReadAllText(Path.Combine(skillDir, "SKILL.md"));
        var links = MarkdownLink().Matches(skill).Select(m => m.Groups["target"].Value).ToList();
        Assert.Equal(package.Gotchas.Where(g => g.Always).Select(g => "../sw-macro-database/" + g.Path), links);
        Assert.All(links, link => Assert.True(File.Exists(Path.GetFullPath(Path.Combine(skillDir, link))), link));
        Assert.Contains("SW-Macro-Database 2.0.0.", skill, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_a_package_the_skill_says_so_and_no_package_skills_are_copied()
    {
        using var scratch = new PluginScratch();
        scratch.WriteSides();
        scratch.Generate(null);

        foreach (var side in new[] { "windows", "wsl" })
        {
            var plugin = Path.Combine(scratch.Side(side), "sw-agent");
            var skill = File.ReadAllText(Path.Combine(plugin, "skills", "sw-agent", "SKILL.md"));
            Assert.Contains(SkillTemplate.NoPackageAlways, skill, StringComparison.Ordinal);
            Assert.Contains("SW-Macro-Database " + SkillTemplate.NoPackage + ".", skill, StringComparison.Ordinal);
            Assert.Equal(["sw-agent"], Directory.GetDirectories(Path.Combine(plugin, "skills")).Select(Path.GetFileName));
            Assert.Equal("0.1.0+8de34d4", PluginVersionOf(scratch.Side(side)));
            Assert.Equal(new PluginStamp(PluginScratch.BridgeVersion, null, PluginGenerator.Format), PluginGenerator.ReadStamp(Path.Combine(scratch.Side(side), PluginGenerator.StampFileName)));
        }
    }

    [Fact]
    public void A_package_without_the_contribute_skill_fails_the_side_and_keeps_the_old_one()
    {
        using var scratch = new PluginScratch();
        scratch.WriteSides(wslDataRoot: null);
        scratch.Generate(null);
        var dir = TestPackageBuilder.Standard("2.0.0").WriteFolder(scratch.DataRoot.SkillsVersionDir("2.0.0"));
        Directory.Delete(Path.Combine(dir, "skills", "sw-macro-contribute"), recursive: true);
        var packageJsonPath = Path.Combine(dir, "package.json");
        var packageJson = JsonNode.Parse(File.ReadAllText(packageJsonPath))!.AsObject();
        var files = packageJson["files"]!.AsArray();
        foreach (var file in files.Where(f => f!["path"]!.GetValue<string>().StartsWith("skills/sw-macro-contribute/", StringComparison.Ordinal)).ToList())
            files.Remove(file);
        File.WriteAllText(packageJsonPath, packageJson.ToJsonString());

        var result = scratch.Generator.GenerateSides(scratch.DataRoot, KnowledgePackage.Load(dir));

        var side = Assert.Single(result.Sides);
        Assert.Equal(PluginSideOutcome.Failed, side.Outcome);
        Assert.Contains("skills/sw-macro-contribute/", side.Detail, StringComparison.Ordinal);
        Assert.Equal("0.1.0+8de34d4", PluginVersionOf(scratch.Side("windows")));
        Assert.False(Directory.Exists(scratch.Side("windows") + ".staging"));
        Assert.True(scratch.Log.Has("plugin.failed"));
    }

    [Theory]
    [InlineData("0.1.0+8de34d4b9c0a1f2e3d4c5b6a7980f1e2d3c4b5a6", "2.0.0", "0.1.0+8de34d4.k2.0.0")]
    [InlineData("0.1.0+8de34d4b9c0a1f2e3d4c5b6a7980f1e2d3c4b5a6", null, "0.1.0+8de34d4")]
    [InlineData("0.1.0", "2.0.0", "0.1.0+k2.0.0")]
    [InlineData("0.1.0", null, "0.1.0")]
    [InlineData("0.2.0-beta.1+abcdef0123456789abcdef0123456789abcdef01", "2.1.0-rc.1", "0.2.0+abcdef0.k2.1.0-rc.1")]
    [InlineData("1.2.3+8de34d4", "2.0.0+build.7", "1.2.3+8de34d4.k2.0.0.build.7")]
    [InlineData("1.2.3+fixture", "2.0.0", "1.2.3+k2.0.0")]
    public void The_plugin_version_is_SemVer_with_the_commit_and_package(string bridge, string? package, string expected)
    {
        var version = PluginGenerator.PluginVersion(bridge, package);

        Assert.Equal(expected, version);
        Assert.Matches(SemVer(), version);
        Assert.True(version.Count(c => c == '+') <= 1, version);
    }

    [Fact]
    public void The_plugin_version_needs_a_SemVer_bridge_version() =>
        Assert.Throws<ArgumentException>(() => PluginGenerator.PluginVersion("unknown", "2.0.0"));

    [Fact]
    public void The_generated_plugin_version_names_the_package()
    {
        using var scratch = new PluginScratch();
        scratch.WriteSides();
        scratch.Generate(scratch.Package());

        Assert.Equal("0.1.0+8de34d4.k2.0.0", PluginVersionOf(scratch.Side("windows")));
        Assert.Equal("0.1.0+8de34d4.k2.0.0", PluginVersionOf(scratch.Side("wsl")));
    }

    [Fact]
    public void Without_generate_json_nothing_is_generated_and_nothing_is_stale()
    {
        using var scratch = new PluginScratch();

        var result = scratch.Generator.GenerateSides(scratch.DataRoot, scratch.Package());

        Assert.False(result.Configured);
        Assert.Empty(result.Sides);
        Assert.False(Directory.Exists(scratch.DataRoot.PluginDir));
        Assert.Empty(scratch.Generator.StaleSides(scratch.DataRoot, null));
    }

    [Fact]
    public void Wsl_null_generates_only_the_Windows_side_and_leaves_an_old_WSL_side_alone()
    {
        using var scratch = new PluginScratch();
        scratch.WriteSides();
        scratch.Generate(null);
        var wslSkill = File.ReadAllText(Path.Combine(scratch.Side("wsl"), "sw-agent", "skills", "sw-agent", "SKILL.md"));
        scratch.WriteSides(wslDataRoot: null);

        var result = scratch.Generate(scratch.Package());

        Assert.Equal(["windows"], result.Sides.Select(s => s.Side));
        Assert.Equal(wslSkill, File.ReadAllText(Path.Combine(scratch.Side("wsl"), "sw-agent", "skills", "sw-agent", "SKILL.md")));
        Assert.Equal(["windows"], scratch.Generator.StaleSides(scratch.DataRoot, null));
    }

    [Theory]
    [InlineData("""{"wsl": null}""", "'windows'")]
    [InlineData("""{"windows": "yes", "wsl": null}""", "'windows'")]
    [InlineData("""{"windows": true}""", "'wsl' is missing")]
    [InlineData("""{"windows": true, "wsl": {}}""", "'dataRoot'")]
    [InlineData("""{"windows": true, "wsl": {"dataRoot": 3}}""", "'dataRoot'")]
    [InlineData("""{"windows": true, "wsl": {"dataRoot": "C:\\Users"}}""", "absolute WSL path")]
    [InlineData("""{"windows": true, "wsl": "/mnt/c"}""", "'dataRoot'")]
    [InlineData("""[true]""", "JSON object")]
    [InlineData("""{"windows": true, "wsl": null,}""", "not valid JSON")]
    public void A_malformed_generate_json_is_refused_naming_the_problem(string json, string expected)
    {
        using var scratch = new PluginScratch();
        Directory.CreateDirectory(scratch.DataRoot.PluginDir);
        File.WriteAllText(PluginSides.PathFor(scratch.DataRoot), json);

        var ex = Assert.Throws<PluginGenerationException>(() => scratch.Generator.GenerateSides(scratch.DataRoot, null));

        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
        Assert.Contains("generate.json", ex.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(scratch.Side("windows")));
    }

    [Fact]
    public void A_side_folder_without_the_marker_is_refused_and_left_alone()
    {
        using var scratch = new PluginScratch();
        scratch.WriteSides();
        var foreign = scratch.Side("windows");
        Directory.CreateDirectory(foreign);
        File.WriteAllText(Path.Combine(foreign, "theirs.txt"), "theirs");

        var result = scratch.Generator.GenerateSides(scratch.DataRoot, scratch.Package());

        Assert.False(result.AllGenerated);
        var windows = result.Sides.Single(s => s.Side == "windows");
        Assert.Equal(PluginSideOutcome.Refused, windows.Outcome);
        Assert.Contains(PluginFolders.MarkerFileName, windows.Detail, StringComparison.Ordinal);
        Assert.Equal(["theirs.txt"], Directory.GetFiles(foreign).Select(Path.GetFileName));
        Assert.False(Directory.Exists(foreign + ".staging"));
        Assert.True(scratch.Log.Has("plugin.refused"));
        // The other side is generated all the same.
        Assert.Equal(PluginSideOutcome.Generated, result.Sides.Single(s => s.Side == "wsl").Outcome);
        Assert.True(PluginFolders.IsOwned(scratch.Side("wsl")));
    }

    [Fact]
    public void A_staging_folder_without_the_marker_is_refused_and_left_alone()
    {
        using var scratch = new PluginScratch();
        scratch.WriteSides(wslDataRoot: null);
        var staging = scratch.Side("windows") + ".staging";
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, "theirs.txt"), "theirs");

        var side = Assert.Single(scratch.Generator.GenerateSides(scratch.DataRoot, null).Sides);

        Assert.Equal(PluginSideOutcome.Refused, side.Outcome);
        Assert.Equal(["theirs.txt"], Directory.GetFiles(staging).Select(Path.GetFileName));
        Assert.False(Directory.Exists(scratch.Side("windows")));
    }

    [Fact]
    public void A_regeneration_replaces_the_side_and_leaves_no_staging_or_old_copy()
    {
        using var scratch = new PluginScratch();
        scratch.WriteSides();
        scratch.Generate(null);
        // An owned leftover of an earlier swap goes with the next one.
        var leftover = scratch.Side("windows") + ".old-20000101000000000";
        PluginFolders.CreateOwned(leftover);

        scratch.Generate(scratch.Package());

        Assert.Equal("0.1.0+8de34d4.k2.0.0", PluginVersionOf(scratch.Side("windows")));
        Assert.Equal(
            ["generate.json", "windows", "wsl"],
            Directory.EnumerateFileSystemEntries(scratch.DataRoot.PluginDir).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.True(scratch.Log.Has("plugin.generated"));
    }

    [Fact]
    public void A_side_in_use_fails_and_stays_as_it_was()
    {
        using var scratch = new PluginScratch();
        scratch.WriteSides(wslDataRoot: null);
        scratch.Generate(null);
        var skillPath = Path.Combine(scratch.Side("windows"), "sw-agent", "skills", "sw-agent", "SKILL.md");
        var before = File.ReadAllText(skillPath);

        PluginSideResult side;
        // Held open with no sharing: the side's folder cannot be renamed aside.
        using (new FileStream(skillPath, FileMode.Open, FileAccess.Read, FileShare.None))
            side = Assert.Single(scratch.Generator.GenerateSides(scratch.DataRoot, scratch.Package()).Sides);

        Assert.Equal(PluginSideOutcome.Failed, side.Outcome);
        Assert.Equal(before, File.ReadAllText(skillPath));
        Assert.Equal(["generate.json", "windows"], Directory.EnumerateFileSystemEntries(scratch.DataRoot.PluginDir).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        // Released, the next generation goes through.
        scratch.Generate(scratch.Package());
        Assert.Equal("0.1.0+8de34d4.k2.0.0", PluginVersionOf(scratch.Side("windows")));
    }

    [Fact]
    public void The_stale_check_follows_the_bridge_the_package_and_the_format()
    {
        using var scratch = new PluginScratch();
        scratch.WriteSides();
        var package = scratch.Package();
        Assert.Equal(["windows", "wsl"], scratch.Generator.StaleSides(scratch.DataRoot, package));

        scratch.Generate(package);
        Assert.Empty(scratch.Generator.StaleSides(scratch.DataRoot, package));
        Assert.Equal(
            new PluginStamp(PluginScratch.BridgeVersion, "2.0.0", PluginGenerator.Format),
            PluginGenerator.ReadStamp(Path.Combine(scratch.Side("windows"), PluginGenerator.StampFileName)));

        // Another package, or none.
        Assert.Equal(["windows", "wsl"], scratch.Generator.StaleSides(scratch.DataRoot, scratch.Package(TestPackageBuilder.Standard("2.1.0"))));
        Assert.Equal(["windows", "wsl"], scratch.Generator.StaleSides(scratch.DataRoot, null));

        // Another bridge.
        var newer = new PluginGenerator(PluginGenerator.ThisBridgeSources, "0.1.1+0123456789abcdef0123456789abcdef01234567");
        Assert.Equal(["windows", "wsl"], newer.StaleSides(scratch.DataRoot, package));

        // Another generator format, a missing stamp, an unreadable one.
        var windowsStamp = Path.Combine(scratch.Side("windows"), PluginGenerator.StampFileName);
        var wslStamp = Path.Combine(scratch.Side("wsl"), PluginGenerator.StampFileName);
        File.WriteAllText(windowsStamp, File.ReadAllText(windowsStamp).Replace($"\"generator\": {PluginGenerator.Format}", "\"generator\": 0", StringComparison.Ordinal));
        Assert.Equal(["windows"], scratch.Generator.StaleSides(scratch.DataRoot, package));
        File.Delete(windowsStamp);
        File.WriteAllText(wslStamp, "{");
        Assert.Equal(["windows", "wsl"], scratch.Generator.StaleSides(scratch.DataRoot, package));

        scratch.Generate(package);
        Assert.Empty(scratch.Generator.StaleSides(scratch.DataRoot, package));
    }

    [Fact]
    public void The_sources_are_published_beside_the_bridge()
    {
        var sources = PluginGenerator.ThisBridgeSources;

        foreach (var file in new[]
        {
            "common/.claude-plugin/marketplace.json",
            "common/sw-agent/.claude-plugin/plugin.json",
            "common/sw-agent/skills/sw-agent/SKILL.md",
            "windows/sw-agent/.mcp.json",
            "windows/sw-agent/hooks/hooks.json",
            "wsl/sw-agent/.mcp.json",
            "wsl/sw-agent/hooks/hooks.json",
            "wsl-templates/sw-agent-deny-check.sh",
        })
        {
            var published = Path.Combine(sources, file);
            Assert.True(File.Exists(published), published);
        }
        Assert.Equal(
            File.ReadAllBytes(Path.Combine(TestPaths.RepoRoot, "src", "SwAgent.Shim", "wsl", "sw-agent-deny-check.sh")),
            File.ReadAllBytes(Path.Combine(sources, "wsl-templates", "sw-agent-deny-check.sh")));
    }

    [Fact]
    public void Generated_output_passes_claude_plugin_validate()
    {
        var claude = ClaudeCli.Find();
        if (claude is null)
            Assert.Skip("Claude Code is not installed here (no claude on PATH or in %USERPROFILE%\\.local\\bin).");
        using var scratch = new PluginScratch("devtest");
        scratch.WriteSides();
        scratch.Generate(scratch.Package());
        var config = Path.Combine(scratch.Temp, "claude-config");
        Directory.CreateDirectory(config);

        foreach (var side in new[] { "windows", "wsl" })
        {
            foreach (var path in new[] { scratch.Side(side), Path.Combine(scratch.Side(side), "sw-agent") })
            {
                var (exitCode, output) = ClaudeCli.Validate(claude, path, config);
                Assert.True(exitCode == 0, $"claude plugin validate {path} exited {exitCode}:\n{output}");
            }
        }
    }

    internal static string PluginVersionOf(string sideDir) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(sideDir, "sw-agent", ".claude-plugin", "plugin.json")))!["version"]!.GetValue<string>();

    [GeneratedRegex(@"\]\((?<target>[^)]+)\)")]
    private static partial Regex MarkdownLink();

    // SemVer 2.0's own regular expression (semver.org).
    [GeneratedRegex(@"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-((?:0|[1-9]\d*|\d*[a-zA-Z-][0-9a-zA-Z-]*)(?:\.(?:0|[1-9]\d*|\d*[a-zA-Z-][0-9a-zA-Z-]*))*))?(?:\+([0-9a-zA-Z-]+(?:\.[0-9a-zA-Z-]+)*))?$")]
    private static partial Regex SemVer();
}
