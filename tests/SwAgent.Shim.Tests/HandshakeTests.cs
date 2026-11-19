using System.Text;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Shim.Tests.Support;
using Xunit;

namespace SwAgent.Shim.Tests;

/// <summary>The hello exchange on the agent pipe (SPEC/01 §11), against an in-memory bridge end.</summary>
public sealed class HandshakeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly AgentHello Hello = new(
        ClientRole.Agent, HelloLine.ProtocolVersion, "0.1.0", Guid.NewGuid().ToString(), CallerPlatform.Wsl, "Ubuntu", "/mnt");

    [Fact]
    public async Task Accepted_hello_leaves_the_pipe_at_the_first_mcp_byte()
    {
        var (shim, bridge) = ChannelStream.CreatePair();
        var handshake = BridgeConnector.HandshakeAsync(shim, Hello, TimeSpan.FromSeconds(5), Ct);

        Assert.Equal(Hello, await HelloLine.ReadHelloAsync(bridge, Ct));
        // The reply and the bridge's first MCP bytes arrive together; the shim must take only the reply.
        await StreamText.WriteAsync(bridge, "{\"ok\":true}\n{\"jsonrpc\":\"2.0\"}\n", Ct);

        Assert.Equal(ConnectFailure.None, (await handshake).Failure);
        Assert.Equal("{\"jsonrpc\":\"2.0\"}", await StreamText.ReadLineAsync(shim, Ct));
    }

    [Fact]
    public async Task Refusal_becomes_bridge_unavailable_with_the_reason()
    {
        var (shim, bridge) = ChannelStream.CreatePair();
        var handshake = BridgeConnector.HandshakeAsync(shim, Hello, TimeSpan.FromSeconds(5), Ct);
        await HelloLine.ReadHelloAsync(bridge, Ct);
        await HelloLine.WriteAsync(bridge, new HelloReply(false, "this session's shim is older than the bridge; restart the agent session"), Ct);

        var outcome = await handshake;
        Assert.Equal(ConnectFailure.Refused, outcome.Failure);
        Assert.Contains("older than the bridge", outcome.Detail, StringComparison.Ordinal);
        Assert.Contains("older than the bridge", BridgeUnavailable.Refused(outcome.Detail).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_reply_within_the_limit_is_bridge_unavailable()
    {
        var (shim, bridge) = ChannelStream.CreatePair();
        using (bridge)
        {
            var outcome = await BridgeConnector.HandshakeAsync(shim, Hello, TimeSpan.FromMilliseconds(200), Ct);
            Assert.Equal(ConnectFailure.Failed, outcome.Failure);
            Assert.Contains("did not answer the hello", outcome.Detail, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("not json\n")]
    [InlineData("{\"ok\":false}\n")]
    [InlineData("{\"ok\":true}")]
    public async Task A_reply_that_is_not_a_hello_reply_is_bridge_unavailable(string reply)
    {
        var (shim, bridge) = ChannelStream.CreatePair();
        var handshake = BridgeConnector.HandshakeAsync(shim, Hello, TimeSpan.FromSeconds(5), Ct);
        await HelloLine.ReadHelloAsync(bridge, Ct);
        await bridge.WriteAsync(Encoding.UTF8.GetBytes(reply), Ct);
        bridge.CloseOutput();

        var outcome = await handshake;
        Assert.Equal(ConnectFailure.Failed, outcome.Failure);
        Assert.Contains("not understood", outcome.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_pipe_that_breaks_is_bridge_unavailable()
    {
        var (shim, bridge) = ChannelStream.CreatePair();
        var handshake = BridgeConnector.HandshakeAsync(shim, Hello, TimeSpan.FromSeconds(5), Ct);
        await HelloLine.ReadHelloAsync(bridge, Ct);
        bridge.Break();

        var outcome = await handshake;
        Assert.Equal(ConnectFailure.Failed, outcome.Failure);
        Assert.Contains("broke during the hello", outcome.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void A_pipe_owned_by_someone_else_names_a_possible_elevation_mismatch()
    {
        var why = BridgeUnavailable.PipeNotOwned("Access to the path is denied.");
        Assert.Equal("SW-Agent could not be reached.", why.Summary);
        Assert.Contains("Access to the path is denied", why.Message, StringComparison.Ordinal);
        Assert.Contains("different elevation", why.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Connecting_to_a_pipe_nobody_serves_is_unavailable()
    {
        var result = await new BridgeConnector("SwAgent-test-nobody-" + Guid.NewGuid().ToString("N")).ConnectAsync(Hello, Ct);
        Assert.Null(result.Pipe);
        Assert.Equal(ConnectFailure.Unavailable, result.Failure);
    }
}
