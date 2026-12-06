using System.Text;
using System.Text.Json;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Tests.Mcp;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Shim;
using Xunit;

namespace SwAgent.Bridge.Tests;

/// <summary>
/// The bridge's Phase B session side through its pipe (SPEC/02 §10.5, §11.3, §11.4, §16): hello protocol 2 with
/// <c>resumed</c>, the registry, <c>listChanged</c>, every version the shim may replay, <c>tools.json</c> and the start
/// markers at start, and the Debug pipe commands.
/// </summary>
public sealed class SessionsAndCommandsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_sdks_initialize_offers_tools_with_list_changed_as_the_shim_promises()
    {
        await using var bridge = await BridgeUnderTest.StartAsync();
        await using var client = await bridge.ConnectAsync();
        Assert.True(client.Mcp.ServerCapabilities.Tools?.ListChanged);
        Assert.Equal(ToolCatalog.Instructions, client.Mcp.ServerInstructions);
    }

    [Theory]
    [MemberData(nameof(ShimVersions))]
    public async Task The_sdk_accepts_every_version_the_shim_replays_unchanged(string version)
    {
        await using var bridge = await BridgeUnderTest.StartAsync();
        await using var pipe = await bridge.HelloAsync(FakeShim.Hello());
        var request = """{"jsonrpc":"2.0","id":"swagent-shim-init-1","method":"initialize","params":{"protocolVersion":"VERSION","capabilities":{},"clientInfo":{"name":"t","version":"1"}}}""".Replace("VERSION", version, StringComparison.Ordinal);
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(request + "\n"), Ct);
        var line = await ReadLineAsync(pipe);
        using var answer = JsonDocument.Parse(line);
        Assert.Equal("swagent-shim-init-1", answer.RootElement.GetProperty("id").GetString());
        Assert.Equal(version, answer.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString());
    }

    public static TheoryData<string> ShimVersions() => [.. McpProtocolVersions.Supported];

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Protocol_1_and_2_are_served(int protocol)
    {
        await using var bridge = await BridgeUnderTest.StartAsync();
        await using var pipe = await bridge.HelloAsync(FakeShim.Hello(protocol: protocol));
        Assert.Null(AgentPipeServer.Refusal(FakeShim.Hello(protocol: protocol)));
    }

    [Fact]
    public async Task A_resumed_hello_is_logged_with_its_session_id_and_an_old_connection_of_that_id_is_closed()
    {
        await using var bridge = await BridgeUnderTest.StartAsync();
        var id = Guid.NewGuid().ToString();
        await using var first = await bridge.ConnectAsync(id);
        await using var second = await bridge.ConnectAsync(id, resumed: true);
        await FakeWorkers.Until(() => bridge.Log.Has("session.replaced"), TimeSpan.FromSeconds(10), "the old connection replaced");
        Assert.Contains(bridge.Log.Lines, l => l.StartsWith("session.resumed " + id, StringComparison.Ordinal));
        await FakeWorkers.Until(() => bridge.Log.Lines.Any(l => l == "session.closed " + id), TimeSpan.FromSeconds(10), "the old connection closed");

        var (status, isError) = await second.CallAsync("sw_status");
        Assert.False(isError, status.ToJsonString());
        Assert.Single(bridge.Host.Sessions.Snapshot());
    }

    [Fact]
    public async Task At_start_the_bridge_writes_tools_json_and_deletes_the_start_markers()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(null, null, null, testCommands: false, beforeStart: root =>
        {
            BridgeStartMarkers.WriteQuitByUser(root.QuitByUserPath, DateTimeOffset.UtcNow);
            BridgeStartMarkers.WriteStartFailed(root.StartFailedPath, DateTimeOffset.UtcNow, "earlier");
        });
        Assert.False(File.Exists(bridge.DataRoot.QuitByUserPath));
        Assert.False(File.Exists(bridge.DataRoot.StartFailedPath));
        using var toolsJson = JsonDocument.Parse(File.ReadAllBytes(bridge.DataRoot.ToolsJsonPath));
        ToolsJsonTests.AssertValid(toolsJson.RootElement, bridge.Host.Versions.Bridge); // test_sleep is served, never written
    }

    [Fact]
    public async Task The_test_role_is_refused_without_test_commands()
    {
        await using var bridge = await BridgeUnderTest.StartAsync();
        await using var pipe = await FakeShim.ConnectAsync(bridge.PipeName, Ct);
        await HelloLine.WriteAsync(pipe, TestHello(), Ct);
        var reply = await HelloLine.ReadReplyAsync(pipe, Ct);
        Assert.False(reply.Ok);
        Assert.Contains("--test-commands", reply.Reason, StringComparison.Ordinal);
    }

#if DEBUG
    [Fact]
    public async Task Write_approval_requires_its_own_opt_in_and_never_logs_the_nonce()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(null, null, null, testCommands: true, beforeStart: null);
        var nonce = Guid.NewGuid().ToString("N");
        var answer = await CommandAsync(bridge, $"approve-write example {nonce} ignored ignored ignored");
        Assert.False(answer.GetProperty("ok").GetBoolean());
        Assert.Contains("unknown command 'approve-write'", answer.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain(bridge.Log.Lines, row => row.Contains(nonce, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Quit_by_user_answers_then_writes_the_marker_and_quits_as_the_tray_does()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(null, null, null, testCommands: true, beforeStart: null);
        var answer = await CommandAsync(bridge, "quit-by-user");
        Assert.True(answer.GetProperty("ok").GetBoolean());
        await FakeWorkers.Until(() => !bridge.QuitRequests.IsEmpty, TimeSpan.FromSeconds(10), "the quit");
        Assert.True(File.Exists(bridge.DataRoot.QuitByUserPath));
        Assert.Contains("tray Quit", Assert.Single(bridge.QuitRequests), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("frobnicate", "unknown command 'frobnicate'")]
    [InlineData("quit-by-user now", "takes no arguments")]
    [InlineData("", "no command")]
    public async Task A_bad_command_gets_an_error_and_changes_nothing(string command, string error)
    {
        await using var bridge = await BridgeUnderTest.StartAsync(null, null, null, testCommands: true, beforeStart: null);
        var answer = await CommandAsync(bridge, command);
        Assert.False(answer.GetProperty("ok").GetBoolean());
        Assert.Contains(error, answer.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Empty(bridge.QuitRequests);
        Assert.False(File.Exists(bridge.DataRoot.QuitByUserPath));
    }

    [Fact]
    public void The_answer_lines_are_the_specs()
    {
        Assert.Equal("""{"ok":true}""", Encoding.UTF8.GetString(TestCommands.AnswerJson(TestCommandOutcome.Ok())));
        Assert.Equal("""{"ok":false,"error":"why"}""", Encoding.UTF8.GetString(TestCommands.AnswerJson(TestCommandOutcome.Fail("why"))));
    }

#else
    [Fact]
    public async Task A_release_bridge_refuses_the_test_role_even_when_its_config_asks_for_commands()
    {
        // Review B2 #13: Release has no pipe-command code at all; the role stays parsed and refused.
        await using var bridge = await BridgeUnderTest.StartAsync(null, null, null, testCommands: true, beforeStart: null);
        await using var pipe = await FakeShim.ConnectAsync(bridge.PipeName, Ct);
        await HelloLine.WriteAsync(pipe, TestHello(), Ct);
        var reply = await HelloLine.ReadReplyAsync(pipe, Ct);
        Assert.False(reply.Ok);
        Assert.Contains("Debug bridge", reply.Reason, StringComparison.Ordinal);
    }
#endif

    internal static AgentHello TestHello() => new(ClientRole.Test, HelloLine.ProtocolVersion, "test", Guid.NewGuid().ToString());

#if DEBUG
    internal static async Task<JsonElement> CommandAsync(BridgeUnderTest bridge, string command)
    {
        await using var pipe = await bridge.HelloAsync(TestHello());
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(command + "\n"), Ct);
        var line = await ReadLineAsync(pipe);
        Assert.Equal(0, await pipe.ReadAsync(new byte[1], Ct)); // the bridge closes after its one answer
        using var document = JsonDocument.Parse(line);
        return document.RootElement.Clone();
    }
#endif

    private static async Task<string> ReadLineAsync(Stream pipe)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        var bytes = new List<byte>();
        var one = new byte[1];
        while (await pipe.ReadAsync(one, limit.Token) == 1 && one[0] != (byte)'\n')
            bytes.Add(one[0]);
        return Encoding.UTF8.GetString([.. bytes]);
    }
}
