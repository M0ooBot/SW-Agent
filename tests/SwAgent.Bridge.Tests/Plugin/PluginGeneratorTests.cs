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
/// marker, generation folders (a session holding the old one never blocks a new one; old ones go after
/// the grace, when not in use), a failed switch leaving the old generation, and the stale check.
/// </summary>
public sealed partial class PluginGeneratorTests
{
    [Fact]
    public void The_Windows_and_WSL_sides_equal_their_golden_outputs()
    {
        using var scratch = new PluginScratch();
        scratch.WriteSides(codexWindows: true, codexWsl: true);
        scratch.Generate(scratch.Package());

        Golden.Check(scratch.DataRoot, ("windows", scratch.Side("windows")), ("wsl", scratch.Side("wsl")),
            ("codex-windows", scratch.Side("codex-windows")), ("codex-wsl", scratch.Side("codex-wsl")));
    }

    [Fact]
    public void A_test_instance_equals_its_golden_output()
    {
        using var scratch = new PluginScratch("devtest");
        scratch.WriteSides(wslDataRoot: "/mnt/c/Users/test/AppData/Local/SwAgentData-devtest", codexWindows: true, codexWsl: true);
        scratch.Generate(scratch.Package());

        Golden.Check(scratch.DataRoot, ("test-instance/windows", scratch.Side("windows")), ("test-instance/wsl", scratch.Side("wsl")),
            ("test-instance/codex-windows", scratch.Side("codex-windows")), ("test-instance/codex-wsl", scratch.Side("codex-wsl")));
    }

    [Fact]
    public void The_package_skill_folders_are_copied_byte_for_byte()
    {
        using var scratch = new PluginScratch();
        scratch.WriteSides(codexWindows: true, codexWsl: true);
        var package = scratch.Package();
        var result = scratch.Generate(package);

        foreach (var side in result.Sides.Select(s => s.Side))
        {
            var plugin = scratch.Plugin(side);
            var copied = Directory.EnumerateFiles(Path.Combine(plugin, "skills"), "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(plugin, f).Replace('\\', '/'))
                .Where(f => !Golden.IsOwnFile("sw-agent-1/" + f))
                .Order(StringComparer.Ordinal);
            var listed = package.Files.Select(f => f.Path)
                .Where(p => PluginGenerator.PackageSkillFolders.Any(folder => p.StartsWith(folder, StringComparison.Ordinal)))
                .Order(StringComparer.Ordinal)
                .ToList();
            Assert.Equal(listed, copied);
            Assert.Contains("skills/sw-macro-contribute/SKILL.md", listed);
            Assert.All(listed, p => Assert.Equal(
                File.ReadAllBytes(Path.Combine(package.Root, p)),
                File.ReadAllBytes(Path.Combine(plugin, p))));
        }
    }

    [Fact]
    public void Codex_switches_are_optional_and_independent_of_Claude_Code_generation()
    {
        using var scratch = new PluginScratch("devtest");
        scratch.WriteSides(windows: false, wslDataRoot: null);
        Assert.Empty(scratch.Generator.StaleSides(scratch.DataRoot, null));

        scratch.WriteSides(windows: false, wslDataRoot: null, codexWindows: false, codexWsl: true);
        Assert.Equal(["codex-wsl"], scratch.Generator.StaleSides(scratch.DataRoot, null));
        var result = Assert.Single(scratch.Generate(null).Sides);
        Assert.Equal("codex plugin add sw-agent@sw-agent-codex-devtest", result.RefreshCommand);
        Assert.False(Directory.Exists(scratch.Side("wsl")));
        Assert.Empty(scratch.Generator.StaleSides(scratch.DataRoot, null));

        var manifest = Path.Combine(scratch.Side(result.Side), ".agents", "plugins", "marketplace.json");
        File.WriteAllText(manifest, """{"plugins":[{"source":{"source":"git","path":"./sw-agent-1"}}]}""");
        Assert.Equal(["codex-wsl"], scratch.Generator.StaleSides(scratch.DataRoot, null));
    }

    [Fact]
    public void A_malformed_Codex_switch_is_refused_without_writing_marketplaces()
    {
        using var scratch = new PluginScratch();
        scratch.WriteSides();
        File.WriteAllText(PluginSides.PathFor(scratch.DataRoot), """{"windows":true,"wsl":null,"codexWindows":"true"}""");

        var error = Assert.Throws<PluginGenerationException>(() => scratch.Generator.GenerateSides(scratch.DataRoot, null));
        Assert.Contains("'codexWindows' must be true or false.", error.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetDirectories(scratch.DataRoot.PluginDir));
    }

    [Fact]
    public void A_held_Codex_marketplace_keeps_the_previous_generation_and_the_other_side_still_switches()
    {
        using var scratch = new PluginScratch("devtest");
        scratch.WriteSides(windows: false, wslDataRoot: null, codexWindows: true, codexWsl: true);
        var package = scratch.Package();
        scratch.Generate(package);
        var previous = scratch.Plugin("codex-windows");
        var oldSkill = File.ReadAllText(Path.Combine(previous, "skills", "sw-agent", "SKILL.md"));
        var manifest = Path.Combine(scratch.Side("codex-windows"), ".agents", "plugins", "marketplace.json");
        var next = scratch.Package(TestPackageBuilder.Standard("2.1.0"));
        PluginGenerationResult result;
        using (new FileStream(manifest, FileMode.Open, FileAccess.Read, FileShare.Read))
            result = scratch.Generator.GenerateSides(scratch.DataRoot, next);

        Assert.Equal(PluginSideOutcome.Failed, result.Sides[0].Outcome);
        Assert.Null(result.Sides[0].RefreshCommand);
        Assert.Equal(PluginSideOutcome.Generated, result.Sides[1].Outcome);
        Assert.Equal(previous, scratch.Plugin("codex-windows"));
        Assert.Equal(oldSkill, File.ReadAllText(Path.Combine(previous, "skills", "sw-agent", "SKILL.md")));
        Assert.Equal(["sw-agent-1"], GenerationFolders(scratch, "codex-windows"));
        Assert.Equal(["codex-windows"], scratch.Generator.StaleSides(scratch.DataRoot, next));

        var wsl = scratch.Plugin("codex-wsl");
        var retry = scratch.Generator.GenerateSides(scratch.DataRoot, next, staleOnly: true);
        Assert.Equal("codex-windows", Assert.Single(retry.Sides).Side);
        Assert.True(retry.AllGenerated);
        Assert.Equal(wsl, scratch.Plugin("codex-wsl"));
        Assert.Equal(["sw-agent-1", "sw-agent-2"], GenerationFolders(scratch, "codex-windows"));
        Assert.Contains("SW-Macro-Database 2.1.0.", File.ReadAllText(Path.Combine(scratch.Plugin("codex-windows"), "skills", "sw-agent", "SKILL.md")), StringComparison.Ordinal);
        Assert.Empty(scratch.Generator.StaleSides(scratch.DataRoot, next));
    }

    [Fact]
    public void The_always_list_links_resolve_to_the_copied_gotchas()
    {
        using var scratch = new PluginScratch();
        scratch.WriteSides();
        var package = scratch.Package();
        scratch.Generate(package);

        var skillDir = Path.Combine(scratch.Plugin("windows"), "skills", "sw-agent");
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
            var plugin = scratch.Plugin(side);
            var skill = File.ReadAllText(Path.Combine(plugin, "skills", "sw-agent", "SKILL.md"));
            Assert.Contains(SkillTemplate.NoPackageAlways, skill, StringComparison.Ordinal);
            Assert.Contains("SW-Macro-Database " + SkillTemplate.NoPackage + ".", skill, StringComparison.Ordinal);
            Assert.Equal(["sw-agent"], Directory.GetDirectories(Path.Combine(plugin, "skills")).Select(Path.GetFileName));
            Assert.Equal("0.1.0+8de34d4", PluginVersionOf(scratch, side));
            Assert.Equal(
                new PluginStamp(PluginScratch.BridgeVersion, null, null, PluginGenerator.Format),
                PluginGenerator.ReadStamp(Path.Combine(scratch.Side(side), PluginGenerator.StampFileName)));
        }
    }

    [Fact]
    public void A_package_without_the_contribute_skill_fails_the_side_and_keeps_the_old_generation()
    {
        using var scratch = new PluginScratch();
        scratch.WriteSides(wslDataRoot: null);
        scratch.Generate(null);
        var result = scratch.Generator.GenerateSides(scratch.DataRoot, PackageWithoutContribute(scratch));

        var side = Assert.Single(result.Sides);
        Assert.Equal(PluginSideOutcome.Failed, side.Outcome);
        Assert.Contains("skills/sw-macro-contribute/", side.Detail, StringComparison.Ordinal);
        Assert.Equal("0.1.0+8de34d4", PluginVersionOf(scratch, "windows"));
        Assert.Equal(["sw-agent-1"], GenerationFolders(scratch, "windows"));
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
    public void A_bridge_version_that_is_not_SemVer_fails_each_side_without_throwing()
    {
        using var scratch = new PluginScratch();
        scratch.WriteSides();
        scratch.Generator = new PluginGenerator(PluginGenerator.ThisBridgeSources, "unknown", scratch.Log, TimeSpan.FromMilliseconds(1), scratch.Clock);

        var result = scratch.Generator.GenerateSides(scratch.DataRoot, scratch.Package());

        Assert.Equal(["windows", "wsl"], result.Sides.Select(s => s.Side));
        Assert.All(result.Sides, s =>
        {
            Assert.Equal(PluginSideOutcome.Failed, s.Outcome);
            Assert.Contains("'unknown' is not a SemVer version", s.Detail, StringComparison.Ordinal);
        });
        Assert.False(Directory.Exists(scratch.Side("windows")));
    }

    [Fact]
    public void The_generated_plugin_version_names_the_package()
    {
        using var scratch = new PluginScratch();
        scratch.WriteSides();
        scratch.Generate(scratch.Package());

        Assert.Equal("0.1.0+8de34d4.k2.0.0", PluginVersionOf(scratch, "windows"));
        Assert.Equal("0.1.0+8de34d4.k2.0.0", PluginVersionOf(scratch, "wsl"));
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
        var wslSkill = File.ReadAllText(Path.Combine(scratch.Plugin("wsl"), "skills", "sw-agent", "SKILL.md"));
        scratch.WriteSides(wslDataRoot: null);

        var result = scratch.Generate(scratch.Package());

        Assert.Equal(["windows"], result.Sides.Select(s => s.Side));
        Assert.Equal(wslSkill, File.ReadAllText(Path.Combine(scratch.Plugin("wsl"), "skills", "sw-agent", "SKILL.md")));
        Assert.Equal(["sw-agent-1"], GenerationFolders(scratch, "wsl"));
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
        Assert.Equal(["theirs.txt"], Directory.EnumerateFileSystemEntries(foreign).Select(Path.GetFileName));
        Assert.True(scratch.Log.Has("plugin.refused"));
        // The other side is generated all the same.
        Assert.Equal(PluginSideOutcome.Generated, result.Sides.Single(s => s.Side == "wsl").Outcome);
        Assert.True(PluginFolders.IsOwned(scratch.Side("wsl")));
    }

    [Fact]
    public void An_empty_side_folder_without_the_marker_is_taken_over()
    {
        using var scratch = new PluginScratch();
        scratch.WriteSides(wslDataRoot: null);
        // What a run stopped between creating the folder and writing its marker leaves.
        Directory.CreateDirectory(scratch.Side("windows"));

        scratch.Generate(null);

        Assert.True(PluginFolders.IsOwned(scratch.Side("windows")));
        Assert.Equal(["sw-agent-1"], GenerationFolders(scratch, "windows"));
    }

    [Fact]
    public void Each_generation_is_a_new_folder_the_marketplace_switches_to()
    {
        using var scratch = new PluginScratch();
        scratch.WriteSides();
        scratch.Generate(null);
        Assert.Equal(Path.Combine(scratch.Side("windows"), "sw-agent-1"), scratch.Plugin("windows"));

        scratch.Generate(scratch.Package());

        Assert.Equal(Path.Combine(scratch.Side("windows"), "sw-agent-2"), scratch.Plugin("windows"));
        Assert.Equal("0.1.0+8de34d4.k2.0.0", PluginVersionOf(scratch, "windows"));
        // The one before stays for the sessions that started on it, within the grace.
        Assert.Equal(["sw-agent-1", "sw-agent-2"], GenerationFolders(scratch, "windows"));
        Assert.Equal(
            [".claude-plugin", PluginFolders.MarkerFileName, PluginGenerator.StampFileName, "sw-agent-1", "sw-agent-2"],
            Directory.EnumerateFileSystemEntries(scratch.Side("windows")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(["marketplace.json"], Directory.EnumerateFileSystemEntries(Path.Combine(scratch.Side("windows"), ".claude-plugin")).Select(Path.GetFileName));
        Assert.Equal(["generate.json", "windows", "wsl"], Directory.EnumerateFileSystemEntries(scratch.DataRoot.PluginDir).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.True(scratch.Log.Has("plugin.generated"));
    }

    [Fact]
    public void A_dev_install_side_is_generation_0_and_goes_after_the_grace()
    {
        using var scratch = new PluginScratch();
        scratch.WriteSides(wslDataRoot: null);
        // Phase B's layout: the plugin in sw-agent\, the marketplace naming ./sw-agent.
        var side = scratch.Side("windows");
        Directory.CreateDirectory(Path.Combine(side, "sw-agent", "skills"));
        Directory.CreateDirectory(Path.Combine(side, ".claude-plugin"));
        File.WriteAllText(Path.Combine(side, PluginFolders.MarkerFileName), "dev install\n");
        File.WriteAllText(Path.Combine(side, ".claude-plugin", "marketplace.json"), """{"name": "sw-agent-local", "plugins": [{"name": "sw-agent", "source": "./sw-agent"}]}""");
        Assert.Equal(Path.Combine(side, "sw-agent"), PluginGenerator.CurrentGenerationFolder(side));

        scratch.Generate(null);
        Assert.Equal(["sw-agent", "sw-agent-1"], GenerationFolders(scratch, "windows"));
        Backdate(scratch, "windows", "sw-agent-1", PluginGenerator.RetiredGenerationGrace + TimeSpan.FromHours(1));
        scratch.Generate(null);

        Assert.Equal(["sw-agent-1", "sw-agent-2"], GenerationFolders(scratch, "windows"));
    }

    [Fact]
    public void A_generation_just_retired_is_kept_however_old_it_is()
    {
        using var scratch = new PluginScratch();
        scratch.WriteSides(wslDataRoot: null);
        scratch.Generate(null);
        scratch.Generate(null);
        // Generation 2 was current for a month: sessions started on it until a moment ago.
        Backdate(scratch, "windows", "sw-agent-1", TimeSpan.FromDays(40));
        Backdate(scratch, "windows", "sw-agent-2", TimeSpan.FromDays(30));

        scratch.Generate(null);

        // 1 was replaced 30 days ago (by 2) and goes; 2 was replaced just now (by 3) and stays.
        Assert.Equal(["sw-agent-2", "sw-agent-3"], GenerationFolders(scratch, "windows"));
    }

    [Fact]
    public void A_generation_replaced_8_days_ago_is_deleted_when_free()
    {
        using var scratch = new PluginScratch();
        scratch.WriteSides(wslDataRoot: null);
        scratch.Generate(null);
        scratch.Generate(null);
        Backdate(scratch, "windows", "sw-agent-2", TimeSpan.FromDays(8));

        scratch.Generate(null);

        Assert.Equal(["sw-agent-2", "sw-agent-3"], GenerationFolders(scratch, "windows"));
    }

    [Fact]
    public void A_generation_replaced_6_days_ago_is_kept()
    {
        using var scratch = new PluginScratch();
        scratch.WriteSides(wslDataRoot: null);
        scratch.Generate(null);
        scratch.Generate(null);
        Backdate(scratch, "windows", "sw-agent-2", TimeSpan.FromDays(6));

        scratch.Generate(null);

        Assert.Equal(["sw-agent-1", "sw-agent-2", "sw-agent-3"], GenerationFolders(scratch, "windows"));
    }

    [Fact]
    public void A_session_holding_the_old_generation_never_blocks_a_new_one_and_its_folder_goes_once_released()
    {
        using var scratch = new PluginScratch();
        scratch.WriteSides(wslDataRoot: null);
        scratch.Generate(null);
        var oldSkill = Path.Combine(scratch.Side("windows"), "sw-agent-1", "skills", "sw-agent", "SKILL.md");

        // Held open as a session reading it would, with no sharing at all.
        using (new FileStream(oldSkill, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            scratch.Generate(scratch.Package());
            Assert.Equal("0.1.0+8de34d4.k2.0.0", PluginVersionOf(scratch, "windows"));
            // Replaced 8 days ago, so due, but still in use: kept whole, the side still owned, the next generation fine.
            Backdate(scratch, "windows", "sw-agent-2", TimeSpan.FromDays(8));
            scratch.Generate(scratch.Package());
            Assert.True(File.Exists(oldSkill));
            Assert.True(PluginFolders.IsOwned(scratch.Side("windows")));
            Assert.True(scratch.Log.Has("plugin.generationKept"));
            Assert.Empty(Directory.GetDirectories(scratch.Side("windows"), "*.deleting"));
        }

        scratch.Generate(scratch.Package());
        Assert.Equal(["sw-agent-2", "sw-agent-3", "sw-agent-4"], GenerationFolders(scratch, "windows"));
        Assert.True(PluginFolders.IsOwned(scratch.Side("windows")));
    }

    [Fact]
    public void A_name_already_taken_is_never_adopted_and_a_failed_build_deletes_only_its_own_folder()
    {
        using var scratch = new PluginScratch();
        scratch.WriteSides(wslDataRoot: null);
        scratch.Generate(null);
        var side = scratch.Side("windows");
        // A folder whose name differs only in case (counted as generation 3), and a file in the place of 4.
        File.WriteAllText(Path.Combine(side, "sw-agent-4"), "a file");
        Directory.CreateDirectory(Path.Combine(side, "SW-AGENT-3"));
        File.WriteAllText(Path.Combine(side, "SW-AGENT-3", "theirs.txt"), "theirs");
        Assert.Equal(3, PluginGenerator.GenerationNumber("SW-AGENT-3"));

        var failed = Assert.Single(scratch.Generator.GenerateSides(scratch.DataRoot, PackageWithoutContribute(scratch)).Sides);

        Assert.Equal(PluginSideOutcome.Failed, failed.Outcome);
        Assert.Equal("a file", File.ReadAllText(Path.Combine(side, "sw-agent-4")));
        Assert.Equal("theirs", File.ReadAllText(Path.Combine(side, "SW-AGENT-3", "theirs.txt")));
        Assert.False(Directory.Exists(Path.Combine(side, "sw-agent-5")));
        Assert.Equal(Path.Combine(side, "sw-agent-1"), scratch.Plugin("windows"));

        scratch.Generate(null);
        Assert.Equal(Path.Combine(side, "sw-agent-5"), scratch.Plugin("windows"));
        Assert.False(File.Exists(Path.Combine(scratch.Plugin("windows"), "theirs.txt")));
        Assert.Equal("a file", File.ReadAllText(Path.Combine(side, "sw-agent-4")));
    }

    [Fact]
    public void A_stamp_that_cannot_be_written_after_the_switch_is_a_warning_and_heals_next_run()
    {
        using var scratch = new PluginScratch();
        scratch.WriteSides(wslDataRoot: null);
        scratch.Generate(null);
        var stamp = Path.Combine(scratch.Side("windows"), PluginGenerator.StampFileName);

        PluginSideResult side;
        using (new FileStream(stamp, FileMode.Open, FileAccess.Read, FileShare.Read))
            side = Assert.Single(scratch.Generator.GenerateSides(scratch.DataRoot, scratch.Package()).Sides);

        Assert.Equal(PluginSideOutcome.Generated, side.Outcome);
        Assert.Contains("stamp", side.Warning, StringComparison.Ordinal);
        Assert.True(scratch.Log.Has("plugin.stampFailed"));
        Assert.Equal("0.1.0+8de34d4.k2.0.0", PluginVersionOf(scratch, "windows"));
        var package = KnowledgePackage.Load(scratch.DataRoot.SkillsVersionDir("2.0.0"));
        Assert.Equal(["windows"], scratch.Generator.StaleSides(scratch.DataRoot, package));

        var healed = Assert.Single(scratch.Generate(package).Sides);
        Assert.Null(healed.Warning);
        Assert.Empty(scratch.Generator.StaleSides(scratch.DataRoot, package));
    }

    [Fact]
    public void Phase_B_staging_and_old_copies_beside_a_side_go_when_they_carry_the_marker()
    {
        using var scratch = new PluginScratch();
        scratch.WriteSides();
        var plugin = scratch.DataRoot.PluginDir;
        string Leftover(string name, bool owned)
        {
            var path = Path.Combine(plugin, name);
            Directory.CreateDirectory(Path.Combine(path, "sw-agent", "skills"));
            File.WriteAllText(Path.Combine(path, "sw-agent", "skills", "SKILL.md"), "old");
            if (owned)
                File.WriteAllText(Path.Combine(path, PluginFolders.MarkerFileName), "dev install\n");
            return path;
        }
        Leftover("windows.staging", owned: true);
        Leftover("windows.old-20261101000000000", owned: true);
        var foreign = Leftover("windows.old-foreign", owned: false);
        var held = Leftover("wsl.staging", owned: true);

        using (new FileStream(Path.Combine(held, "sw-agent", "skills", "SKILL.md"), FileMode.Open, FileAccess.Read, FileShare.None))
            scratch.Generate(null);

        Assert.Equal(["generate.json", "windows", "windows.old-foreign", "wsl", "wsl.staging"],
            Directory.EnumerateFileSystemEntries(plugin).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.True(File.Exists(Path.Combine(foreign, "sw-agent", "skills", "SKILL.md")));
        // What could not be deleted kept its marker, so the next generation still knows it and deletes it.
        Assert.True(PluginFolders.IsOwned(held));

        scratch.Generate(null);
        Assert.Equal(["generate.json", "windows", "windows.old-foreign", "wsl"],
            Directory.EnumerateFileSystemEntries(plugin).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Abandoned_generations_and_unfinished_deletes_are_cleaned_up()
    {
        using var scratch = new PluginScratch();
        scratch.WriteSides(wslDataRoot: null);
        scratch.Generate(null);
        var side = scratch.Side("windows");
        // A build stopped before its switch (numbered above the current one), and a delete left half done.
        Directory.CreateDirectory(Path.Combine(side, "sw-agent-7", "skills"));
        Directory.CreateDirectory(Path.Combine(side, "sw-agent-3.deleting", "skills"));

        scratch.Generate(null);

        Assert.Equal(Path.Combine(side, "sw-agent-8"), scratch.Plugin("windows"));
        Assert.Equal(["sw-agent-1", "sw-agent-8"], GenerationFolders(scratch, "windows"));
        Assert.Empty(Directory.GetDirectories(side, "*.deleting"));
    }

    [Fact]
    public void A_marketplace_that_cannot_be_replaced_fails_the_side_and_keeps_the_old_generation()
    {
        using var scratch = new PluginScratch();
        scratch.WriteSides(wslDataRoot: null);
        scratch.Generate(null);
        var marketplace = Path.Combine(scratch.Side("windows"), ".claude-plugin", "marketplace.json");
        var before = File.ReadAllText(marketplace);

        PluginSideResult side;
        // Read without delete sharing: it cannot be replaced while held.
        using (new FileStream(marketplace, FileMode.Open, FileAccess.Read, FileShare.Read))
            side = Assert.Single(scratch.Generator.GenerateSides(scratch.DataRoot, scratch.Package()).Sides);

        Assert.Equal(PluginSideOutcome.Failed, side.Outcome);
        Assert.Equal(before, File.ReadAllText(marketplace));
        Assert.Equal(["sw-agent-1"], GenerationFolders(scratch, "windows"));
        Assert.False(File.Exists(marketplace + ".new"));
        Assert.Equal("0.1.0+8de34d4", PluginVersionOf(scratch, "windows"));
        // Released, the next generation goes through.
        scratch.Generate(scratch.Package());
        Assert.Equal("0.1.0+8de34d4.k2.0.0", PluginVersionOf(scratch, "windows"));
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
            new PluginStamp(PluginScratch.BridgeVersion, "2.0.0", package.PackageJsonSha256, PluginGenerator.Format),
            PluginGenerator.ReadStamp(Path.Combine(scratch.Side("windows"), PluginGenerator.StampFileName)));

        // Another package, the same version with other content, or none.
        Assert.Equal(["windows", "wsl"], scratch.Generator.StaleSides(scratch.DataRoot, scratch.Package(TestPackageBuilder.Standard("2.1.0"))));
        var rebuilt = TestPackageBuilder.Standard("2.0.0");
        rebuilt.Gotchas[1] = rebuilt.Gotchas[1] with { Title = "The API is in metres, always (rebuilt)" };
        var sameVersion = KnowledgePackage.Load(rebuilt.WriteFolder(Path.Combine(scratch.Temp, "rebuilt")));
        Assert.Equal("2.0.0", sameVersion.Version);
        Assert.Equal(["windows", "wsl"], scratch.Generator.StaleSides(scratch.DataRoot, sameVersion));
        Assert.Equal(["windows", "wsl"], scratch.Generator.StaleSides(scratch.DataRoot, null));

        // Another bridge.
        var newer = new PluginGenerator(PluginGenerator.ThisBridgeSources, "0.1.1+0123456789abcdef0123456789abcdef01234567");
        Assert.Equal(["windows", "wsl"], newer.StaleSides(scratch.DataRoot, package));

        // Another generator format, a missing stamp, an unreadable one.
        var windowsStamp = Path.Combine(scratch.Side("windows"), PluginGenerator.StampFileName);
        var wslStamp = Path.Combine(scratch.Side("wsl"), PluginGenerator.StampFileName);
        File.WriteAllText(windowsStamp, File.ReadAllText(windowsStamp).Replace($"\"generator\": {PluginGenerator.Format}", "\"generator\": 1", StringComparison.Ordinal));
        Assert.Equal(["windows"], scratch.Generator.StaleSides(scratch.DataRoot, package));
        File.Delete(windowsStamp);
        File.WriteAllText(wslStamp, "{");
        Assert.Equal(["windows", "wsl"], scratch.Generator.StaleSides(scratch.DataRoot, package));

        scratch.Generate(package);
        Assert.Empty(scratch.Generator.StaleSides(scratch.DataRoot, package));

        // The generation the marketplace names has gone.
        Directory.Delete(scratch.Plugin("wsl"), recursive: true);
        Assert.Equal(["wsl"], scratch.Generator.StaleSides(scratch.DataRoot, package));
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
            foreach (var path in new[] { scratch.Side(side), scratch.Plugin(side) })
            {
                var (exitCode, output) = ClaudeCli.Validate(claude, path, config);
                Assert.True(exitCode == 0, $"claude plugin validate {path} exited {exitCode}:\n{output}");
            }
        }
    }

    internal static string PluginVersionOf(PluginScratch scratch, string side) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(scratch.Plugin(side), ".claude-plugin", "plugin.json")))!["version"]!.GetValue<string>();

    /// <summary>Sets a generation folder's creation time to <paramref name="age"/> before the generator's clock.</summary>
    private static void Backdate(PluginScratch scratch, string side, string generation, TimeSpan age) =>
        Directory.SetCreationTimeUtc(Path.Combine(scratch.Side(side), generation), scratch.Clock.GetUtcNow().UtcDateTime - age);

    /// <summary>The standard package installed without its skills/sw-macro-contribute/ (a package that fails a side's Fill).</summary>
    private static KnowledgePackage PackageWithoutContribute(PluginScratch scratch)
    {
        var dir = TestPackageBuilder.Standard("2.0.0").WriteFolder(scratch.DataRoot.SkillsVersionDir("2.0.0"));
        Directory.Delete(Path.Combine(dir, "skills", "sw-macro-contribute"), recursive: true);
        var packageJsonPath = Path.Combine(dir, "package.json");
        var packageJson = JsonNode.Parse(File.ReadAllText(packageJsonPath))!.AsObject();
        var files = packageJson["files"]!.AsArray();
        foreach (var file in files.Where(f => f!["path"]!.GetValue<string>().StartsWith("skills/sw-macro-contribute/", StringComparison.Ordinal)).ToList())
            files.Remove(file);
        File.WriteAllText(packageJsonPath, packageJson.ToJsonString());
        return KnowledgePackage.Load(dir);
    }

    private static string[] GenerationFolders(PluginScratch scratch, string side) =>
        [.. Directory.GetDirectories(scratch.Side(side))
            .Select(Path.GetFileName)
            .Where(name => PluginGenerator.GenerationNumber(name!) is not null)
            .OrderBy(name => PluginGenerator.GenerationNumber(name!))
            .Select(name => name!)];

    [GeneratedRegex(@"\]\((?<target>[^)]+)\)")]
    private static partial Regex MarkdownLink();

    // SemVer 2.0's own regular expression (semver.org).
    [GeneratedRegex(@"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-((?:0|[1-9]\d*|\d*[a-zA-Z-][0-9a-zA-Z-]*)(?:\.(?:0|[1-9]\d*|\d*[a-zA-Z-][0-9a-zA-Z-]*))*))?(?:\+([0-9a-zA-Z-]+(?:\.[0-9a-zA-Z-]+)*))?$")]
    private static partial Regex SemVer();
}
