using System.IO;
using System.Text.Json;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Worker;
using SwAgent.Core.Errors;
using SwAgent.Core.Extensions;
using SwAgent.Core.Ipc;

namespace SwAgent.Bridge.Mcp;

/// <summary>Tracks libraries prepared or dispatched in a worker generation and refuses stale or quarantined queued work.</summary>
internal sealed class ExtensionLifecycle : IDisposable
{
    private readonly string _root;
    private readonly ServiceGrants _grants;
    private readonly WorkerSupervisor _worker;
    private readonly IBridgeLog _log;
    private readonly int _currentApi;
    private readonly FileSystemWatcher _registry;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _preparing = new(1);
    private readonly Dictionary<string, ExtensionInvocation> _prepared = new(StringComparer.Ordinal);
    private string? _generation;
    private bool _disposed;

    internal ExtensionLifecycle(string root, ServiceGrants grants, WorkerSupervisor worker, IBridgeLog log, int currentApi)
    {
        _root = root;
        _grants = grants;
        _worker = worker;
        _log = log;
        _currentApi = currentApi;
        var registry = ExtensionJobs.RegistryPath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(registry)!);
        _registry = new FileSystemWatcher(Path.GetDirectoryName(registry)!, Path.GetFileName(registry))
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
        };
        _registry.Created += RegistryChanged;
        _registry.Changed += RegistryChanged;
        _registry.Deleted += RegistryChanged;
        _registry.Renamed += RegistryChanged;
        _registry.EnableRaisingEvents = true;
    }

    internal async Task<ToolResult?> PrepareWorkerAsync(ExtensionInvocation invocation)
    {
        await _preparing.WaitAsync().ConfigureAwait(false);
        try
        {
            if (IsCurrent(invocation) is { } refused)
                return refused;
            var generation = _worker.Snapshot().WorkerGeneration;
            bool recycle;
            lock (_gate)
            {
                if (_disposed)
                    return ToolResult.Failure(ErrorCode.BridgeUnavailable, "The extension worker is shutting down.");
                UpdateGeneration(generation);
                recycle = _prepared.TryGetValue(invocation.Id, out var previous) && !SameLibrary(invocation, previous);
            }
            if (recycle)
            {
                var reason = await _worker.RecycleAsync($"updated extension files for {invocation.Id}").ConfigureAwait(false);
                if (reason is not null)
                    return ToolResult.Failure(ErrorCode.ExtensionDisabled, $"The worker must recycle before '{invocation.Id}' can run. {reason}");
                generation = _worker.Snapshot().WorkerGeneration;
                if (IsCurrent(invocation) is { } changed)
                    return changed;
            }
            lock (_gate)
            {
                UpdateGeneration(generation);
                _prepared[invocation.Id] = invocation with { Job = default, Summary = [] };
            }
            return null;
        }
        finally { _preparing.Release(); }
    }

    internal ToolResult? BeforeDispatch(Job job)
    {
        if (JobResults.Extension(job) is not { } metadata)
            return null;
        try
        {
            var invocation = ExtensionInvocation.Parse(metadata);
            if (IsCurrent(invocation) is { } refused)
                return refused;
            lock (_gate)
                return _prepared.TryGetValue(invocation.Id, out var prepared) && !SameLibrary(invocation, prepared)
                    ? ToolResult.Failure(ErrorCode.ExtensionDisabled, $"Extension '{invocation.Id}' changed while this job was waiting.")
                    : null;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return ToolResult.Failure(ErrorCode.ExtensionDisabled, $"Cannot confirm the extension's current installation. {error.Message}");
        }
    }

    internal void RecordDispatch(RunMessage run, string generation)
    {
        if (JobResults.Extension(run.Payload) is not { } metadata)
            return;
        // BeforeDispatch has already validated the immutable descriptor.
        var invocation = ExtensionInvocation.Parse(metadata);
        lock (_gate)
        {
            if (_disposed || _worker.Snapshot().WorkerGeneration != generation)
                return;
            UpdateGeneration(generation);
            _prepared[invocation.Id] = invocation with { Job = default, Summary = [] };
        }
    }

    internal bool HasPreparedLibrary(string id)
    {
        lock (_gate)
        {
            UpdateGeneration(_worker.Snapshot().WorkerGeneration);
            return _prepared.ContainsKey(id);
        }
    }

    internal void DeveloperChanged(bool enabled)
    {
        if (!enabled)
            RecycleIfStale();
    }

    private void RegistryChanged(object sender, FileSystemEventArgs args) => RecycleIfStale();

    private void RecycleIfStale()
    {
        ExtensionInvocation[] known;
        lock (_gate)
        {
            if (_disposed)
                return;
            UpdateGeneration(_worker.Snapshot().WorkerGeneration);
            known = [.. _prepared.Values];
        }
        if (known.Any(package => IsCurrent(package) is not null))
            _ = _worker.RecycleAsync("the accepted extension configuration changed");
    }

    private ToolResult? IsCurrent(ExtensionInvocation invocation)
    {
        try
        {
            if (ExtensionFaults.Disabled(_root, invocation.Id) is { } quarantined)
                return ToolResult.Failure(ErrorCode.ExtensionDisabled, quarantined);
            var installed = ExtensionJobs.ReadRegistry(_root).Extensions.SingleOrDefault(item => item.Id == invocation.Id);
            if (installed is not null && !invocation.Development && installed.Enabled &&
                installed.Digest == invocation.Digest && installed.Version == invocation.Version &&
                HashesEqual(installed.WorkerHashes, invocation.WorkerHashes) && MatchesManifest(installed.Manifest, invocation))
                return null;
            if (installed is null && invocation.Development && _grants.DeveloperEnabled &&
                ExtensionJobs.DevelopmentPaths(_root).TryGetValue(invocation.Id, out var folder) &&
                string.Equals(Path.Combine(folder, "worker"), invocation.WorkerDirectory, StringComparison.OrdinalIgnoreCase) &&
                MatchesManifest(ExtensionJobs.ReadManifest(folder), invocation))
                return null;
            return ToolResult.Failure(ErrorCode.ExtensionDisabled,
                $"Extension '{invocation.Id}' is disabled or its accepted configuration changed before dispatch.");
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            _log.Event("extension.currentConfigurationUnavailable", error.Message);
            return ToolResult.Failure(ErrorCode.ExtensionDisabled, $"Extension '{invocation.Id}' cannot be resolved against current settings.");
        }
    }

    private bool MatchesManifest(ExtensionManifest manifest, ExtensionInvocation invocation) =>
        manifest.Id == invocation.Id && manifest.Version == invocation.Version &&
        manifest.Worker is { Entries: { } entries } worker && worker.Assembly == "worker/" + invocation.Assembly &&
        entries.Any(entry => entry is not null && entry.Name == invocation.Entry && entry.Type == invocation.Type) &&
        ExtensionJobs.Compatibility(manifest, _currentApi) is null;

    private void UpdateGeneration(string? generation)
    {
        if (string.Equals(generation, _generation, StringComparison.Ordinal))
            return;
        _generation = generation;
        _prepared.Clear();
    }

    private static bool SameLibrary(ExtensionInvocation left, ExtensionInvocation right) =>
        left.Version == right.Version && left.Digest == right.Digest &&
        string.Equals(left.WorkerDirectory, right.WorkerDirectory, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(left.Assembly, right.Assembly, StringComparison.OrdinalIgnoreCase) &&
        HashesEqual(left.WorkerHashes, right.WorkerHashes);

    private static bool HashesEqual(Dictionary<string, string> left, Dictionary<string, string> right) =>
        left.Count == right.Count && left.All(file => right.TryGetValue(file.Key, out var hash) && hash == file.Value);

    public void Dispose()
    {
        lock (_gate)
            _disposed = true;
        _registry.Dispose();
        // In-progress submissions finish using the gate while bridge shutdown drains the pipe.
    }
}
