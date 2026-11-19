using System.Globalization;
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
/// <param name="Side"><c>windows</c> or <c>wsl</c>.</param>
/// <param name="Outcome">What happened.</param>
/// <param name="Detail">The folder and plugin version when generated, else the reason.</param>
/// <param name="Warning">
/// For a side generated with something left undone that the next run repairs (its stamp could not be
/// written, so it reads as stale and is generated again), what that was; else null.
/// </param>
internal sealed record PluginSideResult(string Side, PluginSideOutcome Outcome, string Detail, string? Warning = null);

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
/// is stale when its stamp differs from the one the running bridge would write.
/// </summary>
/// <param name="Bridge">The generating bridge's version (its informational version).</param>
/// <param name="Package">The knowledge package's version, or null when none was installed.</param>
/// <param name="PackageSha256">The SHA-256 of the package's <c>package.json</c> (its identity: a same-version package with other content differs here), or null.</param>
/// <param name="Generator">The generator's format number, <see cref="PluginGenerator.Format"/>.</param>
internal sealed record PluginStamp(string Bridge, string? Package, string? PackageSha256, int Generator);

/// <summary>
/// Generates SW-Agent's Claude Code plugin into the data root's two local marketplaces,
/// <c>plugin\windows\</c> and <c>plugin\wsl\</c> (SPEC/03 §15, SPEC/01 §10), with what the dev
/// install's PowerShell filled in before (tools/dev-install.ps1 <c>New-Marketplace</c>), plus Phase C's
/// additions.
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
/// <b>Generation folders</b> (SPEC/03 §15): a side holds its marketplace,
/// <c>.claude-plugin\marketplace.json</c>, and the plugin in a generation folder <c>sw-agent-&lt;n&gt;\</c>
/// that the marketplace's <c>source</c> names. Each generation writes a new folder, never renamed, and
/// then replaces <c>marketplace.json</c> in one rename to point at it; Claude Code reads a local
/// marketplace's plugin from the folder its source names at each session start, with no update command
/// (docs/reviews/2026-11-19-c3a-source-switch-experiment.md). So a session holding files of the old
/// generation never blocks a new one, and a failure leaves the side on its old generation. An older
/// generation is deleted once its successor has been current for <see cref="RetiredGenerationGrace"/>
/// (a running session reads its skills and, in WSL, its deny hook from the folder it started with) and
/// it is not in use; the legacy <c>sw-agent\</c> folder of a dev-install generation counts as generation 0.
/// A side folder that exists without the ownership marker is refused. The caller holds the knowledge
/// lock (SPEC/03 §13.1), so no other writer of <c>plugin\</c> runs.
/// </para>
/// </remarks>
internal sealed partial class PluginGenerator
{
    /// <summary>The generator's format number, in each side's stamp: bumped when the output changes for the same bridge and package.</summary>
    public const int Format = 2;

    /// <summary>The stamp's file name in each side's folder.</summary>
    public const string StampFileName = ".sw-agent-generated.json";

    /// <summary>The plugin's folder name in the sources; a generation folder is <c>&lt;this&gt;-&lt;n&gt;</c>.</summary>
    public const string PluginFolderName = "sw-agent";

    /// <summary>The sources' folder name beside the bridge.</summary>
    public const string SourceFolderName = "plugin";

    /// <summary>The folder of the WSL script templates inside the sources.</summary>
    public const string WslTemplatesFolderName = "wsl-templates";

    /// <summary>The WSL deny hook's template in <see cref="WslTemplatesFolderName"/>.</summary>
    public const string DenyCheckTemplateName = "sw-agent-deny-check.sh";

    /// <summary>The package skill folders copied into the plugin, with a final <c>/</c>.</summary>
    public static readonly IReadOnlyList<string> PackageSkillFolders = ["skills/sw-macro-database/", "skills/sw-macro-contribute/"];

    /// <summary>How long an older generation is kept after its successor became current: sessions started on it still read it.</summary>
    public static readonly TimeSpan RetiredGenerationGrace = TimeSpan.FromDays(7);

    private static readonly string MarketplaceRelativePath = Path.Combine(".claude-plugin", "marketplace.json");

    private readonly string _sourceDir;
    private readonly string _bridgeVersion;
    private readonly IBridgeLog? _log;
    private readonly TimeSpan _retryDelay;
    private readonly TimeProvider _time;

    /// <summary>A generator reading <paramref name="sourceDir"/>.</summary>
    /// <param name="sourceDir">The plugin sources (<c>common\</c>, <c>windows\</c>, <c>wsl\</c>, <c>wsl-templates\</c>).</param>
    /// <param name="bridgeVersion">The bridge's informational version, such as <c>0.1.0+8de34d4…</c>.</param>
    /// <param name="log">Where outcomes are logged, or null.</param>
    /// <param name="retryDelay">The wait between attempts to replace a file; <see cref="PluginFolders.RetryDelay"/> when null.</param>
    /// <param name="time">The clock older generations are aged by; the system clock when null.</param>
    public PluginGenerator(string sourceDir, string bridgeVersion, IBridgeLog? log = null, TimeSpan? retryDelay = null, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDir);
        ArgumentException.ThrowIfNullOrWhiteSpace(bridgeVersion);
        _sourceDir = sourceDir;
        _bridgeVersion = bridgeVersion;
        _log = log;
        _retryDelay = retryDelay ?? PluginFolders.RetryDelay;
        _time = time ?? TimeProvider.System;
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
    /// in a git checkout; a build from a copy without <c>.git</c> has none); without one, or without a
    /// package, that part is left out. A prerelease of the bridge version is dropped, as §15's
    /// <c>&lt;major.minor.patch&gt;</c> says.
    /// </summary>
    /// <param name="bridgeVersion">The bridge's informational version.</param>
    /// <param name="packageVersion">The package version, or null.</param>
    /// <returns>The plugin version.</returns>
    /// <exception cref="PluginGenerationException">The bridge version is not SemVer.</exception>
    public static string PluginVersion(string bridgeVersion, string? packageVersion)
    {
        ArgumentNullException.ThrowIfNull(bridgeVersion);
        var match = BridgeVersionPattern().Match(bridgeVersion);
        if (!match.Success)
            throw new PluginGenerationException($"The bridge version '{bridgeVersion}' is not a SemVer version, so no plugin version can be made from it.");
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
    public PluginStamp StampFor(KnowledgePackage? package) => new(_bridgeVersion, package?.Version, package?.PackageJsonSha256, Format);

    /// <summary>Generates the sides <c>generate.json</c> names, each into a new generation folder that its marketplace then names.</summary>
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
                var (detail, warning) = GenerateSide(dataRoot, side, sides, package);
                _log?.Event("plugin.generated", $"{side}: {detail}");
                if (warning is not null)
                    _log?.Event("plugin.stampFailed", $"{side}: {warning}");
                results.Add(new PluginSideResult(side, PluginSideOutcome.Generated, detail, warning));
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

    /// <summary>
    /// The sides <c>generate.json</c> names whose stamp is missing, unreadable or not <see cref="StampFor"/>, or
    /// whose marketplace does not name an existing generation folder.
    /// </summary>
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
        return [.. sides.Names.Where(side =>
        {
            var sideDir = Path.Combine(dataRoot.PluginDir, side);
            return ReadStamp(Path.Combine(sideDir, StampFileName)) != expected
                || CurrentGenerationFolder(sideDir) is not { } current
                || !Directory.Exists(current);
        })];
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
                || !OptionalText(json, "package", out var package)
                || !OptionalText(json, "packageSha256", out var packageSha256))
                return null;
            return generator.TryGetValue<int>(out var format) ? new PluginStamp(bridge.GetValue<string>(), package, packageSha256, format) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>The generation folder a side's marketplace names, or null when its marketplace is missing or names none.</summary>
    /// <param name="sideDir">The side folder.</param>
    /// <returns>The folder's path (which may not exist).</returns>
    public static string? CurrentGenerationFolder(string sideDir)
    {
        try
        {
            var path = Path.Combine(sideDir, MarketplaceRelativePath);
            if (!File.Exists(path) || JsonNode.Parse(File.ReadAllText(path)) is not JsonObject marketplace
                || marketplace["plugins"] is not JsonArray plugins || plugins.Count != 1
                || plugins[0]?["source"] is not JsonValue source || source.GetValueKind() != JsonValueKind.String)
                return null;
            var name = source.GetValue<string>();
            return name.StartsWith("./", StringComparison.Ordinal) && GenerationNumber(name[2..]) is not null
                ? Path.Combine(sideDir, name[2..])
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>The generation number of a folder name: <c>sw-agent-&lt;n&gt;</c> is n (1 or more), the legacy <c>sw-agent</c> is 0; null for any other name.</summary>
    /// <param name="folderName">The folder's name.</param>
    /// <returns>The number, or null.</returns>
    public static int? GenerationNumber(string folderName)
    {
        ArgumentNullException.ThrowIfNull(folderName);
        if (string.Equals(folderName, PluginFolderName, StringComparison.OrdinalIgnoreCase))
            return 0;
        var match = GenerationPattern().Match(folderName);
        return match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    private (string Detail, string? Warning) GenerateSide(DataRoot dataRoot, string side, PluginSides sides, KnowledgePackage? package)
    {
        var version = PluginVersion(_bridgeVersion, package?.Version);
        var sideDir = Path.Combine(dataRoot.PluginDir, side);
        // Refused before any work, so a foreign folder costs nothing.
        Directory.CreateDirectory(dataRoot.PluginDir);
        PluginFolders.EnsureOwned(sideDir);
        PluginFolders.SweepDeleting(sideDir);
        SweepPhaseBLeftovers(dataRoot.PluginDir, side);

        var previous = CurrentGenerationFolder(sideDir) is { } named ? GenerationNumber(Path.GetFileName(named)) : null;
        var generations = Generations(sideDir);
        var number = generations.Count == 0 ? 1 : generations.Max(g => g.Number) + 1;
        // A name already taken, by a file or by anything not counted as a generation, is never adopted.
        while (Directory.Exists(GenerationPath(sideDir, number)) || File.Exists(GenerationPath(sideDir, number)))
            number++;
        var generationDir = GenerationPath(sideDir, number);
        var generationName = Path.GetFileName(generationDir);
        var created = false;
        try
        {
            Directory.CreateDirectory(generationDir);
            created = true;
            var marketplace = Fill(generationDir, side, sides, dataRoot, package, version);
            Directory.CreateDirectory(Path.Combine(sideDir, ".claude-plugin"));
            // The switch: one rename replaces the marketplace, which now names the new generation.
            PluginFolders.ReplaceFile(Path.Combine(sideDir, MarketplaceRelativePath), Marketplace(marketplace, dataRoot, generationName), _retryDelay);
        }
        catch
        {
            // Nothing names it: a failed generation goes (only the folder this run made), and the side
            // stays on the one before.
            if (created)
                PluginFolders.TryRemove(generationDir);
            throw;
        }

        // Switched: the side is generated whatever follows. A stamp that cannot be written leaves the
        // side stale, so the next run generates it again.
        string? warning = null;
        var stamp = StampFor(package);
        try
        {
            PluginFolders.ReplaceFile(Path.Combine(sideDir, StampFileName), PluginJson.Format(new JsonObject
            {
                ["bridge"] = stamp.Bridge,
                ["package"] = stamp.Package,
                ["packageSha256"] = stamp.PackageSha256,
                ["generator"] = stamp.Generator,
            }), _retryDelay);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warning = $"its stamp {Path.Combine(sideDir, StampFileName)} could not be written ({ex.Message}), so the side reads as stale and is generated again";
        }
        RemoveOldGenerations(sideDir, number, previous);
        return ($"{generationDir}, plugin version {version}", warning);
    }

    /// <summary>
    /// Deletes what the dev install's swap of a whole side (Phase B) left beside it,
    /// <c>plugin\&lt;side&gt;.staging\</c> and <c>plugin\&lt;side&gt;.old-*\</c>, each only when it carries the
    /// ownership marker; one that cannot be deleted whole keeps its marker and goes at a later generation.
    /// </summary>
    private static void SweepPhaseBLeftovers(string pluginDir, string side)
    {
        foreach (var leftover in Directory.EnumerateDirectories(pluginDir, side + ".*"))
        {
            var name = Path.GetFileName(leftover);
            if (string.Equals(name, side + ".staging", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith(side + ".old-", StringComparison.OrdinalIgnoreCase))
                PluginFolders.TryDeleteOwned(leftover);
        }
    }

    private static string GenerationPath(string sideDir, int number) =>
        Path.Combine(sideDir, $"{PluginFolderName}-{number.ToString(CultureInfo.InvariantCulture)}");

    /// <summary>
    /// Deletes the generations other than <paramref name="current"/> that are due: one numbered above
    /// <paramref name="previous"/> (the generation the marketplace named before this one) at once, as no
    /// marketplace ever named it (a build stopped before its switch); any other once the generation after
    /// it has existed for <see cref="RetiredGenerationGrace"/>. Either only when not in use
    /// (<see cref="PluginFolders.TryRemove"/>); one in use is deleted by a later generation.
    /// </summary>
    private void RemoveOldGenerations(string sideDir, int current, int? previous)
    {
        var all = Generations(sideDir);
        var abandoned = all.Where(g => previous is { } p && g.Number > p && g.Number != current).ToList();
        var kept = all.Except(abandoned).ToList();
        var now = _time.GetUtcNow().UtcDateTime;
        var due = abandoned.Concat(kept.Where((g, i) =>
            g.Number < current && i + 1 < kept.Count && now - Directory.GetCreationTimeUtc(kept[i + 1].Path) >= RetiredGenerationGrace));
        foreach (var (_, path) in due.ToList())
        {
            if (!PluginFolders.TryRemove(path))
                _log?.Event("plugin.generationKept", $"{path} is in use; a later generation deletes it");
        }
    }

    /// <summary>The generation folders of a side, by number.</summary>
    private static List<(int Number, string Path)> Generations(string sideDir) =>
        [.. Directory.EnumerateDirectories(sideDir)
            .Select(path => (Number: GenerationNumber(Path.GetFileName(path)), Path: path))
            .Where(g => g.Number is not null)
            .Select(g => (g.Number!.Value, g.Path))
            .OrderBy(g => g.Item1)];

    /// <summary>The marketplace text: the name filled in, and its one plugin's source set to the generation folder.</summary>
    private static string Marketplace(JsonObject marketplace, DataRoot dataRoot, string generationName)
    {
        const string where = "the plugin sources' common/.claude-plugin/marketplace.json";
        Set(marketplace, "name", "sw-agent-local" + InstanceName.Suffix(dataRoot.Instance), where);
        if (marketplace["plugins"] is not JsonArray plugins || plugins.Count != 1 || plugins[0] is not JsonObject plugin
            || plugin["source"] is not JsonValue source || source.GetValueKind() != JsonValueKind.String || source.GetValue<string>() != "./" + PluginFolderName)
            throw new PluginGenerationException($"{where}: must list one plugin whose source is './{PluginFolderName}'.");
        plugin["source"] = "./" + generationName;
        return PluginJson.Format(marketplace);
    }

    /// <summary>Writes the plugin into the new generation folder; returns the marketplace template, which the side's switch writes.</summary>
    private JsonObject Fill(string generationDir, string side, PluginSides sides, DataRoot dataRoot, KnowledgePackage? package, string version)
    {
        JsonObject? marketplace = null;
        foreach (var layer in new[] { "common", side })
        {
            var source = Source(layer);
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(source, file);
                if (relative == MarketplaceRelativePath)
                {
                    marketplace = PluginJson.ReadObject(file);
                    continue;
                }
                var prefix = PluginFolderName + Path.DirectorySeparatorChar;
                if (!relative.StartsWith(prefix, StringComparison.Ordinal))
                    throw new PluginGenerationException($"The plugin sources hold {file}, which is neither the marketplace nor in {PluginFolderName}{Path.DirectorySeparatorChar}.");
                var target = Path.Combine(generationDir, relative[prefix.Length..]);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);
            }
        }
        if (marketplace is null)
            throw new PluginGenerationException($"The plugin sources have no {Path.Combine(_sourceDir, "common", MarketplaceRelativePath)}.");

        var suffix = InstanceName.Suffix(dataRoot.Instance);
        string[] instanceArgs = dataRoot.Instance is { } instance ? ["--instance", instance] : [];

        var pluginJsonPath = Path.Combine(generationDir, ".claude-plugin", "plugin.json");
        var pluginJson = PluginJson.ReadObject(pluginJsonPath);
        Set(pluginJson, "version", version, pluginJsonPath);
        PluginJson.WriteFile(pluginJsonPath, pluginJson);

        var mcpPath = Path.Combine(generationDir, ".mcp.json");
        var mcp = PluginJson.ReadObject(mcpPath);
        var server = (mcp["mcpServers"] as JsonObject)?["swagent"] as JsonObject
            ?? throw new PluginGenerationException($"{mcpPath}: has no 'mcpServers.swagent' object.");
        var hooksPath = Path.Combine(generationDir, "hooks", "hooks.json");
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
            PluginText.WriteFile(Path.Combine(generationDir, "hooks", "deny-check.sh"), denyCheck);
        }
        PluginJson.WriteFile(mcpPath, mcp);
        PluginJson.WriteFile(hooksPath, hooks);

        var skillPath = Path.Combine(generationDir, "skills", "sw-agent", "SKILL.md");
        if (!File.Exists(skillPath))
            throw new PluginGenerationException($"The plugin sources have no {Path.Combine(_sourceDir, "common", PluginFolderName, "skills", "sw-agent", "SKILL.md")}.");
        PluginText.WriteFile(skillPath, SkillTemplate.Fill(PluginText.ReadFile(skillPath), package, skillPath).ReplaceLineEndings("\n"));

        if (package is not null)
            CopyPackageSkills(package, generationDir);
        return marketplace;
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

    // Case-insensitive, as NTFS names are: SW-AGENT-2 is the folder sw-agent-2.
    [GeneratedRegex("^sw-agent-([1-9][0-9]{0,8})$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex GenerationPattern();

    /// <summary>A member that must be present, holding a string or null.</summary>
    private static bool OptionalText(JsonObject json, string name, out string? value)
    {
        value = null;
        if (!json.TryGetPropertyValue(name, out var node))
            return false;
        if (node is null)
            return true;
        if (node is not JsonValue text || text.GetValueKind() != JsonValueKind.String)
            return false;
        value = text.GetValue<string>();
        return true;
    }
}
