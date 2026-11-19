using System.IO;
using Microsoft.Data.Sqlite;
using SwAgent.Bridge.Tools;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Paths;

namespace SwAgent.Bridge.Knowledge;

/// <summary>
/// The bridge's knowledge tools over the installed package (SPEC/01 §9, SPEC/03 §11–§12): the package is
/// <c>&lt;data root&gt;\skills\&lt;version&gt;\</c> and its index <c>&lt;data root&gt;\index\&lt;version&gt;-&lt;sha8&gt;.db</c>,
/// built if missing. Loaded on first use (the bridge calls <see cref="TryLoad"/> at start, off the UI
/// thread, so the first call does not pay for an index build); while the package is missing or
/// unreadable every tool answers <c>not_found</c> saying so, and the next call tries again, so a
/// package installed while the bridge runs is picked up. Knowledge tools answer in every worker
/// state (SPEC/01 §5.4): nothing here touches the worker. Thread-safe.
/// </summary>
internal sealed class KnowledgeService : IDisposable
{
    private readonly Lock _gate = new();
    private readonly string _packageDir;
    private readonly string _skillsDir;
    private readonly string _cloneDir;
    private readonly string _indexDir;
    private readonly string? _instance;
    private readonly IPathSystem? _drives;
    private KnowledgeTools? _tools;
    private KnowledgeIndex? _index;
    private bool _disposed;

    /// <summary>The knowledge tools for one package version under a data root.</summary>
    /// <param name="dataRoot">The data root.</param>
    /// <param name="packageVersion">The package version, such as <see cref="KnowledgePin.PackageVersion"/>.</param>
    /// <param name="drives">Mapped-drive answers for paths rendered for WSL callers; null treats every drive as fixed.</param>
    public KnowledgeService(DataRoot dataRoot, string packageVersion, IPathSystem? drives)
    {
        ArgumentNullException.ThrowIfNull(dataRoot);
        PackageVersion = packageVersion;
        _drives = drives;
        _packageDir = dataRoot.SkillsVersionDir(packageVersion);
        _skillsDir = dataRoot.SkillsDir;
        _cloneDir = Path.Combine(dataRoot.CacheDir, "SW-Macro-Database");
        _instance = dataRoot.Instance;
        _indexDir = dataRoot.IndexDir;
    }

    /// <summary>The package version this service reads.</summary>
    public string PackageVersion { get; }

    /// <summary>Whether the package is loaded and its index open.</summary>
    public bool IsLoaded
    {
        get
        {
            lock (_gate)
                return _tools is not null;
        }
    }

    /// <summary>The service for the package pinned in <c>knowledge.pin</c>.</summary>
    /// <param name="dataRoot">The data root.</param>
    /// <returns>The service.</returns>
    public static KnowledgeService ForPinnedPackage(DataRoot dataRoot) =>
        new(dataRoot, KnowledgePin.PackageVersion, new WindowsPathSystem());

    /// <summary>Loads the package and opens its index, building the index when it is missing. Idempotent.</summary>
    /// <param name="problem">Why the package could not be loaded, for the agent and the tray.</param>
    /// <returns>Whether the tools are ready.</returns>
    public bool TryLoad(out string? problem)
    {
        lock (_gate)
            return LoadLocked(out problem) is not null;
    }

    /// <inheritdoc cref="KnowledgeTools.DbSearch"/>
    public ToolResult DbSearch(string? query, int k = KnowledgeTools.DefaultK) => Run(t => t.DbSearch(query, k));

    /// <inheritdoc cref="KnowledgeTools.DbEntry"/>
    public ToolResult DbEntry(string? id, string? section, CallerInfo caller) => Run(t => t.DbEntry(id, section, caller));

    /// <inheritdoc cref="KnowledgeTools.ScriptsList"/>
    public ToolResult ScriptsList() => Run(t => t.ScriptsList());

    /// <inheritdoc cref="KnowledgeTools.ApiStatus"/>
    public ToolResult ApiStatus(string? member) => Run(t => t.ApiStatus(member));

    /// <inheritdoc cref="KnowledgeTools.GotchasFor"/>
    public ToolResult GotchasFor(IReadOnlyList<string>? members, string? topic, string? language) => Run(t => t.GotchasFor(members, topic, language));

    /// <summary>Closes the index's pooled connections.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _tools = null;
            _index?.Dispose();
            _index = null;
        }
    }

    /// <summary>
    /// How to install the pinned package (SPEC/01 §9, §10): the dev install, which builds it (for this
    /// data root's test instance, if it has one), or the package script on its own.
    /// </summary>
    /// <param name="replace">Whether a folder of the wrong package is in the way, which the scripts replace only when forced.</param>
    private string InstallHint(bool replace) =>
        $"Install it on Windows from the SW-Agent repository with tools\\dev-install.ps1{(_instance is null ? "" : " -Instance " + _instance)}{(replace ? " -ForceKnowledge" : "")}, " +
        $"or build only the package with tools\\build-knowledge-package.ps1 -Clone \"{_cloneDir}\" -SkillsDir \"{_skillsDir}\"{(replace ? " -Force" : "")}; then restart SW-Agent.";

    private ToolResult Run(Func<KnowledgeTools, ToolResult> call)
    {
        KnowledgeTools? tools;
        string? problem;
        lock (_gate)
            tools = LoadLocked(out problem);
        return tools is null ? ToolResult.Failure(ErrorCode.NotFound, problem!) : call(tools);
    }

    /// <summary>The loaded tools, loading them first if needed; null with the reason when they cannot be loaded. Holds <see cref="_gate"/>.</summary>
    private KnowledgeTools? LoadLocked(out string? problem)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        problem = null;
        if (_tools is not null)
            return _tools;
        if (!File.Exists(Path.Combine(_packageDir, "package.json")))
        {
            // A folder without package.json is in the way of the script unless it is told to replace it.
            problem = $"The knowledge package {PackageVersion} is not installed (expected at {_packageDir}). {InstallHint(replace: Directory.Exists(_packageDir))}";
            return null;
        }
        try
        {
            var package = KnowledgePackage.Load(_packageDir);
            if (!string.Equals(package.Version, PackageVersion, StringComparison.Ordinal))
            {
                problem = $"The knowledge package at {_packageDir} is version {package.Version} (its package.json), not {PackageVersion} as this bridge expects (knowledge.pin). {InstallHint(replace: true)}";
                return null;
            }
            _index = KnowledgeIndex.OpenOrBuild(KnowledgeIndex.PathFor(_indexDir, package), package);
            return _tools = new KnowledgeTools(package, _index, _drives);
        }
        catch (Exception ex) when (ex is KnowledgePackageException or SqliteException or IOException or UnauthorizedAccessException)
        {
            // A malformed package needs replacing; an index or file-system error does not call for a rebuild.
            problem = ex is KnowledgePackageException
                ? $"The knowledge package {PackageVersion} at {_packageDir} cannot be used: {ex.Message} {InstallHint(replace: true)}"
                : $"The knowledge package {PackageVersion} at {_packageDir} cannot be used: {ex.Message}";
            return null;
        }
    }
}
