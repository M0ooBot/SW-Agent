using System.Text;
using SwAgent.Shim.Tests.Support;
using Xunit;

namespace SwAgent.Shim.Tests;

/// <summary>The connected session: stdin ↔ pipe ↔ stdout, byte for byte (SPEC/01 §11).</summary>
public sealed class RelayTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The agent's stdin and stdout, the shim's pipe end and the bridge's end.</summary>
    private sealed class Rig
    {
        public Rig()
        {
            (AgentStdin, ShimIn) = ChannelStream.CreatePair();
            (ShimOut, AgentStdout) = ChannelStream.CreatePair();
            (ShimPipe, Bridge) = ChannelStream.CreatePair();
        }

        /// <summary>The agent writes requests here.</summary>
        public ChannelStream AgentStdin { get; }

        public ChannelStream ShimIn { get; }

        public ChannelStream ShimOut { get; }

        /// <summary>The agent reads answers here.</summary>
        public ChannelStream AgentStdout { get; }

        public ChannelStream ShimPipe { get; }

        public ChannelStream Bridge { get; }

        public Task<RelayEnd> Run() => Relay.RunAsync(ShimIn, ShimOut, ShimPipe, Ct);
    }

    [Fact]
    public async Task Bytes_pass_unchanged_both_ways()
    {
        var rig = new Rig();
        var relay = rig.Run();

        // Not line-aligned, not even UTF-8: the relay must not parse or re-frame anything.
        byte[] up = [.. Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\"}\n{\"part"), 0xFF, 0x00, (byte)'\r'];
        await rig.AgentStdin.WriteAsync(up, Ct);
        Assert.Equal(up, await StreamText.ReadExactlyAsync(rig.Bridge, up.Length, Ct));

        var down = new byte[300_000];
        new Random(7).NextBytes(down);
        await rig.Bridge.WriteAsync(down, Ct);
        Assert.Equal(down, await StreamText.ReadExactlyAsync(rig.AgentStdout, down.Length, Ct));

        Assert.False(relay.IsCompleted);
        rig.AgentStdin.CloseOutput();
        Assert.Equal(RelayEnd.AgentClosed, await relay);
    }

    [Fact]
    public async Task Stdin_closing_ends_the_session()
    {
        var rig = new Rig();
        var relay = rig.Run();
        rig.AgentStdin.CloseOutput();
        Assert.Equal(RelayEnd.AgentClosed, await relay);
    }

    [Fact]
    public async Task The_bridge_closing_the_pipe_ends_the_session()
    {
        var rig = new Rig();
        var relay = rig.Run();
        await StreamText.WriteAsync(rig.Bridge, "last words\n", Ct);
        rig.Bridge.CloseOutput();

        Assert.Equal(RelayEnd.BridgeClosed, await relay);
        Assert.Equal("last words", await StreamText.ReadLineAsync(rig.AgentStdout, Ct));
    }

    [Fact]
    public async Task A_broken_pipe_ends_the_session()
    {
        var rig = new Rig();
        var relay = rig.Run();
        rig.Bridge.Break();
        Assert.Equal(RelayEnd.BridgeClosed, await relay);
    }

    [Fact]
    public async Task A_failed_write_to_the_bridge_ends_the_session()
    {
        var rig = new Rig();
        var relay = rig.Run();
        // The bridge's end goes away: writes to it fail while its own output stays open.
        rig.Bridge.CloseInput();
        await StreamText.WriteAsync(rig.AgentStdin, "request\n", Ct);
        Assert.Equal(RelayEnd.BridgeClosed, await relay);
    }
}
