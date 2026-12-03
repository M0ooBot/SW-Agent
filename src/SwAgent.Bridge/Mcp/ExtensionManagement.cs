using System.IO;
using System.Net.Http;
using System.Text.Json;
using SwAgent.Bridge.Knowledge;
using SwAgent.Core;
using SwAgent.Core.Extensions;

namespace SwAgent.Bridge.Mcp;

internal sealed class PendingExtension(string stage, InstalledExtension package, ExtensionToolDefinition[] tools,
    InstalledExtension? previous, ExtensionToolDefinition[] previousTools) : IDisposable
{
    internal string Tree => Path.Combine(stage, "package");
    internal InstalledExtension Package { get; } = package;
    internal ExtensionToolDefinition[] Tools { get; } = tools;
    internal InstalledExtension? Previous { get; } = previous;
    internal ExtensionToolDefinition[] PreviousTools { get; } = previousTools;

    public void Dispose() => ExtensionManagement.TryDelete(stage);
}

/// <summary>Tray-only operations for the accepted extension registry.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "The bridge lifetime owns this semaphore; its wait handle is never allocated.")]
internal sealed class ExtensionManagement
{
    private readonly string _root;
    private readonly ExtensionReleaseFeed _feed;
    private readonly Func<string, CancellationToken, Task> _recycle;
    private readonly int _currentApi;
    private readonly SemaphoreSlim _mutation = new(1);

    internal ExtensionManagement(string root, Func<string, CancellationToken, Task> recycle,
        HttpClient? feed = null, int currentApi = ExtensionJobs.CurrentExtensionApi)
    {
        _root = root;
        _recycle = recycle;
        _currentApi = currentApi;
        _feed = new(feed ?? ExtensionReleaseFeed.DefaultClient);
    }

    internal event Action? Changed;
    internal Func<string, CancellationToken, Task<IDisposable>>? WaitForFrontendIdle { get; set; }
    internal Func<string, CancellationToken, Task<IDisposable>>? AcquireFrontendMutation { get; set; }
    internal Func<string, CancellationToken, Task>? WaitForJobsIdle { get; set; }
    internal Func<string, CancellationToken, Task>? StopFrontend { get; set; }
    internal ExtensionRegistry Read() => ExtensionJobs.ReadRegistry(_root);
    internal string Folder(InstalledExtension package) => Path.Combine(_root, "extensions", package.Id, package.Version);

    internal string? Reason(InstalledExtension package) =>
        ExtensionJobs.Compatibility(package.Manifest, _currentApi) ?? ExtensionFaults.Disabled(_root, package.Id) ??
        (!package.Enabled ? package.DisabledReason ?? "Disabled" : null);

    internal DateTimeOffset? LastSolidWorksFault(string id) => ExtensionFaults.LastSolidWorksFault(_root, id);

    // The bridge owns the profile before it accepts tray operations, so no review owns these staging folders.
    internal void CleanAbandonedPackages()
    {
        var extensions = Path.Combine(_root, "extensions");
        if (!IsOrdinaryDirectory(extensions))
            return;
        var staging = Path.Combine(extensions, ".staging");
        if (IsOrdinaryDirectory(staging))
            foreach (var path in Directory.EnumerateDirectories(staging))
                if (Guid.TryParseExact(Path.GetFileName(path), "N", out _) && IsOrdinaryDirectory(path))
                    TryDelete(path);

        var registry = Read();
        foreach (var current in registry.Extensions)
            PruneVersions(current, registry.Previous?.SingleOrDefault(item => item.Id == current.Id));
    }

    internal void RecheckCompatibility()
    {
        var registry = Read();
        var packages = registry.Extensions.Select(package =>
        {
            var problem = ExtensionJobs.Compatibility(package.Manifest, _currentApi);
            return problem is null ? package : package with { Enabled = false, DisabledReason = problem };
        }).ToArray();
        if (!packages.SequenceEqual(registry.Extensions))
            Write(registry with { Extensions = packages });
    }

    internal async Task<PendingExtension?> PrepareAsync(string source, bool fromFile, string? updateId, CancellationToken cancel)
    {
        var registry = Read();
        var current = updateId is null ? null : Find(registry, updateId);
        if (current is { Source: null })
            throw new InvalidOperationException("This extension was installed from a file and has no release to check.");
        var release = fromFile ? null : await _feed.FindAsync(current?.Source ?? source, updateId, cancel).ConfigureAwait(false);
        if (!fromFile && release is null)
            return null;

        var stage = Path.Combine(_root, "extensions", ".staging", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            if (release is not null)
            {
                source = Path.Combine(stage, "release.zip");
                await _feed.DownloadAsync(release, source, cancel).ConfigureAwait(false);
            }
            var checkedPackage = await Task.Run(() => ExtensionPackageVerifier.Verify(source, Path.Combine(stage, "package"),
                release, registry.Extensions, _currentApi), cancel).ConfigureAwait(false);
            if (current is null && registry.Extensions.Any(item => item.Id == checkedPackage.Package.Id))
                throw new InvalidOperationException("This extension is installed. Select it and check for updates.");
            if (current is not null)
            {
                if (current.Id != checkedPackage.Package.Id ||
                    !SemanticVersion.TryParse(checkedPackage.Package.Version, out var proposed) ||
                    !SemanticVersion.TryParse(current.Version, out var existing))
                    throw new InvalidDataException("The update's extension id or version does not match the installed extension.");
                if (!proposed!.IsNewerThan(existing!))
                {
                    TryDelete(stage);
                    return null;
                }
            }
            var previousTools = current is null ? [] : ExtensionPackageVerifier.ReadTools(Folder(current), current.Manifest);
            return new(stage, checkedPackage.Package, checkedPackage.Tools, current, previousTools);
        }
        catch
        {
            TryDelete(stage);
            throw;
        }
    }

    internal Task ApplyAsync(PendingExtension offer, CancellationToken cancel) => WithMutationAsync(async () =>
    {
        var registry = Read();
        var current = registry.Extensions.SingleOrDefault(item => item.Id == offer.Package.Id);
        var next = offer.Package with { Enabled = current?.Enabled ?? true };
        if (ExtensionJobs.Compatibility(next.Manifest, _currentApi) is { } incompatible)
            throw new InvalidOperationException(incompatible);
        if (current?.Digest != offer.Previous?.Digest)
            throw new InvalidOperationException("The installation changed after review began.");
        ExtensionPackageVerifier.CheckPrefix(next.Manifest, registry.Extensions);
        using var quiet = current is null ? null : await WaitIdle(current.Id, cancel).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        ExtensionPackageVerifier.ValidateInstalled(offer.Tree, next);
        if (current is not null)
            await _recycle(current.Id, cancel).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();

        var target = Folder(next);
        if (Directory.Exists(target))
        {
            ExtensionPackageVerifier.ValidateInstalled(target, next);
            Exchange(registry, next, current);
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            Directory.Move(offer.Tree, target);
            try { Exchange(registry, next, current); }
            catch
            {
                Directory.Move(target, offer.Tree);
                throw;
            }
        }
        if (current is not null)
        {
            await Stop(current.Id, CancellationToken.None).ConfigureAwait(false);
            TryPruneVersions(next, current);
        }
    }, cancel);

    internal async Task<string?> SetEnabledAsync(string id, bool enabled, CancellationToken cancel)
    {
        string? recycleWarning = null;
        await WithMutationAsync(async () =>
        {
            var registry = Read();
            var package = Find(registry, id);
            using (await AcquireMutation(id, cancel).ConfigureAwait(false))
            {
                cancel.ThrowIfCancellationRequested();
                if (enabled)
                {
                    if (ExtensionJobs.Compatibility(package.Manifest, _currentApi) is { } reason)
                        throw new InvalidOperationException(reason);
                    ExtensionPackageVerifier.ValidateInstalled(Folder(package), package);
                    if (!package.Enabled)
                        await _recycle(id, cancel).ConfigureAwait(false);
                    cancel.ThrowIfCancellationRequested();
                    ExtensionFaults.ClearQuarantine(_root, id);
                }
                Write(registry with { Extensions = Replace(registry.Extensions, package with { Enabled = enabled, DisabledReason = null }) });
                if (!enabled)
                    await Stop(id, CancellationToken.None).ConfigureAwait(false);
            }

            if (!enabled)
            {
                // Access has already been revoked. The supervisor retires the worker after its current job.
                // Keep the management operation serialized with enable, update and rollback.
                try { await _recycle(id, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception error) when (error is IOException or InvalidOperationException)
                {
                    recycleWarning = $"Worker recycle is still required before enabling this extension. {error.Message}";
                }
            }
        }, cancel).ConfigureAwait(false);
        return recycleWarning;
    }

    internal Task RollbackAsync(string id, CancellationToken cancel) => WithMutationAsync(async () =>
    {
        var registry = Read();
        var current = Find(registry, id);
        var previous = registry.Previous?.SingleOrDefault(item => item.Id == id)
            ?? throw new InvalidOperationException("No accepted previous version is available.");
        if (ExtensionJobs.Compatibility(previous.Manifest, _currentApi) is { } reason)
            throw new InvalidOperationException(reason);
        ExtensionPackageVerifier.CheckPrefix(previous.Manifest, registry.Extensions);
        using var quiet = await WaitIdle(id, cancel).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        ExtensionPackageVerifier.ValidateInstalled(Folder(previous), previous);
        await _recycle(id, cancel).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        Exchange(registry, previous with { Enabled = current.Enabled, DisabledReason = null }, current);
        await Stop(id, CancellationToken.None).ConfigureAwait(false);
    }, cancel);

    internal Task RemoveAsync(string id, bool removeData, CancellationToken cancel) => WithMutationAsync(async () =>
    {
        var registry = Read();
        var package = Find(registry, id);
        using var admission = await AcquireMutation(id, cancel).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        var disabled = registry with { Extensions = Replace(registry.Extensions, package with { Enabled = false }) };
        Write(disabled);
        var assets = Path.Combine(_root, "extensions", id);
        var data = Path.Combine(_root, "extension-data", id);
        var suffix = ".removed-" + Guid.NewGuid().ToString("N");
        var movedAssets = false;
        var movedData = false;
        try
        {
            await Stop(id, CancellationToken.None).ConfigureAwait(false);
            if (WaitForJobsIdle is { } jobs)
                await jobs(id, cancel).ConfigureAwait(false);
            await _recycle(id, cancel).ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            if (Directory.Exists(assets))
            {
                Directory.Move(assets, assets + suffix);
                movedAssets = true;
            }
            if (removeData && Directory.Exists(data))
            {
                Directory.Move(data, data + suffix);
                movedData = true;
            }
            Write(disabled with
            {
                Extensions = disabled.Extensions.Where(item => item.Id != id).ToArray(),
                Previous = (registry.Previous ?? []).Where(item => item.Id != id).ToArray(),
            });
            ExtensionFaults.ClearQuarantine(_root, id);
        }
        catch
        {
            if (movedData)
                Directory.Move(data + suffix, data);
            if (movedAssets)
                Directory.Move(assets + suffix, assets);
            Write(registry);
            throw;
        }
        if (movedAssets)
            Directory.Delete(assets + suffix, recursive: true);
        if (movedData)
            Directory.Delete(data + suffix, recursive: true);
    }, cancel);

    private async Task WithMutationAsync(Func<Task> action, CancellationToken cancel)
    {
        await _mutation.WaitAsync(cancel).ConfigureAwait(false);
        try { await Task.Run(action, cancel).ConfigureAwait(false); }
        finally { _mutation.Release(); }
    }

    private async Task<IDisposable?> AcquireMutation(string id, CancellationToken cancel) =>
        AcquireFrontendMutation is { } acquire ? await acquire(id, cancel).ConfigureAwait(false) : null;

    private async Task<IDisposable?> WaitIdle(string id, CancellationToken cancel)
    {
        var lease = WaitForFrontendIdle is { } wait
            ? await wait(id, cancel).ConfigureAwait(false)
            : await AcquireMutation(id, cancel).ConfigureAwait(false);
        try
        {
            if (WaitForJobsIdle is { } jobs)
                await jobs(id, cancel).ConfigureAwait(false);
            return lease;
        }
        catch
        {
            lease?.Dispose();
            throw;
        }
    }
    private Task Stop(string id, CancellationToken cancel) => StopFrontend?.Invoke(id, cancel) ?? Task.CompletedTask;

    private void Exchange(ExtensionRegistry registry, InstalledExtension next, InstalledExtension? current) =>
        Write(registry with
        {
            Extensions = Replace(registry.Extensions, next),
            Previous = current is null ? registry.Previous : Replace(registry.Previous ?? [], current),
        });

    private void Write(ExtensionRegistry registry)
    {
        AtomicFile.Write(ExtensionJobs.RegistryPath(_root), JsonSerializer.SerializeToUtf8Bytes(registry, JsonSerializerOptions.Web),
            flushToDisk: true);
        Changed?.Invoke();
    }

    private static InstalledExtension Find(ExtensionRegistry registry, string id) =>
        registry.Extensions.SingleOrDefault(item => item.Id == id) ??
        throw new InvalidOperationException($"Extension '{id}' is no longer installed.");

    private static InstalledExtension[] Replace(InstalledExtension[] packages, InstalledExtension next) =>
        [.. packages.Where(item => item.Id != next.Id), next];

    private void TryPruneVersions(InstalledExtension current, InstalledExtension? previous)
    {
        try { PruneVersions(current, previous); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // File locks or profile availability must not turn a committed update into a reported failure.
        }
    }

    private void PruneVersions(InstalledExtension current, InstalledExtension? previous)
    {
        var extensions = Path.Combine(_root, "extensions");
        var parent = Path.Combine(extensions, current.Id);
        if (!IsOrdinaryDirectory(extensions) || !IsOrdinaryDirectory(parent))
            return;
        foreach (var path in Directory.EnumerateDirectories(parent))
        {
            var version = Path.GetFileName(path);
            if (!ExtensionInvocation.IsVersion(version) || string.Equals(version, current.Version, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(version, previous?.Version, StringComparison.OrdinalIgnoreCase) ||
                !IsOrdinaryDirectory(path) || !File.Exists(Path.Combine(path, "package.json")))
                continue;
            try
            {
                var manifest = ExtensionJobs.ReadManifest(path);
                if (manifest.Id == current.Id && manifest.Version == version)
                    TryDelete(path);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
            {
                // Only prune a tree we can identify as an old package.
            }
        }
    }

    private static bool IsOrdinaryDirectory(string path) =>
        Directory.Exists(path) && !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);

    internal static void TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
