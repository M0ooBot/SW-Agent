using System.IO;
using SwAgent.Core;
using SwAgent.Extensions.Packaging;

namespace SwAgent.Bridge.Knowledge;

/// <summary>What the start-up repair found (SPEC/03 §13.4).</summary>
/// <param name="State">current.json after the repair (rewritten when the current package was unusable).</param>
/// <param name="Current">The current package, loaded and its index ready; null when there is none usable.</param>
/// <param name="Unusable">The version found unusable and why, or null.</param>
internal sealed record RepairOutcome(CurrentState State, KnowledgePackage? Current, (string Version, string Reason)? Unusable)
{
    public bool NeedsNewerKit { get; init; }

    public bool HasKnownState { get; init; } = true;
}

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
    private readonly bool _deletePackages;
    private readonly VerifierLimits _limits;

    /// <summary>The folders of a data root.</summary>
    /// <param name="root">The data root.</param>
    /// <param name="pin">The pin (rollback's floor).</param>
    /// <param name="kit">The running Kit version.</param>
    /// <param name="log">The bridge log.</param>
    /// <param name="deletePackages">Whether this is the running bridge, which owns package cleanup.</param>
    /// <param name="limits">The package limits.</param>
    public KnowledgeStore(DataRoot root, KnowledgePin pin, SemanticVersion kit, IBridgeLog log, bool deletePackages = true, VerifierLimits? limits = null)
    {
        _root = root ?? throw new ArgumentNullException(nameof(root));
        _pin = pin ?? throw new ArgumentNullException(nameof(pin));
        _kit = kit ?? throw new ArgumentNullException(nameof(kit));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _deletePackages = deletePackages;
        _limits = limits ?? VerifierLimits.Default;
    }

    /// <summary>The data root.</summary>
    public DataRoot Root => _root;

    /// <summary>A test's pause between rename tries; <see cref="RenamePause"/> otherwise.</summary>
    internal TimeSpan Pause { get; init; } = RenamePause;

    /// <summary>A test's way to make renames fail; <see cref="Directory.Move"/> otherwise.</summary>
    internal Action<string, string> Move { get; init; } = Directory.Move;

    /// <summary>
    /// The start-up repair (SPEC/03 §13.4): empties <c>skills.staging\</c> and
    /// checks the current package and, when it is unusable
    /// (no current.json, unreadable JSON, a missing folder, a <c>Load</c> failure, a <c>minKit</c> above the running Kit),
    /// falls back to <c>previous</c> if usable, else to none (the pinned install follows), writing current.json with the
    /// unusable version in <c>skipped</c> unless only the Kit version is incompatible.
    /// The bridge cleans up unreferenced paths after switching lookups.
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


        if (state is null)
        {
            // No current.json, or one that cannot be read: nothing is trusted, nothing is deleted; the pinned install follows.
            if (unreadable is not null)
            {
                _log.Event("knowledge.unusable", $"{unreadable}; written again empty");
                CurrentState.Empty.Write(_root.CurrentJsonPath);
            }
            return new RepairOutcome(CurrentState.Empty, null, unreadable is null ? null : ("current.json", unreadable)) { HasKnownState = false };
        }
        if (state.Current is null)
            return new RepairOutcome(state, null, null) { HasKnownState = false };

        var (current, why, needsNewerKit) = Usable(state.Current, loaded, state.CurrentManifestSha256);
        if (current is not null)
            return new RepairOutcome(state, current, null);

        _log.Event("knowledge.unusable", $"{state.Current}: {why}");
        var skipped = needsNewerKit || state.Skipped.Contains(state.Current, StringComparer.Ordinal) ? state.Skipped : [.. state.Skipped, state.Current];
        KnowledgePackage? fallback = null;
        if (state.Previous is not null)
        {
            (fallback, var previousWhy, _) = Usable(state.Previous, null, state.PreviousManifestSha256);
            if (fallback is null)
                _log.Event("knowledge.unusable", $"{state.Previous} (previous): {previousWhy}");
        }
        var repaired = fallback is not null
            ? new CurrentState(state.Previous, null, skipped) { CurrentManifestSha256 = state.PreviousManifestSha256 }
            : new CurrentState(null, null, skipped);
        repaired.Write(_root.CurrentJsonPath);
        _log.Event("knowledge.repaired", fallback is not null ? $"back to {state.Previous}" : "no usable package; the pinned install follows");
        return new RepairOutcome(repaired, fallback, (state.Current, why!)) { NeedsNewerKit = needsNewerKit, HasKnownState = fallback is not null };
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
            return File.Exists(packageJson) && System.Text.Json.Nodes.JsonNode.Parse(KnowledgeFiles.Read(packageJson, KnowledgeFiles.MaxJsonBytes))?["schema"]?.GetValue<int>() == KnowledgePackage.SupportedSchema
                ? previous
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException or FormatException or KnowledgePackageException)
        {
            return null;
        }
    }

    /// <summary>
    /// Installs a verified package (SPEC/03 §13.4): renames its folder to <c>skills\&lt;version&gt;\</c>, writes current.json
    /// with <c>previous</c> = the old current, switches the service, deletes pending versions at or below the new current,
    /// installed packages other than current and previous, and index files of other packages.
    /// </summary>
    /// <param name="folder">The verified folder in staging.</param>
    /// <param name="version">Its version.</param>
    /// <param name="state">current.json now.</param>
    /// <param name="service">The service to switch, or null (a CLI mode).</param>
    /// <param name="verifiedManifestSha256">The digest from verification, if available.</param>
    /// <returns>current.json after the install, and the package as installed.</returns>
    public (CurrentState State, KnowledgePackage Package) Install(string folder, string version, CurrentState state, KnowledgeService? service, string? verifiedManifestSha256 = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        var target = _root.SkillsVersionDir(version);
        var keep = service?.ProtectedVersions() ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (state.Current is { } current)
            keep.Add(current);
        if (state.Previous is { } previous)
            keep.Add(previous);

        KnowledgePackage installed;
        if (Directory.Exists(target) && (!_deletePackages || keep.Contains(version)))
        {
            installed = Load(target);
            if (installed.PackageJsonSha256 != PackageVerifier.ManifestHash(Path.Combine(folder, "package.json")))
                throw new IOException($"{target} is in use by this or another bridge process; its content differs from the verified package");
            PackageVerifier.CheckFolder(_root, target, SemanticVersion.Parse(version), _kit, installed.PackageJsonSha256, _limits);
        }
        else
        {
            Rename(folder, target, keep);
            installed = Load(target);
        }
        if (verifiedManifestSha256 is not null && installed.PackageJsonSha256 != verifiedManifestSha256)
            throw new IOException($"The manifest for {version} changed during installation.");
        var retiringCurrent = state.Current is { } old && old != version;
        var next = new CurrentState(version, retiringCurrent ? state.Current : state.Previous, [.. state.Skipped.Where(s => s != version)])
        {
            CurrentManifestSha256 = verifiedManifestSha256,
            PreviousManifestSha256 = retiringCurrent ? state.CurrentManifestSha256 : state.PreviousManifestSha256,
        };
        next.Write(_root.CurrentJsonPath);
        _log.Event("knowledge.installed", $"{version} (previous {next.Previous ?? "none"})");
        service?.Switch(installed, next.CurrentManifestSha256);
        Cleanup(next, service?.ProtectedVersions() ?? []);
        return (next, installed);
    }

    /// <summary>
    /// Makes a verified package wait for review (SPEC/03 §13.3): writes its release file, renames the folder
    /// to <c>skills.pending\&lt;version&gt;\</c>, then removes the superseded pending package and its release file.
    /// </summary>
    /// <param name="verified">The verified package in staging.</param>
    /// <param name="release">The release record.</param>
    public void MakePending(VerifiedPackage verified, PendingRelease release)
    {
        ArgumentNullException.ThrowIfNull(verified);
        ArgumentNullException.ThrowIfNull(release);
        var older = PendingVersions();
        var target = _root.PendingVersionDir(release.Version);
        if (Directory.Exists(target))
            throw new IOException($"{target} already holds a pending package");
        release.Write(_root.PendingReleasePath(release.Version));
        Rename(verified.Folder, target, [release.Version]);
        foreach (var version in older)
            DeletePending(version);
        _log.Event("knowledge.pending", $"{release.Version} changes scripts: waiting for review");
    }

    /// <summary>Verifies the pending package and every file against the reviewed release receipt.</summary>
    public KnowledgePackage? ReadPendingPackage(string version, string packageSha256)
    {
        if (PendingVersion() != version || !SemanticVersion.TryParse(version, out var parsed))
            return null;
        var folder = _root.PendingVersionDir(version);
        try
        {
            if (PendingRelease.Read(_root.PendingReleasePath(version)).PackageSha256 != packageSha256)
                return null;
            return PackageVerifier.CheckFolder(_root, folder, parsed!, _kit, packageSha256, _limits);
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
    /// Prepare a second verified copy for installation. The original pending package and receipt remain
    /// available until Install commits current.json. Startup can drop an orphaned installed copy and retry.
    /// </summary>
    public string StagePendingInstall(KnowledgePackage pending)
    {
        var stage = Path.Combine(_root.SkillsStagingDir, pending.Version);
        // The queue holds the knowledge lock and emptied staging during repair.
        var manifest = KnowledgeFiles.Read(Path.Combine(pending.Root, "package.json"), KnowledgeFiles.MaxJsonBytes);
        if (PackageVerifier.Sha256(manifest) != pending.PackageJsonSha256)
            throw new IOException("the pending manifest changed while preparing its installation");
        Directory.CreateDirectory(stage);
        using (var output = new FileStream(Path.Combine(stage, "package.json"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            output.Write(manifest);

        foreach (var file in pending.Files)
        {
            var relative = file.Path.Replace('/', Path.DirectorySeparatorChar);
            var target = Path.Combine(stage, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var source = File.OpenRead(Path.Combine(pending.Root, relative));
            if (source.Length != file.Size)
                throw new IOException($"'{file.Path}' changed size while preparing its installation");
            using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            source.CopyTo(output);
        }

        PackageVerifier.CheckFolder(_root, stage, SemanticVersion.Parse(pending.Version), _kit, pending.PackageJsonSha256, _limits);
        return stage;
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
        var (package, why, _) = Usable(target, null, state.PreviousManifestSha256);
        if (package is null)
            throw new KnowledgePackageException($"{target} cannot be used: {why}");
        var skipped = state.Skipped.Where(s => s != target).ToList();
        if (IsNewer(current, target) && !skipped.Contains(current, StringComparer.Ordinal))
            skipped.Add(current);
        var next = new CurrentState(target, current, skipped)
        {
            CurrentManifestSha256 = state.PreviousManifestSha256,
            PreviousManifestSha256 = state.CurrentManifestSha256,
        };
        next.Write(_root.CurrentJsonPath);
        _log.Event("knowledge.rolledBack", $"{current} -> {target} (skipped: {string.Join(", ", skipped)})");
        service?.Switch(package, next.CurrentManifestSha256);
        Cleanup(next, service?.ProtectedVersions() ?? []);
        return (next, package);
    }

    /// <summary>
    /// Whether a package version is usable as current: installed, loads, is the version its folder says, its <c>minKit</c>
    /// not above the running Kit, its index opens (built when missing). A package already loaded is not loaded again when
    /// its <c>package.json</c> on disk is the same.
    /// </summary>
    /// <param name="version">The version.</param>
    /// <param name="loaded">A package already loaded, or null.</param>
    /// <param name="verifiedManifestSha256">The digest recorded at installation, if available.</param>
    /// <returns>The package, or null and why not.</returns>
    public (KnowledgePackage? Package, string? Why, bool NeedsNewerKit) Usable(string version, KnowledgePackage? loaded, string? verifiedManifestSha256)
    {
        string folder;
        try
        {
            folder = _root.SkillsVersionDir(version);
        }
        catch (ArgumentException ex)
        {
            return (null, ex.Message, false);
        }
        var packageJson = Path.Combine(folder, "package.json");
        try
        {
            var sha256 = PackageVerifier.ManifestHash(packageJson);
            if (verifiedManifestSha256 is not null && sha256 != verifiedManifestSha256)
                return (null, "package.json no longer matches the verified installation", false);
            if (loaded is not null && loaded.Version == version && sha256 == loaded.PackageJsonSha256
                && string.Equals(Path.GetFullPath(loaded.Root), Path.GetFullPath(folder), StringComparison.OrdinalIgnoreCase))
                return (loaded, null, false);
            var package = KnowledgePackage.Load(folder);
            if (verifiedManifestSha256 is not null && package.PackageJsonSha256 != verifiedManifestSha256)
                return (null, "package.json no longer matches the verified installation", false);
            if (package.Version != version)
                return (null, $"its package.json says version {package.Version}", false);
            if (PackageVerifier.KitProblem(package.MinKit, _kit) is { } kitProblem)
                return (null, kitProblem, SemanticVersion.TryParse(package.MinKit, out _));
            using (KnowledgeIndex.OpenOrBuild(KnowledgeIndex.PathFor(_root, package), package))
            {
            }
            return (package, null, false);
        }
        catch (Exception ex) when (ex is KnowledgePackageException or FileNotFoundException or DirectoryNotFoundException)
        {
            return (null, ex.Message, false);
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

    private KnowledgePackage Load(string folder)
    {
        try
        {
            return KnowledgePackage.Load(folder, _limits);
        }
        catch (KnowledgePackageException ex)
        {
            // Verified moments ago: only the disk can have failed.
            throw new IOException($"the installed package at {folder} cannot be read: {ex.Message}", ex);
        }
    }

    // A single directory listing sees whether a release record exists without File.Exists
    // masking an access error on its path as a missing record.
    private (List<string> Folders, List<string> Files) PendingEntries()
    {
        try
        {
            var limit = VerifierLimits.Default.MaxEntries;
            var folders = Directory.EnumerateDirectories(_root.SkillsPendingDir).Take(limit + 1).Select(Path.GetFileName).OfType<string>().ToList();
            if (folders.Count > limit)
                throw new KnowledgePackageException($"The pending folder exceeds the {limit}-entry limit.");
            var files = Directory.EnumerateFiles(_root.SkillsPendingDir).Take(limit - folders.Count + 1).Select(Path.GetFileName).OfType<string>().ToList();
            if (folders.Count + files.Count > limit)
                throw new KnowledgePackageException($"The pending folder exceeds the {limit}-entry limit.");
            return (folders, files);
        }
        catch (DirectoryNotFoundException)
        {
            return ([], []);
        }
    }

    private List<string> PendingVersions()
    {
        var (folders, files) = PendingEntries();
        return PendingVersions(folders, files);
    }

    private static List<string> PendingVersions(IEnumerable<string> folders, IEnumerable<string> files)
    {
        var records = files.ToHashSet(StringComparer.Ordinal);
        return [.. folders.Where(v => SemanticVersion.TryParse(v, out _) && records.Contains(v + ".release.json"))
            .Order(Comparer<string>.Create((a, b) => SemanticVersion.Parse(a).ComparePrecedence(SemanticVersion.Parse(b))))];
    }

    // SPEC/03 §13.4: remove orphaned entries and keep at most the newest pending version.
    private void RepairPending(string? current)
    {
        var (folders, files) = PendingEntries();
        var versions = PendingVersions(folders, files);
        var keep = versions.LastOrDefault();
        if (keep is not null && current is not null && !IsNewer(keep, current))
            keep = null;
        foreach (var folder in folders.Where(name => name != keep))
            TryDelete(Path.Combine(_root.SkillsPendingDir, folder), isFolder: true);
        foreach (var file in files.Where(name => keep is null || name != keep + ".release.json"))
            TryDelete(Path.Combine(_root.SkillsPendingDir, file), isFolder: false);
    }

    private void DeletePending(string version)
    {
        TryDelete(_root.PendingVersionDir(version), isFolder: true);
        TryDelete(_root.PendingReleasePath(version), isFolder: false);
    }

    /// <summary>Cleans up after the bridge switches its lookups. The CLI leaves cleanup to the bridge.</summary>
    public void Cleanup(CurrentState state, IReadOnlySet<string> protectedVersions, bool knownState = true)
    {
        if (!_deletePackages)
            return;
        RepairPending(state.Current);
        if (!knownState)
            return;
        DeleteUnnamedPackages(state, protectedVersions);
        SweepIndexes(state, protectedVersions);
    }

    // Installed packages other than current and previous (a schema-1 folder from Phases A-B included).
    private void DeleteUnnamedPackages(CurrentState state, IReadOnlySet<string> protectedVersions)
    {
        if (!Directory.Exists(_root.SkillsDir))
            return;
        foreach (var dir in Directory.EnumerateDirectories(_root.SkillsDir))
        {
            var name = Path.GetFileName(dir);
            if (!StringComparer.OrdinalIgnoreCase.Equals(name, state.Current)
                && !StringComparer.OrdinalIgnoreCase.Equals(name, state.Previous)
                && !protectedVersions.Contains(name, StringComparer.OrdinalIgnoreCase))
                TryDelete(dir, isFolder: true);
        }
    }

    /// <summary>
    /// Deletes every index file but those of current, previous and pending: an index of another version, or of the same
    /// version with another <c>package.json</c> hash, or of an older index format (SPEC/03 §13.4). One that cannot be
    /// deleted (open) is skipped and tried again next time.
    /// </summary>
    /// <param name="state">current.json.</param>
    /// <param name="protectedVersions">Versions still serving lookups.</param>
    public void SweepIndexes(CurrentState state, IReadOnlySet<string>? protectedVersions = null)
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
                    keep.Add(Path.GetFileName(_root.IndexPath(version, PackageVerifier.ManifestHash(packageJson))));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or KnowledgePackageException)
            {
                _log.Event("knowledge.sweepSkipped", $"{packageJson}: {ex.Message}");
                return; // a failed read does not prove the index isn't needed
            }
        }
        foreach (var file in Directory.EnumerateFiles(_root.IndexDir))
        {
            var name = Path.GetFileName(file);
            if (!keep.Contains(name) && !(protectedVersions?.Any(v => name.StartsWith(v + "-", StringComparison.OrdinalIgnoreCase)) ?? false))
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
        if (Directory.Exists(to) && keep.Contains(Path.GetFileName(to), StringComparer.OrdinalIgnoreCase))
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
