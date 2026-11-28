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
    public async Task Without_a_bridge_or_a_task_initialize_is_answered_at_once_and_calls_say_no_start_is_possible()
    {
        RequireDebugShim();
        using var deadline = Deadline();
        var ct = deadline.Token;
        await using var shim = ShimProcess.Start("--caller", "windows", "--instance", NewInstance());

        await shim.SendAsync(Initialize, ct);
        var init = (await shim.ReadJsonAsync(ct)).GetProperty("result");
        Assert.Equal("2025-06-18", init.GetProperty("protocolVersion").GetString());
        Assert.True(init.GetProperty("capabilities").GetProperty("tools").GetProperty("listChanged").GetBoolean());
        Assert.Equal(ShimCatalog.EmbeddedInstructions, init.GetProperty("instructions").GetString());

        await shim.SendAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", ct);
        await shim.SendAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", ct);
        var list = await shim.ReadJsonAsync(ct);
        Assert.Equal(2, list.GetProperty("id").GetInt32());
        Assert.True(JsonElement.DeepEquals(ToolCatalog.LoadEmbedded().ListResult, list.GetProperty("result")));

        // The test instance has no scheduled task: the real COM trigger finds none, so no start is possible.
        await shim.SendAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"sw_status","arguments":{}}}""", ct);
        var call = (await shim.ReadJsonAsync(ct)).GetProperty("result");
        Assert.True(call.GetProperty("isError").GetBoolean());
        using (var text = JsonDocument.Parse(call.GetProperty("content")[0].GetProperty("text").GetString()!))
        {
            Assert.Equal("bridge_unavailable", text.RootElement.GetProperty("error").GetProperty("code").GetString());
            Assert.Equal(BridgeUnavailable.NoStartPossible().Message, text.RootElement.GetProperty("error").GetProperty("message").GetString());
        }

        shim.CloseStdin();
        Assert.Equal(0, await shim.WaitForExitAsync(ct));
        Assert.Contains("scheduled task is missing", shim.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_a_bridge_the_shim_replays_initialize_relays_and_survives_a_drop()
    {
        RequireDebugShim();
        using var deadline = Deadline();
        var ct = deadline.Token;
        var instance = NewInstance();
        await using var shim = ShimProcess.Start("--caller", "wsl", "--distro", "Ubuntu-24.04", "--automount", "/mnt/", "--instance", instance);
        AgentHello firstHello;
        await using (var bridge = new FakeBridge(instance))
        {
            await shim.SendAsync(Initialize, ct);
            Assert.Equal(1, (await shim.ReadJsonAsync(ct)).GetProperty("id").GetInt32()); // the shim's own answer

            firstHello = await bridge.AcceptAsync(new HelloReply(true), ct);
            Assert.Equal(ClientRole.Agent, firstHello.Role);
            Assert.Equal(HelloLine.ProtocolVersion, firstHello.Protocol);
            Assert.Null(firstHello.Resumed);
            Assert.Equal("0.1.0", firstHello.Client);
            Assert.True(Guid.TryParse(firstHello.SessionId, out _));
            Assert.Equal(new CallerInfo(CallerPlatform.Wsl, "Ubuntu-24.04", "/mnt/"), firstHello.ToCallerInfo());

            await AnswerReplayAsync(bridge, ct);
            Assert.Equal("notifications/tools/list_changed", (await shim.ReadJsonAsync(ct)).GetProperty("method").GetString());

            await shim.SendAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"sw_status","arguments":{}}}""", ct);
            using (var relayed = JsonDocument.Parse((await StreamText.ReadLineAsync(bridge.Pipe, ct))!))
                Assert.Equal(2, relayed.RootElement.GetProperty("id").GetInt32());
            await StreamText.WriteAsync(bridge.Pipe, """{"jsonrpc":"2.0","id":2,"result":{"from":"the fake bridge"}}""" + "\n", ct);
            Assert.Equal("the fake bridge", (await shim.ReadJsonAsync(ct)).GetProperty("result").GetProperty("from").GetString());

            await shim.SendAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"test_sleep","arguments":{}}}""", ct);
            await StreamText.ReadLineAsync(bridge.Pipe, ct);
        }

        // The pipe dropped with a call in flight: answered at once, and the shim stays.
        using (var restarted = JsonDocument.Parse((await shim.ReadJsonAsync(ct)).GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!))
            Assert.Equal("bridge_restarted", restarted.RootElement.GetProperty("error").GetProperty("code").GetString());

        await using (var again = new FakeBridge(instance))
        {
            var hello = await again.AcceptAsync(new HelloReply(true), ct);
            Assert.Equal(firstHello.SessionId, hello.SessionId);
            Assert.True(hello.Resumed);
            await AnswerReplayAsync(again, ct);
            Assert.Equal("notifications/tools/list_changed", (await shim.ReadJsonAsync(ct)).GetProperty("method").GetString());

            shim.CloseStdin();
            Assert.Equal(ShimSession.ExitAgentClosed, await shim.WaitForExitAsync(ct));
            Assert.Null(await StreamText.ReadLineAsync(again.Pipe, ct));
        }
    }

    [Fact]
    public async Task A_refused_hello_gives_the_reason_to_every_call()
    {
        RequireDebugShim();
        using var deadline = Deadline();
        var ct = deadline.Token;
        var instance = NewInstance();
        await using var bridge = new FakeBridge(instance);
        await using var shim = ShimProcess.Start("--caller", "windows", "--instance", instance);
        await shim.SendAsync(Initialize, ct);
        await shim.ReadJsonAsync(ct);
        await bridge.AcceptAsync(new HelloReply(false, "this session's shim is older than the bridge; restart the agent session"), ct);

        string text;
        do
        {
            await shim.SendAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"db_search","arguments":{"query":"x"}}}""", ct);
            text = (await shim.ReadJsonAsync(ct)).GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        }
        while (!text.Contains("refused", StringComparison.Ordinal)); // the first call can race the hello's answer
        Assert.Contains("older than the bridge", text, StringComparison.Ordinal);

        shim.CloseStdin();
        Assert.Equal(0, await shim.WaitForExitAsync(ct));
    }

    private static async Task AnswerReplayAsync(FakeBridge bridge, CancellationToken ct)
    {
        using var replay = JsonDocument.Parse((await StreamText.ReadLineAsync(bridge.Pipe, ct))!);
        var id = replay.RootElement.GetProperty("id").GetString();
        Assert.StartsWith("swagent-shim-init-", id, StringComparison.Ordinal);
        Assert.Equal("2025-06-18", replay.RootElement.GetProperty("params").GetProperty("protocolVersion").GetString());
        await StreamText.WriteAsync(bridge.Pipe, """{"jsonrpc":"2.0","id":""" + "\"" + id + "\"" + ""","result":{"protocolVersion":"2025-06-18"}}""" + "\n", ct);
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
    public async Task Shell_hooks_as_processes_advise_deny_and_exit_zero()
    {
        using var deadline = Deadline();
        var ct = deadline.Token;

        async Task<(int Exit, string Stdout)> Check(string input, params string[] args)
        {
            await using var shim = ShimProcess.Start(args);
            await StreamText.WriteAsync(shim.Stdin, input, ct);
            shim.CloseStdin();
            var stdout = await StreamText.ReadToEndAsync(shim.Stdout, ct);
            return (await shim.WaitForExitAsync(ct), System.Text.Encoding.UTF8.GetString(stdout));
        }

        // The WSL hook script passes --wsl-root, empty when wslpath fails.
        var write = await Check("""{"session_id":"s","tool_name":"Bash","tool_input":{"command":"python -c \"d.EditSketch()\""}}""",
            "--shell-warning", "--wsl-root", "");
        Assert.Equal(0, write.Exit);
        Assert.Contains("rollback state", write.Stdout, StringComparison.Ordinal);

        var reading = await Check("""{"tool_name":"Bash","tool_input":{"command":"grep -n GetActiveObject swcom.py"}}""", "--shell-warning");
        Assert.Equal((0, ""), reading);

        var existence = await Check("""{"tool_name":"Bash","tool_input":{"command":"ls -l /mnt/c/CAD/gear.SLDASM"}}""",
            "--codex-deny-check", "--wsl-root", @"\\wsl.localhost\Ubuntu\");
        Assert.Equal((0, ""), existence);
        var windowsExistence = await Check("""{"tool_name":"Bash","tool_input":{"command":"Test-Path C:\\CAD\\gear.SLDASM"}}""", "--codex-deny-check");
        Assert.Equal((0, ""), windowsExistence);

        var content = await Check("""{"tool_name":"Bash","tool_input":{"command":"cat gear.SLDASM"}}""", "--codex-deny-check");
        Assert.Equal((0, CodexDenyCheck.ShellDenyJson + Environment.NewLine), content);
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
