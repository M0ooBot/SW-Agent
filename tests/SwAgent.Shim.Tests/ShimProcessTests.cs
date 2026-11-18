using System.Text.Json;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Shim.Tests.Support;
using Xunit;

namespace SwAgent.Shim.Tests;

/// <summary>
/// The shim as a process, driven over stdio as an MCP client drives it (SPEC/01 §11, §14 item 8).
/// Each test uses its own test instance (<c>--instance</c>, Debug builds only), so it never reaches
/// an installed bridge; in a Release build these tests skip, and the Release shim's refusal of
/// <c>--instance</c> is checked instead.
/// </summary>
public sealed class ShimProcessTests
{
    private const string Initialize =
        """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"shim-tests","version":"1"}}}""";

#if DEBUG
    private const bool DebugShim = true;
#else
    private const bool DebugShim = false;
#endif

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private static string NewInstance() => "shim-test-" + Guid.NewGuid().ToString("N")[..12];

    private static CancellationTokenSource Deadline()
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Limit);
        return deadline;
    }

    private static void RequireDebugShim() =>
        Assert.SkipUnless(DebugShim, "The process tests need a Debug shim: --instance is a Debug-only test switch (SPEC/01 §2).");

    [Fact]
    public async Task Without_a_bridge_a_session_lists_the_tools_and_gets_bridge_unavailable()
    {
        RequireDebugShim();
        using var deadline = Deadline();
        var ct = deadline.Token;
        await using var shim = ShimProcess.Start("--caller", "windows", "--instance", NewInstance());

        await shim.SendAsync(Initialize, ct);
        var init = (await shim.ReadJsonAsync(ct)).GetProperty("result");
        Assert.Equal("2025-06-18", init.GetProperty("protocolVersion").GetString());
        Assert.Equal("SW-Agent is not running. Start it, then /mcp → reconnect.", init.GetProperty("instructions").GetString());

        await shim.SendAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", ct);
        await shim.SendAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", ct);
        var list = await shim.ReadJsonAsync(ct);
        Assert.Equal(2, list.GetProperty("id").GetInt32());
        Assert.True(JsonElement.DeepEquals(ToolCatalog.LoadEmbedded().ListResult, list.GetProperty("result")));

        await shim.SendAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"sw_status","arguments":{}}}""", ct);
        var call = (await shim.ReadJsonAsync(ct)).GetProperty("result");
        Assert.True(call.GetProperty("isError").GetBoolean());
        using (var text = JsonDocument.Parse(call.GetProperty("content")[0].GetProperty("text").GetString()!))
            Assert.Equal("bridge_unavailable", text.RootElement.GetProperty("error").GetProperty("code").GetString());

        shim.CloseStdin();
        Assert.Equal(0, await shim.WaitForExitAsync(ct));
        Assert.Contains("no bridge", shim.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_a_bridge_the_shim_sends_the_hello_then_relays_byte_for_byte()
    {
        RequireDebugShim();
        using var deadline = Deadline();
        var ct = deadline.Token;
        var instance = NewInstance();
        await using var bridge = new FakeBridge(instance);
        await using var shim = ShimProcess.Start("--caller", "wsl", "--distro", "Ubuntu-24.04", "--automount", "/mnt/", "--instance", instance);

        var hello = await bridge.AcceptAsync(new HelloReply(true), ct);
        Assert.Equal(ClientRole.Agent, hello.Role);
        Assert.Equal(HelloLine.ProtocolVersion, hello.Protocol);
        Assert.Equal("0.1.0", hello.Client);
        Assert.True(Guid.TryParse(hello.SessionId, out _));
        Assert.Equal(new CallerInfo(CallerPlatform.Wsl, "Ubuntu-24.04", "/mnt/"), hello.ToCallerInfo());

        await shim.SendAsync(Initialize, ct);
        Assert.Equal(Initialize, await StreamText.ReadLineAsync(bridge.Pipe, ct));

        const string answer = """{"jsonrpc":"2.0","id":1,"result":{"from":"the fake bridge"}}""";
        await StreamText.WriteAsync(bridge.Pipe, answer + "\n", ct);
        Assert.Equal("the fake bridge", (await shim.ReadJsonAsync(ct)).GetProperty("result").GetProperty("from").GetString());

        shim.CloseStdin();
        Assert.Equal(AgentSession.ExitAgentClosed, await shim.WaitForExitAsync(ct));
        Assert.Empty(await StreamText.ReadToEndAsync(bridge.Pipe, ct));
    }

    [Fact]
    public async Task When_the_bridge_drops_the_pipe_the_shim_exits()
    {
        RequireDebugShim();
        using var deadline = Deadline();
        var ct = deadline.Token;
        var instance = NewInstance();
        await using var shim = ShimProcess.Start("--caller", "windows", "--instance", instance);
        await using (var bridge = new FakeBridge(instance))
        {
            var hello = await bridge.AcceptAsync(new HelloReply(true), ct);
            Assert.Equal(CallerInfo.Windows, hello.ToCallerInfo());
        }

        Assert.Equal(AgentSession.ExitBridgeClosed, await shim.WaitForExitAsync(ct));
        Assert.Contains("pipe closed", shim.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_hello_falls_back_to_the_no_bridge_server_with_the_reason()
    {
        RequireDebugShim();
        using var deadline = Deadline();
        var ct = deadline.Token;
        var instance = NewInstance();
        await using var bridge = new FakeBridge(instance);
        await using var shim = ShimProcess.Start("--caller", "windows", "--instance", instance);
        await bridge.AcceptAsync(new HelloReply(false, "this session's shim is older than the bridge; restart the agent session"), ct);

        await shim.SendAsync(Initialize, ct);
        Assert.Contains("older than the bridge", (await shim.ReadJsonAsync(ct)).GetProperty("result").GetProperty("instructions").GetString(), StringComparison.Ordinal);

        await shim.SendAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"db_search","arguments":{"query":"x"}}}""", ct);
        var call = (await shim.ReadJsonAsync(ct)).GetProperty("result");
        Assert.Contains("older than the bridge", call.GetProperty("content")[0].GetProperty("text").GetString(), StringComparison.Ordinal);

        shim.CloseStdin();
        Assert.Equal(0, await shim.WaitForExitAsync(ct));
    }

    [Theory]
    [InlineData]
    [InlineData("--caller", "wsl", "--distro", "Ubuntu")]
    [InlineData("--caller", "macos")]
    public async Task A_usage_error_prints_usage_and_exits_2(params string[] args)
    {
        using var deadline = Deadline();
        await using var shim = ShimProcess.Start(args);
        Assert.Equal(2, await shim.WaitForExitAsync(deadline.Token));
        Assert.Contains("usage: SwAgent.Shim --caller windows", shim.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Deny_check_as_a_process_denies_allows_and_blocks()
    {
        using var deadline = Deadline();
        var ct = deadline.Token;

        async Task<(int Exit, string Stdout, string Stderr)> Check(string input)
        {
            await using var shim = ShimProcess.Start("--deny-check");
            await StreamText.WriteAsync(shim.Stdin, input, ct);
            shim.CloseStdin();
            var stdout = await StreamText.ReadToEndAsync(shim.Stdout, ct);
            return (await shim.WaitForExitAsync(ct), System.Text.Encoding.UTF8.GetString(stdout), shim.Stderr);
        }

        var denied = await Check("""{"tool_name":"Read","tool_input":{"file_path":"C:\\w\\PART.SLDPRT."}}""");
        Assert.Equal((0, DenyCheck.DenyJson + "\n"), (denied.Exit, denied.Stdout));

        var allowed = await Check("""{"tool_name":"Read","tool_input":{"file_path":"C:\\w\\notes.md"}}""");
        Assert.Equal((0, ""), (allowed.Exit, allowed.Stdout));

        var blocked = await Check("""{"tool_name":"Write","tool_input":{"file_path":""");
        Assert.Equal((2, ""), (blocked.Exit, blocked.Stdout));
        Assert.Contains("could not decide", blocked.Stderr, StringComparison.Ordinal);

        // A lone surrogate escape used to crash the process (an exit code Claude Code lets through).
        var surrogate = await Check("""{"tool_name":"Read","tool_input":{"file_path":"\ud800.sldprt"}}""");
        Assert.Equal((2, ""), (surrogate.Exit, surrogate.Stdout));
        Assert.Contains("could not decide", surrogate.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_release_shim_refuses_the_instance_switch()
    {
        Assert.SkipWhen(DebugShim, "Checked against a Release shim.");
        using var deadline = Deadline();
        await using var shim = ShimProcess.Start("--caller", "windows", "--instance", NewInstance());
        Assert.Equal(2, await shim.WaitForExitAsync(deadline.Token));
        Assert.Contains("only Debug builds", shim.Stderr, StringComparison.Ordinal);
    }
}
