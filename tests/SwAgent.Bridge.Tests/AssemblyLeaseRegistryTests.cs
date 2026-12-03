using SwAgent.Bridge.Jobs;
using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Bridge.Tests;

public sealed class AssemblyLeaseRegistryTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("SwAgentAssemblyLease");

    [Fact]
    public void Many_changes_share_one_native_handle_and_releasing_one_preserves_the_others()
    {
        using var registry = new AssemblyLeaseRegistry();
        var instance = new InstanceRef(112, DateTimeOffset.UtcNow);
        var path = Path.Combine(_directory.FullName, "Drive.SLDASM");
        File.WriteAllText(Path.Combine(_directory.FullName, "~$Drive.SLDASM"), "owner");
        var changes = Enumerable.Range(0, 150).Select(index => $"change-{index}").ToArray();
        foreach (var change in changes)
            registry.Remember(change, instance, "owner", "worker-a", path);

        Assert.Equal(1, registry.RetainedHandleCount);
        Assert.Null(registry.Current(changes[^1], instance, "another owner"));
        Assert.Null(registry.Current(changes[^1], new InstanceRef(instance.Pid, instance.Start.AddSeconds(1)), "owner"));
        foreach (var change in changes[..^1]) registry.Forget(change);
        var last = Assert.IsType<AgentAssemblyLifetimeProof>(registry.Current(changes[^1], instance, "owner"));
        Assert.Equal("worker-a", last.WorkerGeneration);
        Assert.Equal(1, registry.RetainedHandleCount);
        registry.Forget(changes[^1]);
        Assert.Equal(0, registry.RetainedHandleCount);
    }

    [Fact]
    public void Recreation_invalidates_all_previous_observations_and_starts_a_fresh_lifetime()
    {
        using var registry = new AssemblyLeaseRegistry();
        var instance = new InstanceRef(113, DateTimeOffset.UtcNow);
        var path = Path.Combine(_directory.FullName, "Drive.SLDASM");
        var sidecar = Path.Combine(_directory.FullName, "~$Drive.SLDASM");
        File.WriteAllText(sidecar, "owner");
        registry.Remember("original", instance, "owner", "worker-a", path);
        registry.Remember("later", instance, "owner", "worker-a", path);

        File.Delete(sidecar);
        File.WriteAllText(sidecar, "owner");
        Assert.Null(registry.Current("original", instance, "owner"));
        Assert.Null(registry.Current("later", instance, "owner"));
        Assert.Equal(0, registry.RetainedHandleCount);
        registry.Remember("fresh", instance, "owner", "worker-b", path);
        Assert.Equal("worker-b", registry.Current("fresh", instance, "owner")?.WorkerGeneration);
        registry.Forget("fresh");
    }

    [Fact]
    public void Disposing_the_bridge_registry_invalidates_offered_proofs_and_releases_all_handles()
    {
        using var registry = new AssemblyLeaseRegistry();
        var instance = new InstanceRef(114, DateTimeOffset.UtcNow);
        var path = Path.Combine(_directory.FullName, "Drive.SLDASM");
        File.WriteAllText(Path.Combine(_directory.FullName, "~$Drive.SLDASM"), "owner");
        registry.Remember("original", instance, "owner", "worker-a", path);
        registry.Remember("second", instance, "owner", "worker-a", path);
        Assert.NotNull(registry.Current("second", instance, "owner"));
        Assert.Equal(1, registry.RetainedHandleCount);

        registry.Dispose();
        Assert.Equal(0, registry.RetainedHandleCount);
        Assert.Null(registry.Current("original", instance, "owner"));
        registry.Remember("after-disposal", instance, "owner", "worker-b", path);
        Assert.Null(registry.Current("after-disposal", instance, "owner"));
    }

    public void Dispose() => _directory.Delete(recursive: true);
}
