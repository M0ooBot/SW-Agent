using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Core.Tests.Ipc;

/// <summary>The SID that names the agent pipe and the bridge mutex.</summary>
public sealed class CurrentUserTests
{
    [Fact]
    public void Sid_is_a_sid_string_the_endpoint_names_accept()
    {
        var sid = CurrentUser.Sid();
        Assert.StartsWith("S-1-", sid, StringComparison.Ordinal);
        Assert.Equal("SwAgent-" + sid, Endpoints.AgentPipeName(sid));
        Assert.Equal(sid, CurrentUser.Sid());
    }
}
