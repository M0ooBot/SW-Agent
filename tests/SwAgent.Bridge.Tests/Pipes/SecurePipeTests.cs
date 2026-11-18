using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using SwAgent.Bridge.Pipes;
using Xunit;

namespace SwAgent.Bridge.Tests.Pipes;

/// <summary>The bridge's pipes admit the current user only, and check who connected.</summary>
public sealed class SecurePipeTests
{
    private static string NewName() => "SwAgent-test-" + Guid.NewGuid().ToString("N");

    [Fact]
    public void The_dacl_allows_only_the_current_user_takes_write_dac_from_the_owner_and_denies_the_network()
    {
        using var server = SecurePipe.CreateServer(NewName(), 1, firstInstance: true);
        var security = server.GetAccessControl();
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToList();
        using var me = WindowsIdentity.GetCurrent();

        var allowed = rules.Where(r => r.AccessControlType == AccessControlType.Allow).ToList();
        Assert.Equal(2, allowed.Count);
        Assert.Contains(allowed, r => r.IdentityReference == me.User && r.PipeAccessRights == PipeAccessRights.FullControl);
        var ownerRights = Assert.Single(allowed, r => r.IdentityReference.Value == "S-1-3-4");
        Assert.Equal(PipeAccessRights.ReadPermissions, ownerRights.PipeAccessRights & ~PipeAccessRights.Synchronize);
        var denied = Assert.Single(rules, r => r.AccessControlType == AccessControlType.Deny);
        Assert.Equal(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), denied.IdentityReference);
        Assert.Equal(me.Owner, security.GetOwner(typeof(SecurityIdentifier)));
    }

    [Fact]
    public void A_name_already_held_is_refused_for_a_first_instance()
    {
        var name = NewName();
        using var first = SecurePipe.CreateServer(name, SecurePipe.UnlimitedInstances, firstInstance: true);
        var ex = Assert.Throws<IOException>(() => SecurePipe.CreateServer(name, SecurePipe.UnlimitedInstances, firstInstance: true));
        Assert.Contains("already in use", ex.Message, StringComparison.Ordinal);
        using var second = SecurePipe.CreateServer(name, SecurePipe.UnlimitedInstances, firstInstance: false); // the bridge's own next instance
    }

    [Fact]
    public async Task The_server_sees_the_client_process_and_user()
    {
        var ct = TestContext.Current.CancellationToken;
        var name = NewName();
        await using var server = SecurePipe.CreateServer(name, 1, firstInstance: true);
        var accept = server.WaitForConnectionAsync(ct);
        // The shim and the worker open their side with CurrentUserOnly, which checks the server's owner.
        await using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await client.ConnectAsync(5000, ct);
        await accept.WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal(Environment.ProcessId, SecurePipe.ClientProcessId(server));
        await client.WriteAsync("x"u8.ToArray(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
        var one = new byte[1];
        Assert.Equal(1, await server.ReadAsync(one, ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct));
        Assert.True(SecurePipe.ClientIsCurrentUser(server));
    }
}
