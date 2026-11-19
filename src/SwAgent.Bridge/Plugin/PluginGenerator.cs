using System.IO;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.Json;
using System.Text.RegularExpressions;
using SwAgent.Bridge.Knowledge;
using SwAgent.Core;

namespace SwAgent.Bridge.Plugin;

/// <summary>What happened to one side of the plugin.</summary>
internal enum PluginSideOutcome
{
    /// <summary>The side was generated and swapped in.</summary>
    Generated,

    /// <summary>The side's folder (or its staging folder) exists without the ownership marker, so it was left alone.</summary>
    Refused,

    /// <summary>The side could not be generated or swapped in; the old one, if any, is still in place.</summary>
    Failed,
}

/// <summary>One side's outcome.</summary>
/// <param name="Side">`windows` or `wsl`.</param>
/// <param name="Outcome">What happened.</param>
/// <param name="Detail">The folder and plugin version when generated, else the reason.</param>
internal sealed record PluginSideResult(string Side, PluginSideOutcome Outcome, string Detail);

/// <summary>The outcome of one generation.</summary>
/// <param name="Configured">False when the data root has no <c>plugin\generate.json</c>: nothing was done.</param>
/// <param name="Sides">Each side's outcome, Windows first.</param>
internal sealed record PluginGenerationResult(bool Configured, IReadOnlyList<PluginSideResult> Sides)
{
    /// <summary>The result when <c>generate.json</c> is missing.</summary>
    public static PluginGenerationResult NotConfigured { get; } = new(false, []);

    /// <summary>Whether every configured side was generated.</summary>
    public bool AllGenerated => Configured && Sides.All(s => s.Outcome == PluginSideOutcome.Generated);
}

/// <summary>
/// <c>plugin\&lt;side&gt;\.sw-agent-generated.json</c>: what a side was generated from (SPEC/03 §15). A side
/// is stale when its stamp differs from the running bridge's.
/// </summary>
/// <param name="Bridge">The generating bridge's version (its informational version).</param>
/// <param name="Package">The knowledge package's version, or null when none was installed.</param>
/// <param name="Generator">The generator's format number, <see cref="PluginGenerator.Format"/>.</param>
internal sealed record PluginStamp(string Bridge, string? Package, int Generator);

/// <summary>
/// Generates SW-Agent's Claude Code plugin into the data root's two local marketplaces,
/// <c>plugin\windows\</c> and <c>plugin\wsl\</c> (SPEC/03 §15, SPEC/01 §10), as the dev install's
/// PowerShell did before (tools/dev-install.ps1 <c>New-Marketplace</c>), plus Phase C's additions.
/// </summary>
/// <remarks>
/// <para>
/// <b>Sources:</b> <c>plugin\</c> beside the bridge (the repository's <c>plugin/</c>, published into
/// <c>app\plugin\</c>): <c>common\</c> plus the side's overlay, and <c>wsl-templates\sw-agent-deny-check.sh</c>.
/// <b>Sides:</b> those <c>plugin\generate.json</c> names (<see cref="PluginSides"/>); without that file
/// nothing is done (no dev install has run).
/// </para>
/// <para>
/// <b>Filled in:</b> the marketplace name (<c>sw-agent-local[-&lt;instance&gt;]</c>), the plugin version
/// (<see cref="PluginVersion"/>), on Windows the shim's path in the MCP entry and the deny hook and a test
/// instance's <c>--instance</c>; in WSL the launcher name and <c>--instance</c> in the MCP entry and
/// <c>hooks/deny-check.sh</c> from the template (<see cref="WslTemplate"/>). SW-Agent's skill is filled
/// from its template (<see cref="SkillTemplate"/>), and the package's <c>skills/sw-macro-database/</c>
/// and <c>skills/sw-macro-contribute/</c> are copied beside it.
/// </para>
/// <para>
/// <b>Atomic:</b> each side is generated into <c>plugin\&lt;side&gt;.staging\</c> and swapped in by renames
/// (<see cref="PluginFolders.Swap"/>); a side whose folder exists without the ownership marker is refused.
/// The caller holds the knowledge lock (SPEC/03 §13.1), so no other writer of <c>plugin\</c> runs.
/// </para>
/// </remarks>
internal sealed partial class PluginGenerator
{
    /// <summary>The generator's format number, in each side's stamp: bumped when the output changes for the same bridge and package.</summary>
    public const int Format = 1;

    /// <summary>The stamp's file name in each side's folder.</summary>
    public const string StampFileName = ".sw-agent-generated.json";

    /// <summary>The sources' folder name beside the bridge.</summary>
    public const string SourceFolderName = "plugin";

    /// <summary>The folder of the WSL script templates inside the sources.</summary>
    public const string WslTemplatesFolderName = "wsl-templates";

    /// <summary>The WSL deny hook's template in <see cref="WslTemplatesFolderName"/>.</summary>
    public const string DenyCheckTemplateName = "sw-agent-deny-check.sh";

    /// <summary>The package skill folders copied into the plugin, with a final <c>/</c>.</summary>
    public static readonly IReadOnlyList<string> PackageSkillFolders = ["skills/sw-macro-database/", "skills/sw-macro-contribute/"];

    private readonly string _sourceDir;
    private readonly string _bridgeVersion;
    private readonly IBridgeLog? _log;
    private readonly TimeSpan? _renameRetryDelay;

    /// <summary>A generator reading <paramref name="sourceDir"/>.</summary>
    /// <param name="sourceDir">The plugin sources (<c>common\</c>, <c>windows\</c>, <c>wsl\</c>, <c>wsl-templates\</c>).</param>
    /// <param name="bridgeVersion">The bridge's informational version, such as <c>0.1.0+8de34d4…</c>.</param>
    /// <param name="log">Where outcomes are logged, or null.</param>
    /// <param name="renameRetryDelay">The wait between rename attempts; <see cref="PluginFolders.RenameRetryDelay"/> when null.</param>
    public PluginGenerator(string sourceDir, string bridgeVersion, IBridgeLog? log = null, TimeSpan? renameRetryDelay = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDir);
        ArgumentException.ThrowIfNullOrWhiteSpace(bridgeVersion);
        _sourceDir = sourceDir;
        _bridgeVersion = bridgeVersion;
        _log = log;
        _renameRetryDelay = renameRetryDelay;
    }

    /// <summary>This bridge's informational version (as <c>sw_status</c> reports it).</summary>
    public static string ThisBridgeVersion { get; } =
        typeof(PluginGenerator).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(PluginGenerator).Assembly.GetName().Version?.ToString(3)
        ?? "0.0.0";

    /// <summary>The sources published beside this bridge: <c>&lt;app&gt;\plugin\</c>.</summary>
    public static string ThisBridgeSources => Path.Combine(AppContext.BaseDirectory, SourceFolderName);

    /// <summary>The generator of this bridge: its published sources and its version.</summary>
    /// <param name="log">Where outcomes are logged, or null.</param>
    /// <returns>The generator.</returns>
    public static PluginGenerator ForThisBridge(IBridgeLog? log = null) => new(ThisBridgeSources, ThisBridgeVersion, log);

    /// <summary>Generates the sides <c>generate.json</c> names, with this bridge's sources and version.</summary>
    /// <param name="dataRoot">The data root.</param>
    /// <param name="package">The current knowledge package, or null when none is installed.</param>
    /// <param name="log">Where outcomes are logged, or null.</param>
    /// <returns>Each side's outcome; <see cref="PluginGenerationResult.NotConfigured"/> without <c>generate.json</c>.</returns>
    /// <exception cref="PluginGenerationException"><c>generate.json</c> is malformed.</exception>
    public static PluginGenerationResult Generate(DataRoot dataRoot, KnowledgePackage? package, IBridgeLog? log = null) =>
        ForThisBridge(log).GenerateSides(dataRoot, package);

    /// <summary>Whether a side <c>generate.json</c> names is stale for this bridge and <paramref name="package"/>.</summary>
    /// <param name="dataRoot">The data root.</param>
    /// <param name="package">The current knowledge package, or null.</param>
    /// <returns>True when a side needs generating; false without <c>generate.json</c>.</returns>
    /// <exception cref="PluginGenerationException"><c>generate.json</c> is malformed.</exception>
    public static bool IsStale(DataRoot dataRoot, KnowledgePackage? package) => ForThisBridge().StaleSides(dataRoot, package).Count > 0;

    /// <summary>
    /// The plugin version (SPEC/03 §15, R12-21): <c>&lt;major.minor.patch&gt;+&lt;bridge commit, 7 hex&gt;.k&lt;package version&gt;</c>,
    /// for example <c>0.1.0+8de34d4.k2.0.0</c>: one <c>+</c>, valid SemVer. The commit is the start of
    /// the bridge version's build metadata when that is a commit id (the SDK adds it when the build ran
    /// in a git checkout); without one, or without a package, that part is left out.
    /// </summary>
    /// <param name="bridgeVersion">The bridge's informational version.</param>
    /// <param name="packageVersion">The package version, or null.</param>
    /// <returns>The plugin version.</returns>
    public static string PluginVersion(string bridgeVersion, string? packageVersion)
    {
        ArgumentNullException.ThrowIfNull(bridgeVersion);
        var match = BridgeVersionPattern().Match(bridgeVersion);
        if (!match.Success)
            throw new ArgumentException($"'{bridgeVersion}' is not a SemVer version.", nameof(bridgeVersion));
        var build = new List<string>();
        var metadata = match.Groups["build"].Value;
        if (CommitPattern().IsMatch(metadata))
            build.Add(metadata[..7]);
        if (packageVersion is not null)
            build.Add("k" + NotBuildCharacter().Replace(packageVersion.Replace('+', '.'), "-"));
        return build.Count == 0 ? match.Groups["core"].Value : match.Groups["core"].Value + "+" + string.Join('.', build);
    }

    /// <summary>The stamp a side generated now for <paramref name="package"/> carries.</summary>
    /// <param name="package">The current knowledge package, or null.</param>
    /// <returns>The stamp.</returns>
    public PluginStamp StampFor(KnowledgePackage? package) => new(_bridgeVersion, package?.Version, Format);

    /// <summary>Generates the sides <c>generate.json</c> names, each into its staging folder, then swapped in.</summary>
    /// <param name="dataRoot">The data root.</param>
    /// <param name="package">The current knowledge package, or null when none is installed.</param>
    /// <returns>Each side's outcome; <see cref="PluginGenerationResult.NotConfigured"/> without <c>generate.json</c>.</returns>
    /// <exception cref="PluginGenerationException"><c>generate.json</c> is malformed.</exception>
    public PluginGenerationResult GenerateSides(DataRoot dataRoot, KnowledgePackage? package)
    {
        ArgumentNullException.ThrowIfNull(dataRoot);
        var sides = PluginSides.Read(dataRoot);
        if (sides is null)
        {
            _log?.Event("plugin.skipped", $"no {PluginSides.PathFor(dataRoot)}: the plugin is not generated");
            return PluginGenerationResult.NotConfigured;
        }
        var results = new List<PluginSideResult>();
        foreach (var side in sides.Names)
        {
            try
            {
                var target = GenerateSide(dataRoot, side, sides, package);
                var detail = $"{target}, plugin version {PluginVersion(_bridgeVersion, package?.Version)}";
                _log?.Event("plugin.generated", $"{side}: {detail}");
                results.Add(new PluginSideResult(side, PluginSideOutcome.Generated, detail));
            }
            catch (PluginFolderNotOwnedException ex)
            {
                _log?.Event("plugin.refused", $"{side}: {ex.Message}");
                results.Add(new PluginSideResult(side, PluginSideOutcome.Refused, ex.Message));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PluginGenerationException)
            {
                _log?.Event("plugin.failed", $"{side}: {ex.Message}");
                results.Add(new PluginSideResult(side, PluginSideOutcome.Failed, ex.Message));
            }
        }
        return new PluginGenerationResult(true, results);
    }

    /// <summary>The sides <c>generate.json</c> names whose stamp is missing, unreadable or not <see cref="StampFor"/>.</summary>
    /// <param name="dataRoot">The data root.</param>
    /// <param name="package">The current knowledge package, or null.</param>
    /// <returns>The stale sides; none without <c>generate.json</c>.</returns>
    /// <exception cref="PluginGenerationException"><c>generate.json</c> is malformed.</exception>
    public IReadOnlyList<string> StaleSides(DataRoot dataRoot, KnowledgePackage? package)
    {
        ArgumentNullException.ThrowIfNull(dataRoot);
        var sides = PluginSides.Read(dataRoot);
        if (sides is null)
            return [];
        var expected = StampFor(package);
        return [.. sides.Names.Where(side => ReadStamp(Path.Combine(dataRoot.PluginDir, side, StampFileName)) != expected)];
    }

    /// <summary>A side's stamp, or null when it is missing or unreadable.</summary>
    /// <param name="path">The stamp file.</param>
    /// <returns>The stamp.</returns>
    public static PluginStamp? ReadStamp(string path)
    {
        try
        {
            if (!File.Exists(path) || JsonNode.Parse(File.ReadAllText(path)) is not JsonObject json)
                return null;
            if (json["bridge"] is not JsonValue bridge || bridge.GetValueKind() != JsonValueKind.String
                || json["generator"] is not JsonValue generator || generator.GetValueKind() != JsonValueKind.Number
                || !json.TryGetPropertyValue("package", out var package))
                return null;
            string? packageVersion = null;
            if (package is not null)
            {
                if (package is not JsonValue p || p.GetValueKind() != JsonValueKind.String)
                    return null;
                packageVersion = p.GetValue<string>();
            }
            return generator.TryGetValue<int>(out var format) ? new PluginStamp(bridge.GetValue<string>(), packageVersion, format) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private string GenerateSide(DataRoot dataRoot, string side, PluginSides sides, KnowledgePackage? package)
    {
        var target = Path.Combine(dataRoot.PluginDir, side);
        var staging = target + ".staging";
        // Refused before any work, so a foreign folder costs nothing.
        PluginFolders.AssertOwnedOrMissing(target);
        Directory.CreateDirectory(dataRoot.PluginDir);
        PluginFolders.CreateOwned(staging);
        try
        {
            Fill(staging, side, sides, dataRoot, package);
            PluginFolders.Swap(staging, target, _renameRetryDelay);
        }
        finally
        {
            // Gone after a swap; after a failure the old side is in place and the staging folder goes.
            PluginFolders.TryDeleteOwned(staging);
        }
        return target;
    }

    private void Fill(string staging, string side, PluginSides sides, DataRoot dataRoot, KnowledgePackage? package)
    {
        CopyTree(Source("common"), staging);
        CopyTree(Source(side), staging);

        var suffix = InstanceName.Suffix(dataRoot.Instance);
        string[] instanceArgs = dataRoot.Instance is { } instance ? ["--instance", instance] : [];

        var marketplacePath = Path.Combine(staging, ".claude-plugin", "marketplace.json");
        var marketplace = PluginJson.ReadObject(marketplacePath);
        Set(marketplace, "name", "sw-agent-local" + suffix, marketplacePath);
        PluginJson.WriteFile(marketplacePath, marketplace);

        var pluginJsonPath = Path.Combine(staging, "sw-agent", ".claude-plugin", "plugin.json");
        var pluginJson = PluginJson.ReadObject(pluginJsonPath);
        Set(pluginJson, "version", PluginVersion(_bridgeVersion, package?.Version), pluginJsonPath);
        PluginJson.WriteFile(pluginJsonPath, pluginJson);

        var mcpPath = Path.Combine(staging, "sw-agent", ".mcp.json");
        var mcp = PluginJson.ReadObject(mcpPath);
        var server = (mcp["mcpServers"] as JsonObject)?["swagent"] as JsonObject
            ?? throw new PluginGenerationException($"{mcpPath}: has no 'mcpServers.swagent' object.");
        var hooksPath = Path.Combine(staging, "sw-agent", "hooks", "hooks.json");
        var hooks = PluginJson.ReadObject(hooksPath);
        var preToolUse = (hooks["hooks"] as JsonObject)?["PreToolUse"] as JsonArray
            ?? throw new PluginGenerationException($"{hooksPath}: has no 'hooks.PreToolUse' array.");
        if (side == PluginSides.WindowsSide)
        {
            var shim = dataRoot.ShimPath;
            Set(server, "command", shim, mcpPath);
            Set(server, "args", Strings(["--caller", "windows", .. instanceArgs]), mcpPath);
            foreach (var group in preToolUse)
            {
                var groupHooks = (group as JsonObject)?["hooks"] as JsonArray
                    ?? throw new PluginGenerationException($"{hooksPath}: a PreToolUse group has no 'hooks' array.");
                foreach (var hook in groupHooks)
                    Set(hook as JsonObject ?? throw new PluginGenerationException($"{hooksPath}: a hook is not an object."), "command", shim, hooksPath);
            }
        }
        else
        {
            // sh -c 'exec "$HOME/.local/bin/<launcher>" ...': one build for every distro and user name.
            var command = string.Join(' ', ["exec \"$HOME/.local/bin/sw-agent-shim" + suffix + "\"", .. instanceArgs]);
            Set(server, "args", Strings(["-c", command]), mcpPath);
            var denyCheck = WslTemplate.Expand(Path.Combine(_sourceDir, WslTemplatesFolderName, DenyCheckTemplateName), sides.WslDataRoot!);
            PluginText.WriteFile(Path.Combine(staging, "sw-agent", "hooks", "deny-check.sh"), denyCheck);
        }
        PluginJson.WriteFile(mcpPath, mcp);
        PluginJson.WriteFile(hooksPath, hooks);

        var skillPath = Path.Combine(staging, "sw-agent", "skills", "sw-agent", "SKILL.md");
        if (!File.Exists(skillPath))
            throw new PluginGenerationException($"The plugin sources have no {Path.Combine(_sourceDir, "common", "sw-agent", "skills", "sw-agent", "SKILL.md")}.");
        PluginText.WriteFile(skillPath, SkillTemplate.Fill(PluginText.ReadFile(skillPath), package, skillPath).ReplaceLineEndings("\n"));

        if (package is not null)
            CopyPackageSkills(package, Path.Combine(staging, "sw-agent"));

        var stamp = StampFor(package);
        PluginJson.WriteFile(Path.Combine(staging, StampFileName), new JsonObject
        {
            ["bridge"] = stamp.Bridge,
            ["package"] = stamp.Package,
            ["generator"] = stamp.Generator,
        });
    }

    /// <summary>The package's two skill folders, copied byte for byte into the plugin's <c>skills\</c>.</summary>
    private static void CopyPackageSkills(KnowledgePackage package, string pluginDir)
    {
        foreach (var folder in PackageSkillFolders)
        {
            var files = package.Files.Where(f => f.Path.StartsWith(folder, StringComparison.Ordinal)).ToList();
            if (files.Count == 0)
                throw new PluginGenerationException($"The knowledge package {package.Version} ({package.Root}) has no {folder}.");
            foreach (var file in files)
            {
                var segments = file.Path.Split('/');
                if (segments.Any(s => s is "" or "." or ".." || s.Contains('\\', StringComparison.Ordinal) || s.Contains(':', StringComparison.Ordinal)))
                    throw new PluginGenerationException($"The knowledge package {package.Version} lists '{file.Path}', which is not a relative path inside the package.");
                var source = Path.Combine([package.Root, .. segments]);
                var dest = Path.Combine([pluginDir, .. segments]);
                if (File.Exists(dest))
                    throw new PluginGenerationException($"The knowledge package's {file.Path} would replace SW-Agent's own plugin file.");
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(source, dest);
            }
        }
    }

    private string Source(string layer)
    {
        var dir = Path.Combine(_sourceDir, layer);
        return Directory.Exists(dir)
            ? dir
            : throw new PluginGenerationException($"The plugin sources have no {dir}.");
    }

    /// <summary>Copies every file under <paramref name="source"/> into <paramref name="dest"/>, replacing files of the same path.</summary>
    private static void CopyTree(string source, string dest)
    {
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(dest, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    /// <summary>Replaces an existing member's value (one that is missing means the source is not what the generator fills).</summary>
    private static void Set(JsonObject obj, string name, JsonNode? value, string where)
    {
        if (!obj.ContainsKey(name))
            throw new PluginGenerationException($"{where}: has no '{name}' to fill in.");
        obj[name] = value;
    }

    private static JsonArray Strings(IEnumerable<string> values) => new([.. values.Select(v => (JsonNode?)v)]);

    [GeneratedRegex(@"^(?<core>(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*))(-[0-9A-Za-z.-]+)?(\+(?<build>[0-9A-Za-z.-]+))?$", RegexOptions.CultureInvariant)]
    private static partial Regex BridgeVersionPattern();

    [GeneratedRegex(@"^[0-9a-f]{7,40}(\.|$)", RegexOptions.CultureInvariant)]
    private static partial Regex CommitPattern();

    [GeneratedRegex("[^0-9A-Za-z.-]", RegexOptions.CultureInvariant)]
    private static partial Regex NotBuildCharacter();
}
