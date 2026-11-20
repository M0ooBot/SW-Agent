using System.Text.Json;
using SwAgent.Bridge.Tools;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Paths;

namespace SwAgent.Bridge.Knowledge;

/// <summary>
/// The bridge's knowledge tools over the current package (SPEC/01 §9, SPEC/03 §11–§13.4): the package the knowledge
/// queue (<see cref="KnowledgeUpdater"/>) switches it to, under <c>&lt;data root&gt;\skills\&lt;version&gt;\</c> with its index
/// <c>index\&lt;version&gt;-&lt;sha8&gt;.db</c>. <b>The switch</b> (SPEC/03 §13.4): the new package's index is opened (built if
/// missing) before the service's lock is taken, then one reference is swapped; lookups in flight finish on the old one,
/// whose connection pool is cleared when the last of them ends. Lookups never wait for a download, a verification or an
/// install, only for that swap. While no package is loaded every tool answers <c>not_found</c> with the reason the queue
/// gave (<see cref="Unavailable"/>). Knowledge tools answer in every worker state (SPEC/01 §5.4). Thread-safe.
/// </summary>
internal sealed class KnowledgeService : IDisposable
{
    /// <summary>What lookups answer before the queue's first operation has loaded the current package.</summary>
    public const string LoadingProblem = "The knowledge package is loading; try again in a moment.";

    private readonly Lock _gate = new();
    private readonly DataRoot _dataRoot;
    private readonly IPathSystem? _drives;
    private Loaded? _loaded;
    private readonly List<Loaded> _retired = [];
    private string _problem = LoadingProblem;
    private bool _disposed;

    /// <summary>The knowledge tools of a data root, with nothing loaded yet.</summary>
    /// <param name="dataRoot">The data root.</param>
    /// <param name="drives">Mapped-drive answers for paths rendered for WSL callers; null treats every drive as fixed.</param>
    public KnowledgeService(DataRoot dataRoot, IPathSystem? drives)
    {
        _dataRoot = dataRoot ?? throw new ArgumentNullException(nameof(dataRoot));
        _drives = drives;
    }

    /// <summary>The service the product uses.</summary>
    /// <param name="dataRoot">The data root.</param>
    /// <returns>The service.</returns>
    public static KnowledgeService ForProduct(DataRoot dataRoot) => new(dataRoot, new WindowsPathSystem());

    /// <summary>The version lookups answer from now, or null (read live: <c>sw_status</c>'s <c>versions.package</c>).</summary>
    public string? PackageVersion
    {
        get
        {
            lock (_gate)
                return _loaded?.Package.Version;
        }
    }

    /// <summary>The package lookups answer from now, or null.</summary>
    public KnowledgePackage? Package
    {
        get
        {
            lock (_gate)
                return _loaded?.Package;
        }
    }

    internal bool IsCurrent(KnowledgePackage package, string? verifiedManifestSha256)
    {
        lock (_gate)
            return _loaded is { } loaded && loaded.Package == package && loaded.VerifiedManifestSha256 == verifiedManifestSha256;
    }

    /// <summary>Versions that still have open lookups, plus the loaded version for new lookups.</summary>
    public HashSet<string> ProtectedVersions()
    {
        lock (_gate)
        {
            _retired.RemoveAll(loaded => !loaded.InUse);
            var versions = _retired.Select(loaded => loaded.Package.Version).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (_loaded is { } loaded)
                versions.Add(loaded.Package.Version);
            return versions;
        }
    }

    /// <summary>Whether a package is loaded.</summary>
    public bool IsLoaded
    {
        get
        {
            lock (_gate)
                return _loaded is not null;
        }
    }

    /// <summary>Why nothing is loaded (what lookups answer), or null when a package is.</summary>
    public string? Problem
    {
        get
        {
            lock (_gate)
                return _loaded is null ? _problem : null;
        }
    }

    /// <summary>
    /// Switches lookups to a package: opens its index (building it when missing) first, then swaps (SPEC/03 §13.4). Call
    /// under the knowledge lock (it may write <c>index\</c>).
    /// </summary>
    /// <param name="package">The package, loaded from its installed folder.</param>
    /// <exception cref="KnowledgePackageException">The package's index cannot be built from its <c>search.sql</c>.</exception>
    /// <exception cref="Microsoft.Data.Sqlite.SqliteException">The index cannot be opened.</exception>
    /// <exception cref="System.IO.IOException">The index cannot be written.</exception>
    /// <param name="verifiedManifestSha256">The installed manifest digest from the verifier, if available.</param>
    public void Switch(KnowledgePackage package, string? verifiedManifestSha256 = null)
    {
        ArgumentNullException.ThrowIfNull(package);
        var index = KnowledgeIndex.OpenOrBuild(KnowledgeIndex.PathFor(_dataRoot, package), package);
        var next = new Loaded(package, index, new KnowledgeTools(package, index, _drives), verifiedManifestSha256);
        Loaded? old;
        lock (_gate)
        {
            if (_disposed)
            {
                next.Retire();
                throw new ObjectDisposedException(nameof(KnowledgeService));
            }
            old = _loaded;
            _loaded = next;
            if (old is not null)
                _retired.Add(old);
        }
        old?.Retire();
    }

    /// <summary>Drops the loaded package (if any): lookups answer <c>not_found</c> with this text until the next switch.</summary>
    /// <param name="problem">Why there is no package, for the agent.</param>
    public void Unavailable(string problem)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(problem);
        Loaded? old;
        lock (_gate)
        {
            old = _loaded;
            _loaded = null;
            _problem = problem;
            if (old is not null)
                _retired.Add(old);
        }
        old?.Retire();
    }

    /// <summary>Sets what lookups answer while nothing is loaded, keeping a loaded package.</summary>
    /// <param name="problem">The text.</param>
    public void SetProblem(string problem)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(problem);
        lock (_gate)
            _problem = problem;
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

    /// <summary>Resolves and checks script bytes while holding the active package's lookup lease.</summary>
    public PackagedScriptResolution ResolveScript(string id, JsonElement parameters, bool dryRun, CallerInfo caller) =>
        WithPackage(loaded => PackagedScriptResolution.Resolve(loaded.Package, loaded.VerifiedManifestSha256, id, parameters, dryRun, caller),
            problem => PackagedScriptResolution.Failed(ErrorCode.NotFound, problem));

    /// <summary>Closes the index's pooled connections (once the lookups in flight end).</summary>
    public void Dispose()
    {
        Loaded? old;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            old = _loaded;
            _loaded = null;
        }
        old?.Retire();
    }

    private ToolResult Run(Func<KnowledgeTools, ToolResult> call) =>
        WithPackage(loaded => call(loaded.Tools), problem => ToolResult.Failure(ErrorCode.NotFound, problem));

    private T WithPackage<T>(Func<Loaded, T> call, Func<string, T> unavailable)
    {
        Loaded? loaded;
        string problem;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            loaded = _loaded;
            problem = _problem;
            loaded?.Enter();
        }
        if (loaded is null)
            return unavailable(problem);
        try
        {
            return call(loaded);
        }
        finally
        {
            loaded.Exit();
        }
    }

    /// <summary>A loaded package with its index and the lookups using it; its pool is cleared once retired and unused.</summary>
    private sealed class Loaded(KnowledgePackage package, KnowledgeIndex index, KnowledgeTools tools, string? verifiedManifestSha256)
    {
        private readonly Lock _gate = new();
        private int _users;
        private bool _retired;

        public KnowledgePackage Package => package;

        public KnowledgeTools Tools => tools;

        public string? VerifiedManifestSha256 => verifiedManifestSha256;

        public bool InUse
        {
            get
            {
                lock (_gate)
                    return _users > 0;
            }
        }

        public void Enter()
        {
            lock (_gate)
                _users++;
        }

        public void Exit()
        {
            lock (_gate)
            {
                if (--_users > 0 || !_retired)
                    return;
            }
            index.Dispose();
        }

        public void Retire()
        {
            lock (_gate)
            {
                _retired = true;
                if (_users > 0)
                    return;
            }
            index.Dispose();
        }
    }
}
