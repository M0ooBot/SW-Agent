using System.Diagnostics;
using System.Text.Json;
using SwAgent.Core;
using SwAgent.Shim.Tests.Support;
using Xunit;

namespace SwAgent.Shim.Tests;

/// <summary>
/// The shim's connection state machine on fake streams (SPEC/02 §10, §16): its own <c>initialize</c> answer, the
/// replay at each connect, the drop with requests in flight, the 20 s call wait (shortened), <c>server/discover</c>,
/// a refused hello, and the start rules.
/// </summary>
public sealed class ShimSessionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task Until(Func<bool> condition, string what, int seconds = 10)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(seconds), "Timed out waiting for: " + what);
            await Task.Delay(10, Ct);
        }
    }

    /// <summary>Timings where a waiting call's own 20 s (here 10 s) is far longer than anything the test waits for, so "answered before its wait ran out" is not a race.</summary>
    private static ShimTimings LongWait => ShimRig.Fast with { CallWait = TimeSpan.FromSeconds(10), StartWindow = TimeSpan.FromSeconds(30) };

    private static string Message(JsonElement answer) => ShimRig.FailureBody(answer).GetProperty("error").GetProperty("message").GetString()!;

    [Fact]
    public async Task Initialize_is_answered_by_the_shim_at_once_with_list_changed_and_no_bridge()
    {
        // "At once" without a clock: the answer comes while the session's first trigger is still inside the Task Scheduler.
        using var gate = new ManualResetEventSlim(false);
        await using var rig = new ShimRig();
        rig.Trigger.Gate = gate;
        rig.Trigger.Outcome = TriggerOutcome.Missing;
        rig.Start();
        await Until(() => rig.Trigger.Runs == 1, "the first trigger");
        var result = await rig.InitializeAsync(Ct);
        Assert.False(gate.IsSet);
        Assert.Equal(1, rig.Trigger.Runs);
        Assert.True(result.GetProperty("capabilities").GetProperty("tools").GetProperty("listChanged").GetBoolean());
        Assert.Equal(ShimCatalog.EmbeddedInstructions, result.GetProperty("instructions").GetString());
        Assert.Equal(0, rig.Connector.Attempts);
    }

    [Fact]
    public async Task Before_initialize_the_shim_triggers_a_start_but_does_not_connect()
    {
        await using var rig = new ShimRig().Start();
        rig.Trigger.StartsBridge = true;
        await Until(() => rig.Trigger.Runs == 1 && rig.Probe.Present, "the trigger at start");

        await rig.SendAsync("""{"jsonrpc":"2.0","id":"p","method":"ping"}""", Ct);
        Assert.Equal("{}", (await rig.ReadAsync(Ct)).GetProperty("result").GetRawText());
        await rig.SendAsync("""{"jsonrpc":"2.0","id":"d","method":"server/discover"}""", Ct);
        Assert.Equal(LocalServer.MethodNotFound, (await rig.ReadAsync(Ct)).GetProperty("error").GetProperty("code").GetInt32());
        await rig.SendAsync("""{"jsonrpc":"2.0","id":"l","method":"tools/list"}""", Ct);
        Assert.Equal(LocalServer.InvalidRequest, (await rig.ReadAsync(Ct)).GetProperty("error").GetProperty("code").GetInt32());

        await Task.Delay(300, Ct);
        Assert.Equal(0, rig.Connector.Attempts); // the pipe is there, but the client has not initialized
        Assert.Equal(ShimState.Uninitialized, rig.Session.State);

        await rig.InitializeAsync(Ct);
        var bridge = await rig.AcceptAsync(Ct);
        Assert.Equal(rig.SessionId, bridge.Hello.SessionId);
        Assert.Equal(2, bridge.Hello.Protocol);
        Assert.Null(bridge.Hello.Resumed);
    }

    [Fact]
    public async Task The_replay_uses_the_shims_id_and_the_answered_version_and_its_response_is_dropped()
    {
        await using var rig = new ShimRig().Start();
        rig.Probe.Present = true;
        // A version the shim does not know: it answered the newest, and the bridge is asked for exactly that.
        var result = await rig.InitializeAsync(Ct, ShimRig.Initialize.Replace("2025-06-18", "2099-01-01", StringComparison.Ordinal));
        Assert.Equal(McpProtocolVersions.Newest, result.GetProperty("protocolVersion").GetString());
        await rig.SendAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", Ct);

        var bridge = await rig.Connector.NextAsync(Ct);
        var init = await bridge.AnswerInitializeAsync(Ct);
        Assert.Equal("swagent-shim-init-1", init.GetProperty("id").GetString());
        Assert.Equal(McpProtocolVersions.Newest, init.GetProperty("params").GetProperty("protocolVersion").GetString());
        Assert.Equal("rig", init.GetProperty("params").GetProperty("clientInfo").GetProperty("name").GetString());
        Assert.Equal("notifications/initialized", (await bridge.ReadAsync(Ct)).GetProperty("method").GetString());
        // The client gets list_changed, never the bridge's initialize response.
        Assert.Equal("notifications/tools/list_changed", (await rig.ReadAsync(Ct)).GetProperty("method").GetString());

        await rig.SendAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"sw_status","arguments":{}}}""", Ct);
        var call = await bridge.ReadAsync(Ct);
        Assert.Equal(2, call.GetProperty("id").GetInt32());
        await bridge.SendAsync("""{"jsonrpc":"2.0","id":2,"result":{"content":[{"type":"text","text":"{}"}]}}""", Ct);
        Assert.Equal(2, (await rig.ReadAsync(Ct)).GetProperty("id").GetInt32());
        Assert.Equal(ShimState.Connected, rig.Session.State);
    }

    [Fact]
    public async Task Lines_sent_while_connecting_are_buffered_and_sent_in_order_after_the_replay()
    {
        await using var rig = new ShimRig().Start();
        rig.Probe.Present = true;
        await rig.InitializeAsync(Ct);
        var bridge = await rig.Connector.NextAsync(Ct);
        await Until(() => rig.Session.State == ShimState.Connecting, "connecting");
        var replay = await bridge.ReadAsync(Ct);
        await rig.SendAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", Ct);
        await rig.SendAsync("""{"jsonrpc":"2.0","id":"a","method":"ping"}""", Ct);
        await rig.SendAsync("""{"jsonrpc":"2.0","id":"b","method":"tools/list"}""", Ct);
        await Task.Delay(100, Ct);
        await bridge.SendAsync($$$"""{"jsonrpc":"2.0","id":{{{replay.GetProperty("id").GetRawText()}}},"result":{"protocolVersion":"2025-06-18"}}""", Ct);

        Assert.Equal("notifications/initialized", (await bridge.ReadAsync(Ct)).GetProperty("method").GetString());
        Assert.Equal("a", (await bridge.ReadAsync(Ct)).GetProperty("id").GetString());
        Assert.Equal("b", (await bridge.ReadAsync(Ct)).GetProperty("id").GetString());
    }

    [Fact]
    public async Task A_drop_answers_the_requests_in_flight_then_the_shim_reconnects_resumed_with_list_changed()
    {
        await using var rig = new ShimRig().Start();
        rig.Probe.Present = true;
        rig.Trigger.StartsBridge = true;
        await rig.InitializeAsync(Ct);
        var first = await rig.AcceptAsync(Ct);

        await rig.SendAsync("""{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"test_sleep","arguments":{"seconds":60}}}""", Ct);
        await rig.SendAsync("""{"jsonrpc":"2.0","id":"str-id","method":"ping"}""", Ct);
        await rig.SendAsync("""{"jsonrpc":"2.0","id":"done","method":"ping"}""", Ct);
        await first.ReadAsync(Ct);
        await first.ReadAsync(Ct);
        await first.ReadAsync(Ct);
        await first.SendAsync("""{"jsonrpc":"2.0","id":"done","result":{}}""", Ct);
        Assert.Equal("done", (await rig.ReadAsync(Ct)).GetProperty("id").GetString());

        rig.Probe.Present = false;
        first.Drop();
        var answers = new[] { await rig.ReadAsync(Ct), await rig.ReadAsync(Ct) }.ToDictionary(a => a.GetProperty("id").GetRawText());
        Assert.Equal(2, answers.Count);
        var call = ShimRig.FailureBody(answers["7"]);
        Assert.Equal("bridge_restarted", call.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("SW-Agent restarted while this call ran; retry it", call.GetProperty("error").GetProperty("message").GetString());
        var ping = answers["\"str-id\""].GetProperty("error");
        Assert.Equal(-32603, ping.GetProperty("code").GetInt32());
        Assert.Equal("bridge_restarted", ping.GetProperty("data").GetProperty("code").GetString());

        // The pipe is absent: the trigger starts the bridge again, and the shim reconnects with the same session id.
        var second = await rig.AcceptAsync(Ct);
        Assert.Equal(rig.SessionId, second.Hello.SessionId);
        Assert.True(second.Hello.Resumed);
        Assert.True(rig.Trigger.Runs >= 1);

        await rig.SendAsync("""{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"sw_status","arguments":{}}}""", Ct);
        Assert.Equal(8, (await second.ReadAsync(Ct)).GetProperty("id").GetInt32());
    }

    [Fact]
    public async Task A_partial_line_left_at_a_drop_is_dropped_and_a_batch_in_flight_is_answered_whole()
    {
        await using var rig = new ShimRig().Start();
        rig.Probe.Present = true;
        await rig.InitializeAsync(Ct, ShimRig.Initialize.Replace("2025-06-18", LocalServer.BatchProtocolVersion, StringComparison.Ordinal));
        var bridge = await rig.AcceptAsync(Ct);
        await rig.SendAsync("""[{"jsonrpc":"2.0","id":1,"method":"ping"},{"jsonrpc":"2.0","id":2,"method":"tools/list"},{"jsonrpc":"2.0","method":"notifications/x"}]""", Ct);
        await bridge.ReadAsync(Ct);
        await StreamText.WriteAsync(bridge.Stream, """{"jsonrpc":"2.0","id":1,"res""", Ct);
        rig.Probe.Present = false;
        bridge.Drop();

        var ids = new[] { await rig.ReadAsync(Ct), await rig.ReadAsync(Ct) }.Select(a => a.GetProperty("id").GetInt32()).Order();
        Assert.Equal([1, 2], ids);
    }

    [Fact]
    public async Task At_a_drop_after_a_tray_quit_a_call_in_flight_gets_the_quit_text_and_no_start_is_triggered()
    {
        await using var rig = new ShimRig().Start();
        rig.Probe.Present = true;
        await rig.InitializeAsync(Ct);
        var bridge = await rig.AcceptAsync(Ct);
        await rig.SendAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"sw_status"}}""", Ct);
        await bridge.ReadAsync(Ct);
        rig.WriteQuitByUser();
        rig.Probe.Present = false;
        bridge.Drop();

        var body = ShimRig.FailureBody(await rig.ReadAsync(Ct));
        Assert.Equal("bridge_unavailable", body.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(BridgeUnavailable.QuitFromTray().Message, body.GetProperty("error").GetProperty("message").GetString());

        // A new call is answered at once with the same text, and the task is never triggered.
        var clock = Stopwatch.StartNew();
        await rig.SendAsync("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"sw_status"}}""", Ct);
        var next = ShimRig.FailureBody(await rig.ReadAsync(Ct));
        Assert.True(clock.Elapsed < rig.Timings.CallWait, $"the call waited {clock.Elapsed}");
        Assert.Equal(BridgeUnavailable.QuitFromTray().Message, next.GetProperty("error").GetProperty("message").GetString());
        await Task.Delay(500, Ct);
        Assert.Equal(0, rig.Trigger.Runs);
    }

    [Fact]
    public async Task A_call_while_a_start_is_under_way_waits_and_is_relayed_when_the_bridge_comes()
    {
        await using var rig = new ShimRig().Start();
        await Until(() => rig.Trigger.Runs == 1, "the trigger at start");
        await rig.InitializeAsync(Ct);

        var clock = Stopwatch.StartNew();
        await rig.SendAsync("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"test_job","arguments":{}}}""", Ct);
        await Task.Delay(400, Ct);
        rig.Probe.Present = true;
        var bridge = await rig.AcceptAsync(Ct);
        var relayed = await bridge.ReadAsync(Ct);
        Assert.Equal("test_job", relayed.GetProperty("params").GetProperty("name").GetString()); // no catalog check
        await bridge.SendAsync("""{"jsonrpc":"2.0","id":5,"result":{"content":[{"type":"text","text":"from the bridge"}]}}""", Ct);
        var answer = await rig.ReadAsync(Ct);
        Assert.Equal("from the bridge", answer.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
        Assert.True(clock.Elapsed < rig.Timings.CallWait, $"took {clock.Elapsed}");
    }

    [Fact]
    public async Task A_call_while_a_start_is_under_way_fails_after_the_wait_when_no_bridge_comes()
    {
        await using var rig = new ShimRig().Start();
        await Until(() => rig.Trigger.Runs == 1, "the trigger at start");
        await rig.InitializeAsync(Ct);

        var clock = Stopwatch.StartNew();
        await rig.SendAsync("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"sw_status"}}""", Ct);
        var body = ShimRig.FailureBody(await rig.ReadAsync(Ct));
        Assert.True(clock.Elapsed >= rig.Timings.CallWait - TimeSpan.FromMilliseconds(50), $"answered after {clock.Elapsed}");
        Assert.Equal(BridgeUnavailable.StartingTimedOut().Message, body.GetProperty("error").GetProperty("message").GetString());
        Assert.Equal("SW-Agent is starting and did not answer within 20 s; try again in a moment", body.GetProperty("error").GetProperty("message").GetString());

        // Other requests are answered meanwhile, not held behind the waiting call.
        await rig.SendAsync("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"sw_status"}}""", Ct);
        await rig.SendAsync("""{"jsonrpc":"2.0","id":6,"method":"ping"}""", Ct);
        Assert.Equal(6, (await rig.ReadAsync(Ct)).GetProperty("id").GetInt32());
    }

    [Fact]
    public async Task A_missing_task_answers_at_once_with_the_could_not_be_started_text()
    {
        await using var rig = new ShimRig().Start();
        rig.Trigger.Outcome = TriggerOutcome.Missing;
        await Until(() => rig.Trigger.Runs == 1, "the trigger at start");
        await rig.InitializeAsync(Ct);
        var clock = Stopwatch.StartNew();
        await rig.SendAsync("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"sw_status"}}""", Ct);
        var body = ShimRig.FailureBody(await rig.ReadAsync(Ct));
        Assert.True(clock.Elapsed < rig.Timings.CallWait, $"the call waited {clock.Elapsed}");
        Assert.Equal(BridgeUnavailable.NoStartPossible().Message, body.GetProperty("error").GetProperty("message").GetString());
        Assert.Contains("missing", rig.LogText, StringComparison.Ordinal);

        // It keeps watching: a bridge started by hand is reached.
        rig.Probe.Present = true;
        await rig.AcceptAsync(Ct);
    }

    [Fact]
    public async Task A_disabled_task_is_being_updated_tried_every_retry_and_starts_once_enabled()
    {
        await using var rig = new ShimRig().Start();
        rig.Trigger.Outcome = TriggerOutcome.Disabled;
        await rig.InitializeAsync(Ct);
        await Until(() => rig.Trigger.Runs >= 3, "the disabled task tried again");

        await rig.SendAsync("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"sw_status"}}""", Ct);
        var body = ShimRig.FailureBody(await rig.ReadAsync(Ct));
        Assert.Equal("SW-Agent is being updated; try again in a moment", body.GetProperty("error").GetProperty("message").GetString());

        rig.Trigger.Outcome = TriggerOutcome.Started;
        rig.Trigger.StartsBridge = true;
        await rig.AcceptAsync(Ct);
    }

    [Fact]
    public async Task A_recent_start_failure_holds_the_trigger_and_gives_its_reason()
    {
        await using var rig = new ShimRig();
        BridgeStartMarkers.WriteStartFailed(rig.DataRoot.StartFailedPath, DateTimeOffset.UtcNow, "SW-Agent cannot open its agent pipe");
        rig.Start();
        await rig.InitializeAsync(Ct);
        await rig.SendAsync("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"sw_status"}}""", Ct);
        var body = ShimRig.FailureBody(await rig.ReadAsync(Ct));
        Assert.Equal("SW-Agent failed to start: SW-Agent cannot open its agent pipe; this session connects by itself once it runs", body.GetProperty("error").GetProperty("message").GetString());
        await Task.Delay(300, Ct);
        Assert.Equal(0, rig.Trigger.Runs);
    }

    [Fact]
    public async Task A_quit_by_user_file_stops_the_trigger_until_it_is_gone()
    {
        await using var rig = new ShimRig();
        rig.WriteQuitByUser();
        rig.Trigger.StartsBridge = true;
        rig.Start();
        await rig.InitializeAsync(Ct);
        await Task.Delay(400, Ct);
        Assert.Equal(0, rig.Trigger.Runs);

        // The next bridge start (by hand, or at logon) deletes the file; then the shim triggers again.
        File.Delete(rig.DataRoot.QuitByUserPath);
        await rig.AcceptAsync(Ct);
        Assert.Equal(1, rig.Trigger.Runs);
    }

    [Fact]
    public async Task A_refused_hello_is_not_retried_and_calls_get_its_reason()
    {
        await using var rig = new ShimRig().Start();
        rig.Connector.Failure = ConnectResult.Fail(ConnectFailure.Refused, "this session's shim is older than the bridge (protocol 2; the bridge speaks 3); restart the agent session");
        rig.Probe.Present = true;
        await rig.InitializeAsync(Ct);
        await Until(() => rig.Connector.Attempts == 1, "the connect");
        await Task.Delay(400, Ct);
        Assert.Equal(1, rig.Connector.Attempts);

        await rig.SendAsync("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"sw_status"}}""", Ct);
        var message = ShimRig.FailureBody(await rig.ReadAsync(Ct)).GetProperty("error").GetProperty("message").GetString();
        Assert.Contains("refused this session", message, StringComparison.Ordinal);
        Assert.Contains("restart the agent session", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_replay_answered_with_another_protocol_version_leaves_the_session_without_a_bridge()
    {
        await using var rig = new ShimRig().Start();
        rig.Probe.Present = true;
        await rig.InitializeAsync(Ct);
        var bridge = await rig.Connector.NextAsync(Ct);
        await bridge.AnswerInitializeAsync(Ct, version: "2024-11-05");
        await Until(() => rig.Session.State == ShimState.NoBridge, "no bridge");

        await rig.SendAsync("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"sw_status"}}""", Ct);
        Assert.Equal(BridgeUnavailable.ProtocolMismatch().Message, ShimRig.FailureBody(await rig.ReadAsync(Ct)).GetProperty("error").GetProperty("message").GetString());
        await Task.Delay(300, Ct);
        Assert.Equal(1, rig.Connector.Attempts);
    }

    [Fact]
    public async Task A_pipe_owned_by_someone_else_is_reported_and_tried_again_later()
    {
        await using var rig = new ShimRig().Start();
        rig.Connector.Failure = ConnectResult.Fail(ConnectFailure.NotOwned, "Access to the path is denied.");
        rig.Probe.Present = true;
        await rig.InitializeAsync(Ct);
        await Until(() => rig.Connector.Attempts == 1, "the connect");

        await rig.SendAsync("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"sw_status"}}""", Ct);
        var message = ShimRig.FailureBody(await rig.ReadAsync(Ct)).GetProperty("error").GetProperty("message").GetString();
        Assert.Contains("different elevation", message, StringComparison.Ordinal);
        Assert.Equal(1, rig.Connector.Attempts);
        rig.Connector.Failure = null;
        await rig.AcceptAsync(Ct); // after NotOwnedRetry
    }

    [Fact]
    public async Task Server_discover_is_never_relayed()
    {
        await using var rig = new ShimRig().Start();
        rig.Probe.Present = true;
        await rig.InitializeAsync(Ct);
        var bridge = await rig.AcceptAsync(Ct);
        await rig.SendAsync("""{"jsonrpc":"2.0","id":"d","method":"server/discover"}""", Ct);
        Assert.Equal(LocalServer.MethodNotFound, (await rig.ReadAsync(Ct)).GetProperty("error").GetProperty("code").GetInt32());
        await rig.SendAsync("""{"jsonrpc":"2.0","id":"p","method":"ping"}""", Ct);
        Assert.Equal("p", (await bridge.ReadAsync(Ct)).GetProperty("id").GetString()); // the next thing the bridge sees
    }

    [Fact]
    public async Task An_overlong_client_line_gets_minus_32600_and_the_connection_stays()
    {
        await using var rig = new ShimRig().Start();
        rig.Probe.Present = true;
        await rig.InitializeAsync(Ct);
        var bridge = await rig.AcceptAsync(Ct);
        await StreamText.WriteAsync(rig.Client, "{\"x\":\"" + new string('a', LocalServer.MaxLineBytes) + "\"}\n", Ct);
        var answer = await rig.ReadAsync(Ct);
        Assert.Equal(LocalServer.InvalidRequest, answer.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(JsonValueKind.Null, answer.GetProperty("id").ValueKind);
        await rig.SendAsync("""{"jsonrpc":"2.0","id":"p","method":"ping"}""", Ct);
        Assert.Equal("p", (await bridge.ReadAsync(Ct)).GetProperty("id").GetString());
    }

    [Fact]
    public async Task An_overlong_bridge_line_ends_that_connection_and_the_shim_reconnects()
    {
        await using var rig = new ShimRig().Start();
        rig.Probe.Present = true;
        await rig.InitializeAsync(Ct);
        var bridge = await rig.AcceptAsync(Ct);
        await StreamText.WriteAsync(bridge.Stream, new string('x', LocalServer.MaxLineBytes + 10) + "\n", Ct);
        var again = await rig.AcceptAsync(Ct);
        Assert.True(again.Hello.Resumed);
    }

    [Fact]
    public async Task A_call_waits_at_most_its_own_wait_while_connects_keep_failing()
    {
        // Review B2 #1: a call that waited through a failed connect used to start a fresh wait each time, without limit.
        await using var rig = new ShimRig().Start();
        rig.Connector.Failure = ConnectResult.Fail(ConnectFailure.Unavailable, "busy");
        rig.Connector.Delay = TimeSpan.FromMilliseconds(800);
        rig.Probe.Present = true;
        await rig.InitializeAsync(Ct);
        var clock = Stopwatch.StartNew();
        await rig.SendAsync("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"sw_status"}}""", Ct);
        var answer = await rig.ReadAsync(Ct);
        Assert.Equal(5, answer.GetProperty("id").GetInt32());
        Assert.True(clock.Elapsed >= rig.Timings.CallWait - TimeSpan.FromMilliseconds(50), $"answered after {clock.Elapsed}");
        Assert.True(clock.Elapsed < rig.Timings.CallWait + TimeSpan.FromSeconds(1), $"answered after {clock.Elapsed} (CallWait {rig.Timings.CallWait}); connects {rig.Connector.Attempts}");
        Assert.Equal(BridgeUnavailable.StartingTimedOut().Message, Message(answer));
        Assert.True(rig.Connector.Attempts >= 2, "the connects went on meanwhile");
    }

    [Fact]
    public async Task A_first_connection_after_a_failed_attempt_is_not_resumed()
    {
        // Review B2 #3: resumed means connected before, not tried before.
        await using var rig = new ShimRig().Start();
        rig.Connector.Failure = ConnectResult.Fail(ConnectFailure.Unavailable, "busy");
        rig.Probe.Present = true;
        await rig.InitializeAsync(Ct);
        await Until(() => rig.Connector.Attempts >= 1, "a failed attempt");
        rig.Connector.Failure = null;
        var bridge = await rig.AcceptAsync(Ct);
        Assert.Null(bridge.Hello.Resumed);
        Assert.True(rig.Connector.Attempts >= 2);
        Assert.DoesNotContain("resumed", rig.LogText, StringComparison.Ordinal);

        // After a real connection, the next one is resumed.
        bridge.Drop();
        var again = await rig.AcceptAsync(Ct);
        Assert.True(again.Hello.Resumed);
    }

    [Fact]
    public async Task A_waiting_call_is_answered_as_soon_as_quit_by_user_appears()
    {
        // Review B2 #2: a hold that appears mid-wait ends the wait, instead of costing the whole 20 s.
        await using var rig = new ShimRig(LongWait).Start();
        await Until(() => rig.Trigger.Runs == 1, "the trigger at start");
        await rig.InitializeAsync(Ct);
        await rig.SendAsync("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"sw_status"}}""", Ct);
        await Task.Delay(300, Ct);
        var clock = Stopwatch.StartNew();
        rig.WriteQuitByUser();
        var answer = await rig.ReadAsync(Ct);
        Assert.Equal(BridgeUnavailable.QuitFromTray().Message, Message(answer));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"answered {clock.Elapsed} after the hold appeared (CallWait {rig.Timings.CallWait})");
    }

    [Fact]
    public async Task A_waiting_call_is_answered_as_soon_as_the_hello_is_refused()
    {
        await using var rig = new ShimRig(LongWait).Start();
        await Until(() => rig.Trigger.Runs == 1, "the trigger at start");
        await rig.InitializeAsync(Ct);
        await rig.SendAsync("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"sw_status"}}""", Ct);
        await Task.Delay(300, Ct);
        var clock = Stopwatch.StartNew();
        rig.Connector.Failure = ConnectResult.Fail(ConnectFailure.Refused, "this session's shim is older than the bridge; restart the agent session");
        rig.Probe.Present = true;
        var answer = await rig.ReadAsync(Ct);
        Assert.Contains("refused this session", Message(answer), StringComparison.Ordinal);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"answered {clock.Elapsed} after the refusal");
    }

    [Fact]
    public async Task A_call_made_during_the_first_trigger_is_answered_as_soon_as_it_finds_the_task_missing()
    {
        using var gate = new ManualResetEventSlim(false);
        await using var rig = new ShimRig(LongWait);
        rig.Trigger.Gate = gate;
        rig.Trigger.Outcome = TriggerOutcome.Missing;
        rig.Start();
        await Until(() => rig.Trigger.Runs == 1, "the first trigger");
        await rig.InitializeAsync(Ct);
        await rig.SendAsync("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"sw_status"}}""", Ct);
        await Task.Delay(300, Ct); // waiting: the first look is still under way
        var clock = Stopwatch.StartNew();
        gate.Set();
        var answer = await rig.ReadAsync(Ct);
        Assert.Equal(BridgeUnavailable.NoStartPossible().Message, Message(answer));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"answered {clock.Elapsed} after the look");
    }

    [Fact]
    public async Task A_waiting_call_reaches_the_bridge_before_a_later_call_sent_while_connecting()
    {
        // Review B2 #4: one queue, in the client's order.
        await using var rig = new ShimRig(LongWait).Start();
        await Until(() => rig.Trigger.Runs == 1, "the trigger at start");
        await rig.InitializeAsync(Ct);
        await rig.SendAsync("""{"jsonrpc":"2.0","id":"a","method":"tools/call","params":{"name":"sw_status"}}""", Ct);
        await Task.Delay(200, Ct);
        rig.Probe.Present = true;
        var bridge = await rig.Connector.NextAsync(Ct);
        var replay = await bridge.ReadAsync(Ct);
        Assert.Equal(ShimState.Connecting, rig.Session.State);
        await rig.SendAsync("""{"jsonrpc":"2.0","id":"b","method":"tools/call","params":{"name":"sw_status"}}""", Ct);
        await Task.Delay(100, Ct);
        await bridge.SendAsync($$$"""{"jsonrpc":"2.0","id":{{{replay.GetProperty("id").GetRawText()}}},"result":{"protocolVersion":"2025-06-18"}}""", Ct);
        Assert.Equal("a", (await bridge.ReadAsync(Ct)).GetProperty("id").GetString());
        Assert.Equal("b", (await bridge.ReadAsync(Ct)).GetProperty("id").GetString());
    }

    [Fact]
    public async Task A_call_cancelled_while_it_waits_with_no_bridge_is_dropped_never_relayed()
    {
        await using var rig = new ShimRig(LongWait).Start();
        await Until(() => rig.Trigger.Runs == 1, "the trigger at start");
        await rig.InitializeAsync(Ct);
        await rig.SendAsync("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"sw_status"}}""", Ct);
        await rig.SendAsync("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":5,"reason":"the user cancelled"}}""", Ct);
        await Until(() => rig.LogText.Contains("was cancelled while it waited", StringComparison.Ordinal), "the cancellation");
        rig.Probe.Present = true;
        var bridge = await rig.AcceptAsync(Ct);
        await rig.SendAsync("""{"jsonrpc":"2.0","id":"p","method":"ping"}""", Ct);
        Assert.Equal("p", (await bridge.ReadAsync(Ct)).GetProperty("id").GetString()); // neither the call nor its cancellation
        await bridge.SendAsync("""{"jsonrpc":"2.0","id":"p","result":{}}""", Ct);
        Assert.Equal("p", (await rig.ReadAsync(Ct)).GetProperty("id").GetString()); // and the client got no answer for 5
    }

    [Fact]
    public async Task A_call_cancelled_while_connecting_is_dropped_never_relayed()
    {
        await using var rig = new ShimRig().Start();
        rig.Probe.Present = true;
        await rig.InitializeAsync(Ct);
        var bridge = await rig.Connector.NextAsync(Ct);
        var replay = await bridge.ReadAsync(Ct);
        await rig.SendAsync("""{"jsonrpc":"2.0","id":"x","method":"tools/call","params":{"name":"sw_status"}}""", Ct);
        await rig.SendAsync("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"reason":"r","requestId":"x"}}""", Ct);
        await rig.SendAsync("""{"jsonrpc":"2.0","id":"p","method":"ping"}""", Ct);
        await Task.Delay(100, Ct);
        await bridge.SendAsync($$$"""{"jsonrpc":"2.0","id":{{{replay.GetProperty("id").GetRawText()}}},"result":{"protocolVersion":"2025-06-18"}}""", Ct);
        Assert.Equal("p", (await bridge.ReadAsync(Ct)).GetProperty("id").GetString());
    }

    [Fact]
    public async Task Closing_stdin_ends_the_session_promptly_while_a_trigger_is_still_inside_the_task_scheduler()
    {
        // Review B2 #9: the COM trigger can take up to 30 s; the shim does not wait for it to exit.
        using var gate = new ManualResetEventSlim(false);
        var rig = new ShimRig();
        rig.Trigger.Gate = gate;
        rig.Start();
        await Until(() => rig.Trigger.Runs == 1, "the trigger");
        rig.Client.CloseOutput();
        Assert.Equal(ShimSession.ExitAgentClosed, await rig.Running!.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.False(gate.IsSet);
        await rig.DisposeAsync();
    }

    [Fact]
    public async Task Closing_stdin_ends_the_session_with_exit_0()
    {
        var rig = new ShimRig().Start();
        rig.Probe.Present = true;
        await rig.InitializeAsync(Ct);
        await rig.AcceptAsync(Ct);
        rig.Client.CloseOutput();
        Assert.Equal(ShimSession.ExitAgentClosed, await rig.Running!.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        await rig.DisposeAsync();
    }

    [Fact]
    public void The_pump_sleeps_until_woken_with_no_deadline_and_never_waits_forever_on_a_deadline_just_past()
    {
        var now = new DateTimeOffset(2026, 11, 19, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(Timeout.InfiniteTimeSpan, ShimSession.PumpWait(null, now));
        Assert.Equal(TimeSpan.FromSeconds(3), ShimSession.PumpWait(now + TimeSpan.FromSeconds(3), now));
        Assert.Equal(TimeSpan.Zero, ShimSession.PumpWait(now, now));
        // deadline - now is -1 ms here: Timeout.InfiniteTimeSpan's own value, which must not become an endless wait.
        Assert.Equal(TimeSpan.Zero, ShimSession.PumpWait(now - TimeSpan.FromMilliseconds(1), now));
        Assert.Equal(TimeSpan.Zero, ShimSession.PumpWait(now - TimeSpan.FromSeconds(5), now));
    }
}
