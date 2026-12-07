using System.ComponentModel;
using System.IO;
using System.Text.Json.Nodes;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Win32.Files;

namespace SwAgent.Bridge.Jobs;

internal sealed partial class WriteAdmission : IDisposable
{
    private readonly AssemblyLeaseRegistry _assemblyLeases = new();

    public void Dispose()
    {
        lock (_gate)
            _assemblyLeases.Dispose();
    }

    private void RememberAssemblyLifetime(RunningWrite running)
    {
        if (running.AgentPlan is not { Route: AgentWritePlan.LiveAssemblyEdit } plan ||
            ParseEvidence<AgentDocumentState>(plan.Document) is not { Path.Length: > 0 } document ||
            running.WorkerGeneration is not { } workerGeneration)
            return;

        _assemblyLeases.Remember(running.Id, running.Instance, running.Session.SessionId, workerGeneration, document.Path);
    }

    private AgentAssemblyLifetimeProof? CurrentAssemblyLifetime(string changeId, InstanceRef instance, string owner) =>
        _assemblyLeases.Current(changeId, instance, owner);

    private void ReleaseFinishedAssemblyLifetime(RunningWrite running, bool ok, JsonObject receipt)
    {
        if (running.AgentPlan?.Route == AgentWritePlan.LiveAssemblyEdit &&
            !File.Exists(Path.Combine(backupsDirectory, running.Id, AgentDocumentTools.AssemblyEditReceiptName)))
            _assemblyLeases.Forget(running.Id);

        if (running.CleanupPlan is { AssemblyEditEvidence: not null, Request.PriorChangeId: { } origin } && ok &&
            receipt["retained"] is JsonArray { Count: 0 })
            _assemblyLeases.Forget(origin);
    }
}

// Serialized by write admission. The registry belongs to the bridge process, never the replaceable worker.
internal sealed class AssemblyLeaseRegistry : IDisposable
{
    private sealed record AssemblyLease(InstanceRef Instance, string Owner, AgentAssemblyLifetimeProof Proof, AssemblyLockLifetime Pin);

    private readonly Dictionary<string, AssemblyLease> _leases = new(StringComparer.Ordinal);
    private bool _disposed;

    internal int RetainedHandleCount => _leases.Values.Select(lease => lease.Pin).Distinct().Count();

    internal void Remember(string changeId, InstanceRef instance, string owner, string generation, string path)
    {
        if (_disposed) return;
        foreach (var group in _leases.GroupBy(entry => entry.Value.Pin).ToArray())
        {
            if (group.Key.IsCurrent()) continue;
            foreach (var item in group) _leases.Remove(item.Key);
            group.Key.Dispose();
        }
        if (_leases.ContainsKey(changeId)) return;

        try
        {
            var pin = _leases.Values.FirstOrDefault(lease => lease.Instance == instance &&
                PathIdentity.Comparer.Equals(lease.Proof.AssemblyPath, path))?.Pin ?? AssemblyLockLifetime.Pin(path);
            var id = pin.Identity;
            _leases.Add(changeId, new(instance, owner, new(generation, path, new(id.Volume, id.Low, id.High)), pin));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException)
        {
            // Same-worker cleanup still requires its original worker-local document reference.
        }
    }

    internal AgentAssemblyLifetimeProof? Current(string changeId, InstanceRef instance, string owner)
    {
        if (_leases.TryGetValue(changeId, out var lease) && lease.Instance == instance &&
            StringComparer.Ordinal.Equals(lease.Owner, owner))
        {
            if (lease.Pin.IsCurrent()) return lease.Proof;
            foreach (var current in _leases.Where(entry => ReferenceEquals(entry.Value.Pin, lease.Pin)).ToArray())
                _leases.Remove(current.Key);
            lease.Pin.Dispose();
        }
        return null;
    }

    internal void Forget(string changeId)
    {
        if (_leases.Remove(changeId, out var lease) && !_leases.Values.Any(current => ReferenceEquals(current.Pin, lease.Pin)))
            lease.Pin.Dispose();
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var pin in _leases.Values.Select(lease => lease.Pin).Distinct())
            pin.Dispose();
        _leases.Clear();
    }
}
