using System.IO;
using Microsoft.Data.Sqlite;
using SwAgent.Core;

namespace SwAgent.Bridge.Knowledge;

/// <summary>What the start-up repair found (SPEC/03 §13.4).</summary>
/// <param name="State">current.json after the repair (rewritten when the current package was unusable).</param>
/// <param name="Current">The current package, loaded and its index ready; null when there is none usable.</param>
/// <param name="Unusable">The version found unusable and why, or null.</param>
internal sealed record RepairOutcome(CurrentState State, KnowledgePackage? Current, (string Version, string Reason)? Unusable);

/// <summary>
/// The knowledge folders (SPEC/03 §13.1, §13.4), each method called by the holder of the knowledge lock: the start-up
/// repair every holder runs first, install, pending, install from pending, rollback, and the sweeps that keep only
/// <c>current</c>, <c>previous</c> and the pending package. Synchronous (it may wait out a rename's retries); the queue runs
/// it off the caller's thread. Renames are retried 10 times, 500 ms apart (R12-15: antivirus and the indexer hold fresh
/// files briefly); a target in the way that is neither current, previous nor pending is deleted first.
/// </summary>
internal sealed class KnowledgeStore
{
    /// <summary>How many times a rename is tried.</summary>
    public const int RenameAttempts = 10;

    /// <summary>The pause between two tries.</summary>
    public static readonly TimeSpan RenamePause = TimeSpan.FromMilliseconds(500);

    private readonly DataRoot _root;
    private readonly KnowledgePin _pin;
    private readonly SemanticVersion _kit;
    private readonly IBridgeLog _log;

    /// <summary>The folders of a data root.</summary>
    /// <param name="root">The data root.</param>
    /// <param name="pin">The pin (rollback's floor).</param>
    /// <param name="kit">The running Kit version.</param>
    /// <param name="log">The bridge log.</param>
    public KnowledgeStore(DataRoot root, KnowledgePin pin, SemanticVersion kit, IBridgeLog log)
    {
        _root = root ?? throw new ArgumentNullException(nameof(root));
        _pin = pin ?? throw new ArgumentNullException(nameof(pin));
        _kit = kit ?? throw new ArgumentNullException(nameof(kit));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    /// <summary>The data root.</summary>
    public DataRoot Root => _root;

    /// <summary>A test's pause between rename tries; <see cref="RenamePause"/> otherwise.</summary>
    internal TimeSpan Pause { get; init; } = RenamePause;

    /// <summary>A test's way to make renames fail; <see cref="Directory.Move"/> otherwise.</summary>
    internal Action<string, string> Move { get; init; } = Directory.Move;

    /// <summary>
    /// The start-up repair (SPEC/03 §13.4): empties <c>skills.staging\</c>; deletes a pending folder without its release
    /// file, a release file without its folder and a pending version at or below <c>current</c>; trusts current.json
    /// and deletes a <c>skills\&lt;version&gt;\</c> it does not name; checks the current package and, when it is unusable
    /// (no current.json, unreadable JSON, a missing folder, a <c>Load</c> failure, a <c>minKit</c> above the running Kit),
    /// falls back to <c>previous</c> if usable, else to none (the pinned install follows), writing current.json with the
    /// unusable version in <c>skipped</c>; and sweeps index files of other packages.
    /// </summary>
    /// <param name="loaded">The package the bridge has loaded, or null: when it is the current one (same <c>package.json</c>), it is not loaded again.</param>
    /// <returns>What it found.</returns>
    public RepairOutcome Repair(KnowledgePackage? loaded)
    {
        EmptyStaging();
        CurrentState? state;
        string? unreadable = null;
        try
        {
            state = CurrentState.Read(_root.CurrentJsonPath);
        }
        catch (KnowledgePackageException ex)
        {
            state = null;
            unreadable = ex.Message;
        }

        if (state is not null)
            DeleteUnnamedPackages(state);
        RepairPending(state?.Current);

        if (state is null)
        {
            // No current.json, or one that cannot be read: nothing is trusted, nothing is deleted; the pinned install follows.
            if (unreadable is not null)
            {
                _log.Event("knowledge.unusable", $"{unreadable}; written again empty");
                CurrentState.Empty.Write(_root.CurrentJsonPath);
            }
            SweepIndexes(CurrentState.Empty);
            return new RepairOutcome(CurrentState.Empty, null, unreadable is null ? null : ("current.json", unreadable));
        }
        if (state.Current is null)
        {
            SweepIndexes(state);
            return new RepairOutcome(state, null, null);
        }

        var (current, why) = Usable(state.Current, loaded);
        if (current is not null)
        {
            SweepIndexes(state);
            return new RepairOutcome(state, current, null);
        }

        _log.Event("knowledge.unusable", $"{state.Current}: {why}");
        var skipped = state.Skipped.Contains(state.Current, StringComparer.Ordinal) ? state.Skipped : [.. state.Skipped, state.Current];
        KnowledgePackage? fallback = null;
        if (state.Previous is not null)
        {
            (fallback, var previousWhy) = Usable(state.Previous, null);
            if (fallback is null)
                _log.Event("knowledge.unusable", $"{state.Previous} (previous): {previousWhy}");
        }
        var repaired = fallback is not null ? new CurrentState(state.Previous, null, skipped) : new CurrentState(null, null, skipped);
        repaired.Write(_root.CurrentJsonPath);
        _log.Event("knowledge.repaired", fallback is not null ? $"back to {state.Previous}" : "no usable package; the pinned install follows");
        DeleteUnnamedPackages(repaired);
        SweepIndexes(repaired);
        return new RepairOutcome(repaired, fallback, (state.Current, why!));
    }

    /// <summary>The version waiting for review, or null (after the repair there is at most one).</summary>
    /// <returns>The version.</returns>
    public string? PendingVersion() => PendingVersions().LastOrDefault();

    /// <summary>The pending package's release record, or null.</summary>
    /// <returns>The record.</returns>
    public PendingRelease? Pending()
    {
        if (PendingVersion() is not { } version)
            return null;
        try
        {
            return PendingRelease.Read(_root.PendingReleasePath(version));
        }
        catch (KnowledgePackageException ex)
        {
            _log.Event("knowledge.pendingUnreadable", ex.Message);
            return null;
        }
    }

    /// <summary>
    /// The version <c>Roll back</c> would go to (SPEC/03 §13.4): <c>previous</c> while it is an installed schema-2 package
    /// not older than the pin; else null.
    /// </summary>
    /// <param name="state">current.json.</param>
    /// <returns>The version, or null.</returns>
    public string? RollbackTarget(CurrentState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.Previous is not { } previous || !SemanticVersion.TryParse(previous, out var version) || _pin.Version.IsNewerThan(version!))
            return null;
        try
        {
            var packageJson = Path.Combine(_root.SkillsVersionDir(previous), "package.json");
            return File.Exists(packageJson) && System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllBytes(packageJson))?["schema"]?.GetValue<int>() == KnowledgePackage.SupportedSchema
                ? previous
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// Installs a verified package (SPEC/03 §13.4): renames its folder to <c>skills\&lt;version&gt;\</c>, writes current.json
    /// with <c>previous</c> = the old current, switches the service, deletes pending versions at or below the new current,
    /// installed packages other than current and previous, and index files of other packages.
    /// </summary>
    /// <param name="folder">The verified folder (in staging or pending).</param>
    /// <param name="version">Its version.</param>
    /// <param name="state">current.json now.</param>
    /// <param name="service">The service to switch, or null (a CLI mode).</param>
    /// <returns>current.json after the install, and the package as installed.</returns>
    public (CurrentState State, KnowledgePackage Package) Install(string folder, string version, CurrentState state, KnowledgeService? service)
    {
        ArgumentNullException.ThrowIfNull(state);
        var target = _root.SkillsVersionDir(version);
        // Only the current package is kept in the way: the old previous is not needed once this one is current.
        Rename(folder, target, state.Current is { } current ? [current] : []);
        var installed = Load(target);
        var next = new CurrentState(version, state.Current is { } old && old != version ? old : state.Previous, [.. state.Skipped.Where(s => s != version)]);
        next.Write(_root.CurrentJsonPath);
        _log.Event("knowledge.installed", $"{version} (previous {next.Previous ?? "none"})");
        service?.Switch(installed);
        RepairPending(version); // pending versions at or below the new current (an installed pending one's release file too)
        DeleteUnnamedPackages(next);
        SweepIndexes(next);
        return (next, installed);
    }

    /// <summary>
    /// Makes a verified package wait for review (SPEC/03 §13.3): an older pending package and its release file are
    /// deleted, the release file is written, then the folder is renamed to <c>skills.pending\&lt;version&gt;\</c>.
    /// </summary>
    /// <param name="verified">The verified package in staging.</param>
    /// <param name="release">The release record.</param>
    public void MakePending(VerifiedPackage verified, PendingRelease release)
    {
        ArgumentNullException.ThrowIfNull(verified);
        ArgumentNullException.ThrowIfNull(release);
        foreach (var older in PendingVersions())
            DeletePending(older);
        release.Write(_root.PendingReleasePath(release.Version));
        Rename(verified.Folder, _root.PendingVersionDir(release.Version), []);
        _log.Event("knowledge.pending", $"{release.Version} changes scripts: waiting for review");
    }

    /// <summary>
    /// Checks that <c>skills.pending</c> holds exactly the version and <c>package.json</c> hash the review showed and
    /// every file's hash again (SPEC/03 §13.4).
    /// </summary>
    /// <param name="version">The version.</param>
    /// <param name="packageSha256">The <c>package.json</c> SHA-256.</param>
    /// <returns>The pending folder, or null when the pending package is not that one (or no longer intact).</returns>
    public string? CheckPending(string version, string packageSha256)
    {
        if (PendingVersion() != version || !SemanticVersion.TryParse(version, out var parsed))
            return null;
        var folder = _root.PendingVersionDir(version);
        try
        {
            if (PendingRelease.Read(_root.PendingReleasePath(version)).PackageSha256 != packageSha256)
                return null;
            PackageVerifier.CheckFolder(_root, folder, parsed!, _kit, packageSha256);
            return folder;
        }
        catch (Exception ex) when (ex is KnowledgePackageException or KnowledgeRefusedException)
        {
            // Changed on disk since it was verified: it can never be installed.
            _log.Event("knowledge.pendingBroken", $"{version}: {ex.Message}; deleted");
            DeletePending(version);
            return null;
        }
    }

    /// <summary>
    /// Rolls back (SPEC/03 §13.4): <c>current</c> and <c>previous</c> swap; the version rolled back from is added to
    /// <c>skipped</c> (rolling back again, to the newer one, takes it out); the service switches.
    /// </summary>
    /// <param name="state">current.json now.</param>
    /// <param name="service">The service to switch, or null.</param>
    /// <returns>current.json after it, and the package now current.</returns>
    /// <exception cref="KnowledgePackageException">Rollback is not offered, or the previous package is not usable.</exception>
    public (CurrentState State, KnowledgePackage Package) Rollback(CurrentState state, KnowledgeService? service)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (RollbackTarget(state) is not { } target || state.Current is not { } current)
            throw new KnowledgePackageException("there is no installed package to roll back to (the previous one is missing or older than the pinned one)");
        var (package, why) = Usable(target, null);
        if (package is null)
            throw new KnowledgePackageException($"{target} cannot be used: {why}");
        var skipped = state.Skipped.Where(s => s != target).ToList();
        if (IsNewer(current, target) && !skipped.Contains(current, StringComparer.Ordinal))
            skipped.Add(current);
        var next = new CurrentState(target, current, skipped);
        next.Write(_root.CurrentJsonPath);
        _log.Event("knowledge.rolledBack", $"{current} -> {target} (skipped: {string.Join(", ", skipped)})");
        service?.Switch(package);
        SweepIndexes(next);
        return (next, package);
    }

    /// <summary>
    /// Whether a package version is usable as current: installed, loads, is the version its folder says, its <c>minKit</c>
    /// not above the running Kit, its index opens (built when missing). A package already loaded is not loaded again when
    /// its <c>package.json</c> on disk is the same.
    /// </summary>
    /// <param name="version">The version.</param>
    /// <param name="loaded">A package already loaded, or null.</param>
    /// <returns>The package, or null and why not.</returns>
    public (KnowledgePackage? Package, string? Why) Usable(string version, KnowledgePackage? loaded)
    {
        string folder;
        try
        {
            folder = _root.SkillsVersionDir(version);
        }
        catch (ArgumentException ex)
        {
            return (null, ex.Message);
        }
        var packageJson = Path.Combine(folder, "package.json");
        if (!File.Exists(packageJson))
            return (null, $"{folder} is not an installed package (no package.json)");
        try
        {
            if (loaded is not null && loaded.Version == version && PackageVerifier.Sha256File(packageJson) == loaded.PackageJsonSha256
                && string.Equals(Path.GetFullPath(loaded.Root), Path.GetFullPath(folder), StringComparison.OrdinalIgnoreCase))
                return (loaded, null);
            var package = KnowledgePackage.Load(folder);
            if (package.Version != version)
                return (null, $"its package.json says version {package.Version}");
            if (PackageVerifier.KitProblem(package.MinKit, _kit) is { } kitProblem)
                return (null, kitProblem);
            using (KnowledgeIndex.OpenOrBuild(KnowledgeIndex.PathFor(_root, package), package))
            {
            }
            return (package, null);
        }
        catch (Exception ex) when (ex is KnowledgePackageException or SqliteException or IOException or UnauthorizedAccessException)
        {
            return (null, ex.Message);
        }
    }

    /// <summary>Deletes what a failed operation left in staging.</summary>
    public void EmptyStaging()
    {
        var staging = _root.SkillsStagingDir;
        if (!Directory.Exists(staging))
            return;
        foreach (var dir in Directory.EnumerateDirectories(staging))
            TryDelete(dir, isFolder: true);
        foreach (var file in Directory.EnumerateFiles(staging))
            TryDelete(file, isFolder: false);
    }

    private static KnowledgePackage Load(string folder)
    {
        try
        {
            return KnowledgePackage.Load(folder);
        }
        catch (KnowledgePackageException ex)
        {
            // Verified moments ago: only the disk can have failed.
            throw new IOException($"the installed package at {folder} cannot be read: {ex.Message}", ex);
        }
    }

    // The pending versions on disk (folder and release file both), oldest first.
    private List<string> PendingVersions()
    {
        if (!Directory.Exists(_root.SkillsPendingDir))
            return [];
        return [.. Directory.EnumerateDirectories(_root.SkillsPendingDir)
            .Select(Path.GetFileName)
            .OfType<string>()
            .Where(v => SemanticVersion.TryParse(v, out _) && File.Exists(_root.PendingReleasePath(v)))
            .Order(Comparer<string>.Create((a, b) => SemanticVersion.Parse(a).ComparePrecedence(SemanticVersion.Parse(b))))];
    }

    // SPEC/03 §13.4: a folder without its release file, a release file without its folder, a version at or below current;
    // and of several (an interrupted replace), all but the newest.
    private void RepairPending(string? current)
    {
        var pending = _root.SkillsPendingDir;
        if (!Directory.Exists(pending))
            return;
        foreach (var dir in Directory.EnumerateDirectories(pending))
        {
            var name = Path.GetFileName(dir);
            if (!SemanticVersion.TryParse(name, out _) || !File.Exists(Path.Combine(pending, name + ".release.json")))
                TryDelete(dir, isFolder: true);
        }
        foreach (var file in Directory.EnumerateFiles(pending))
        {
            var name = Path.GetFileName(file);
            var version = name.EndsWith(".release.json", StringComparison.Ordinal) ? name[..^".release.json".Length] : null;
            if (version is null || !SemanticVersion.TryParse(version, out _) || !Directory.Exists(Path.Combine(pending, version)))
                TryDelete(file, isFolder: false);
        }
        var versions = PendingVersions();
        foreach (var version in versions.Take(versions.Count - 1))
            DeletePending(version);
        if (versions.LastOrDefault() is { } last && current is not null && !IsNewer(last, current))
            DeletePending(last);
    }

    private void DeletePending(string version)
    {
        TryDelete(_root.PendingVersionDir(version), isFolder: true);
        TryDelete(_root.PendingReleasePath(version), isFolder: false);
    }

    // Installed packages other than current and previous (a schema-1 folder from Phases A-B included).
    private void DeleteUnnamedPackages(CurrentState state)
    {
        if (!Directory.Exists(_root.SkillsDir))
            return;
        foreach (var dir in Directory.EnumerateDirectories(_root.SkillsDir))
        {
            var name = Path.GetFileName(dir);
            if (name != state.Current && name != state.Previous)
                TryDelete(dir, isFolder: true);
        }
    }

    /// <summary>
    /// Deletes every index file but those of current, previous and pending: an index of another version, or of the same
    /// version with another <c>package.json</c> hash, or of an older index format (SPEC/03 §13.4). One that cannot be
    /// deleted (open) is skipped and tried again next time.
    /// </summary>
    /// <param name="state">current.json.</param>
    public void SweepIndexes(CurrentState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (!Directory.Exists(_root.IndexDir))
            return;
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (version, folder) in new[] { (state.Current, (string?)null), (state.Previous, null), (PendingVersion(), "pending") })
        {
            if (version is null)
                continue;
            var packageJson = Path.Combine(folder is null ? _root.SkillsVersionDir(version) : _root.PendingVersionDir(version), "package.json");
            try
            {
                if (File.Exists(packageJson))
                    keep.Add(Path.GetFileName(_root.IndexPath(version, PackageVerifier.Sha256File(packageJson))));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                _log.Event("knowledge.sweepSkipped", $"{packageJson}: {ex.Message}");
            }
        }
        foreach (var file in Directory.EnumerateFiles(_root.IndexDir))
        {
            if (!keep.Contains(Path.GetFileName(file)))
                TryDelete(file, isFolder: false);
        }
    }

    /// <summary>
    /// Renames a folder (R12-15): a target in the way is deleted first unless it is one of <paramref name="keep"/>; tried
    /// <see cref="RenameAttempts"/> times, <see cref="Pause"/> apart; then a transient failure.
    /// </summary>
    /// <param name="from">The folder.</param>
    /// <param name="to">Its new name.</param>
    /// <param name="keep">Versions whose folder must never be deleted to make room.</param>
    public void Rename(string from, string to, IReadOnlyCollection<string> keep)
    {
        ArgumentNullException.ThrowIfNull(keep);
        if (Directory.Exists(to) && keep.Contains(Path.GetFileName(to), StringComparer.Ordinal))
            throw new IOException($"{to} is in use (current or previous); not replaced");
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (Directory.Exists(to))
                    Directory.Delete(to, recursive: true);
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                Move(from, to);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= RenameAttempts)
                    throw new KnowledgeTransientException($"renaming {from} to {to} kept failing ({ex.Message})", ex);
                _log.Event("knowledge.renameRetry", $"{from} -> {to}: {ex.Message} (try {attempt} of {RenameAttempts})");
                Thread.Sleep(Pause);
            }
        }
    }

    private static bool IsNewer(string a, string b) =>
        SemanticVersion.TryParse(a, out var va) && SemanticVersion.TryParse(b, out var vb) && va!.IsNewerThan(vb!);

    private void TryDelete(string path, bool isFolder)
    {
        try
        {
            if (isFolder && Directory.Exists(path))
                Directory.Delete(path, recursive: true);
            else if (!isFolder && File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Event("knowledge.deleteSkipped", $"{path}: {ex.Message}; tried again next time");
        }
    }
}
