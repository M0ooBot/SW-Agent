using SwAgent.Win32.Files;
using Xunit;

namespace SwAgent.Win32.Tests.Files;

public sealed class AssemblyLockLifetimeTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("SwAgentAssemblyLock");

    [Fact]
    public void Held_identity_allows_writes_and_delete_but_refuses_same_name_recreation()
    {
        string assembly = Path.Combine(_directory.FullName, "Drive.SLDASM");
        string sidecar = Path.Combine(_directory.FullName, "~$Drive.SLDASM");
        File.WriteAllText(assembly, "unchanged native model bytes");
        File.WriteAllText(sidecar, "owner");
        using var held = AssemblyLockLifetime.Pin(assembly);
        Assert.True(held.IsCurrent());
        using (var writer = File.Open(sidecar, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            writer.WriteByte(111);
        Assert.True(held.IsCurrent());

        File.Delete(sidecar);
        Assert.False(held.IsCurrent());
        File.WriteAllText(sidecar, "owner");
        using var replacement = AssemblyLockLifetime.Pin(assembly);
        Assert.NotEqual(held.Identity, replacement.Identity);
        Assert.False(held.IsCurrent());
        Assert.True(replacement.IsCurrent());
        Assert.Equal("unchanged native model bytes", File.ReadAllText(assembly));
    }

    [Fact]
    public void Disposed_handle_cannot_witness_a_still_present_lock()
    {
        string sidecar = Path.Combine(_directory.FullName, "~$Drive.SLDASM");
        File.WriteAllText(sidecar, "owner");
        using var held = AssemblyLockLifetime.Pin(Path.Combine(_directory.FullName, "Drive.SLDASM"));
        Assert.True(held.IsCurrent());
        held.Dispose();
        Assert.False(held.IsCurrent());
    }

    public void Dispose() => _directory.Delete(recursive: true);
}
