using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Protocol;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Timing;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Tests.Shared;
using Xunit;

namespace SwAgent.Bridge.Tests.Pipes;

public sealed class MonitorFlagTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch.AddDays(10);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(1999, 999, 19999, false)]
    [InlineData(2000, 1000, 20000, false)]
    [InlineData(2001, 1001, 20001, true)]
    public void Slow_work_queue_and_raw_result_are_flagged_strictly_above_their_thresholds(long slow, long queue, int raw, bool over)
    {
        var detector = new MonitorFlags(new MonitorSettings());
        var call = Row() with { SolidWorksMs = slow, QueueWaitMs = queue, SlowMember = "ForceRebuild3", SlowMemberMs = slow };
        var found = detector.OnCall(new CallObservation(call, "read", raw));
        if (!over)
        {
            Assert.Empty(found.Flags);
            Assert.Empty(found.Hints);
            return;
        }
        Assert.Equal(3, found.Flags.Count);
        Assert.Contains(found.Flags, flag => flag.Code == MonitorFlags.QueueWait);
        Assert.Contains(found.Hints, text => text.Contains("ForceRebuild3 took 2001 ms", StringComparison.Ordinal));
        Assert.Contains(found.Flags, flag => flag.Code == MonitorFlags.BigResult);
        Assert.Equal(2, found.Hints.Count);
    }

    [Fact]
    public void Reads_and_hints_are_scoped_to_effect_session_and_turn()
    {
        var flags = new MonitorFlags(new MonitorSettings());
        Assert.Empty(Check(Row()).Flags);
        Assert.Empty(Check(Row() with { Tool = "sw_status" }).Flags);
        Assert.Empty(Check(Row() with { Tool = "sw_cancel" }).Flags);
        Assert.Empty(Check(Row() with { Tool = "sw_change", Outcome = "pending" }).Flags);
        Assert.Empty(Check(Row()).Flags);
        Assert.Equal(MonitorFlags.RepeatedReads, Assert.Single(Check(Row()).Flags).Code);
        var repeated = Check(Row());
        Assert.Equal(MonitorFlags.RepeatedReads, Assert.Single(repeated.Flags).Code);
        Assert.Empty(repeated.Hints);

        foreach (var state in new[] { Row() with { Session = "B" }, Row() with { Turn = 2 } })
        {
            Assert.Empty(Check(state).Flags);
            Assert.Empty(Check(state).Flags);
            Assert.Single(Check(state).Hints);
        }
        Assert.Empty(Check(Row() with { Turn = 2, Tool = "sw_run_snippet" }, "write").Flags);
        Assert.Empty(Check(Row() with { Turn = 2 }).Flags);
        var reusedTurnNumber = Row() with { Turn = 2, SolidWorksMs = 2001 };
        Assert.Single(flags.OnCall(new CallObservation(reusedTurnNumber, null, 100, 111)).Hints);
        Assert.Empty(flags.OnCall(new CallObservation(reusedTurnNumber, null, 100, 111)).Hints);
        Assert.Single(flags.OnCall(new CallObservation(reusedTurnNumber, null, 100, 112)).Hints);

        ObservedCallFlags Check(MonitorCall call, string effect = "read") => flags.OnCall(new CallObservation(call, effect, 100));
    }

    [Theory]
    [InlineData(4, 301, false)]
    [InlineData(5, 299, false)]
    [InlineData(5, 300, false)]
    [InlineData(5, 301, true)]
    [InlineData(6, 301, true)]
    public void Many_small_steps_count_logical_calls_and_require_strictly_more_idle_time(int calls, long idle, bool expected)
    {
        var flags = new MonitorFlags(new MonitorSettings());
        for (var n = 1; n < calls; n++)
        {
            flags.OnCall(new CallObservation(Row(), null, 100));
            flags.OnCall(new CallObservation(Row() with { Tool = "sw_change" }, null, 100));
        }
        var found = flags.OnCall(new CallObservation(Row() with { TurnElapsedMs = 100 + idle, EstimatedIdleMs = idle }, null, 100));
        Assert.Equal(expected, found.Flags.Any(flag => flag.Code == MonitorFlags.ManySmallSteps));
    }

    [Fact]
    public void Only_sequential_failures_of_the_same_tool_are_retries_and_success_resets_the_run()
    {
        var flags = new MonitorFlags(new MonitorSettings());
        var initial = Row() with { Outcome = "invalid_argument" };
        Assert.Empty(Observe(initial).Flags);
        Assert.Empty(Observe(initial with { Time = initial.Time.AddSeconds(1) }).Flags);
        var retry = initial with { StartedAt = Start.AddSeconds(2), Time = Start.AddSeconds(3) };
        Assert.Empty(Observe(retry).Flags);
        var third = retry with { StartedAt = Start.AddSeconds(3), Time = Start.AddSeconds(4) };
        Assert.Equal(MonitorFlags.RetryLoop, Assert.Single(Observe(third).Flags).Code);
        Assert.Empty(Observe(third with { Outcome = "ok" }).Flags);
        Assert.Empty(Observe(third).Flags);
        Assert.Empty(Observe(third with { Tool = "sw_references" }).Flags);
        Assert.Empty(Observe(third).Flags);
        ObservedCallFlags Observe(MonitorCall call) => flags.OnCall(new CallObservation(call, null, 100));
    }

    [Fact]
    public void Polling_observes_each_job_measurement_once_and_preserves_originating_read_count()
    {
        var detector = new MonitorFlags(new MonitorSettings());
        var submit = Row() with { JobId = "job", Outcome = "pending", QueueWaitMs = 1010 };
        Assert.Equal(MonitorFlags.QueueWait, Assert.Single(Observe(submit, 100).Flags).Code);
        var poll = submit with { Tool = "sw_change", JobTool = "sw_query" };
        for (var n = 0; n < 5; n++)
            Assert.Empty(Observe(poll, 100).Flags);
        poll = poll with { Outcome = "ok", SolidWorksMs = 2010 };
        Assert.Equal(2, Observe(poll, 20_001).Flags.Count);
        Assert.Empty(Observe(poll with { SolidWorksMs = null }, 20_001).Flags);
        Assert.Empty(Observe(Row(), 100).Flags);
        Assert.Equal(MonitorFlags.RepeatedReads, Assert.Single(Observe(Row(), 100).Flags).Code);

        ObservedCallFlags Observe(MonitorCall call, int size) => detector.OnCall(new CallObservation(call, "read", size));
    }

    [Fact]
    public void Durable_child_spans_flag_their_own_worker_and_queue_measurements_without_mcp_hints()
    {
        var detector = new MonitorFlags(new MonitorSettings());
        var worker = Row() with { JobId = "parent", WorkerJobId = "act", IsWorkerObservation = true,
            Turn = null, SolidWorksMs = 2001, QueueWaitMs = 1001 };
        var act = detector.OnCall(new CallObservation(worker, "read", 30_000));
        var verify = detector.OnCall(new CallObservation(worker with { WorkerJobId = "verify" }, "read", 30_000));
        Assert.All(new[] { act, verify }, result =>
        {
            Assert.Equal(2, result.Flags.Count);
            Assert.Contains(result.Flags, flag => flag.Code == MonitorFlags.SlowSolidWorks);
            Assert.Contains(result.Flags, flag => flag.Code == MonitorFlags.QueueWait);
            Assert.Empty(result.Hints);
        });
    }

    [Fact]
    public void Confirmation_timer_and_shell_metadata_create_standalone_flags_without_a_tool_call()
    {
        using var folder = new TempFolder();
        var data = new DataRoot(folder.Path);
        var time = new FakeTimeProvider(Start);
        var observations = new BridgeObservations(time, new TimingLog(data, new MemoryLog()));
        using var watch = new MonitorFlagWatch(observations, new MonitorSettings(), data, time);
        var write = new MonitorWrite("change", "S1", "agent", "confirming", Start, "user", null);
        observations.UpdateState([], [new MonitorSlot("user", "ready", null, write)]);
        time.Advance(TimeSpan.FromMilliseconds(29_999));
        Assert.Empty(observations.Snapshot("test").Flags!);
        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Empty(observations.Snapshot("test").Flags!);
        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(MonitorFlags.WaitingOnYou, Assert.Single(observations.Snapshot("test").Flags!).Code);

        Directory.CreateDirectory(data.DirectComFlagsDir);
        var raw = Path.Combine(data.DirectComFlagsDir, "warning.json");
        File.WriteAllText(raw, JsonSerializer.Serialize(new
        {
            flag = "direct_com", time = time.GetUtcNow(), client = "codex", tool = "PowerShell", command = "secret raw command",
        }));
        time.Advance(TimeSpan.FromSeconds(2));
        time.Advance(TimeSpan.FromSeconds(2));
        var snapshot = observations.Snapshot("test");
        Assert.Equal(2, snapshot.State!.FlagCount);
        Assert.Empty(snapshot.Calls!);
        var advisory = Assert.Single(snapshot.Flags!, flag => flag.Code == MonitorFlags.DirectCom);
        Assert.Equal(("codex", "PowerShell", "warning"), (advisory.Client, advisory.Tool, advisory.SourceId));
        Assert.Null(advisory.SessionId);
        var log = File.ReadAllText(data.TimingLogPath(DateOnly.FromDateTime(Start.LocalDateTime)));
        Assert.Contains(MonitorFlags.WaitingOnYou, log, StringComparison.Ordinal);
        Assert.Contains(MonitorFlags.DirectCom, log, StringComparison.Ordinal);
        Assert.DoesNotContain("secret raw command", log, StringComparison.Ordinal);

        watch.Dispose();
        File.Copy(raw, Path.Combine(data.DirectComFlagsDir, "while-bridge-offline.json"));
        var restarted = new BridgeObservations(time, new TimingLog(data, new MemoryLog()));
        using var afterRestart = new MonitorFlagWatch(restarted, new MonitorSettings(), data, time);
        time.Advance(TimeSpan.FromSeconds(1));
        var recovered = Assert.Single(restarted.Snapshot("test").Flags!);
        Assert.Equal("while-bridge-offline", recovered.SourceId);
        Assert.Null(recovered.SessionId);
    }

    [Fact]
    public void Invalid_settings_fall_back_only_for_the_invalid_overrides()
    {
        using var folder = new TempFolder();
        var data = new DataRoot(folder.Path);
        var log = new MemoryLog();
        File.WriteAllText(data.MonitorJsonPath,
            """{"schema":1,"slowSolidWorksMs":3,"bigResultTokens":-1,"queueWaitMs":"invalid","directComEnabled":false}""");
        var settings = MonitorSettings.Read(data.MonitorJsonPath, log);
        Assert.Equal(3, settings.SlowSolidWorksMs);
        Assert.Equal(5_000, settings.BigResultTokens);
        Assert.Equal(1_000, settings.QueueWaitMs);
        Assert.False(settings.DirectComEnabled);
        Assert.Equal(2, log.Lines.Count);
        File.WriteAllText(data.MonitorJsonPath, """{"schema":2}""");
        Assert.Equal(new MonitorSettings(), MonitorSettings.Read(data.MonitorJsonPath, log));
        Assert.True(log.Has("monitor.settingsUnavailable"));
    }

    [Fact]
    public async Task A_large_cut_read_gets_one_hint_per_turn_with_its_json_and_cap_preserved()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup { InstallPackage = false });
        await using var agent = await bridge.ConnectAsync("agent-one");
        var args = new Dictionary<string, object?> { ["file"] = @"C:\Work\big.SLDPRT" };
        var first = await agent.Mcp.CallToolAsync("sw_feature_tree", args, cancellationToken: Ct);
        Assert.False(first.IsError ?? false);
        Assert.Equal(2, first.Content.Count);
        var json = Assert.IsType<TextContentBlock>(first.Content[0]).Text;
        using var result = JsonDocument.Parse(json);
        Assert.True(result.RootElement.GetProperty("truncated").GetBoolean());
        Assert.True(result.RootElement.GetProperty("rows").GetArrayLength() > 0);
        var hint = Assert.IsType<TextContentBlock>(first.Content[1]).Text;
        Assert.Contains("This result is large", hint, StringComparison.Ordinal);
        Assert.True(json.Length + hint.Length <= 20_000);

        var repeated = await agent.Mcp.CallToolAsync("sw_feature_tree", args, cancellationToken: Ct);
        Assert.Single(repeated.Content);
        var snapshot = bridge.Host.Observations.Snapshot("test");
        Assert.Equal(2, snapshot.Flags!.Count(flag => flag.Code == MonitorFlags.BigResult));
        Assert.All(snapshot.Calls!, row => Assert.Contains(MonitorFlags.BigResult, row.Flags!));
        Assert.Equal(json.Length + hint.Length, snapshot.Calls![0].ResultCharacters);
        await FakeWorkers.Until(() => StatusJsonFile.Read(bridge.DataRoot.StatusJsonPath)?["flags"]?.GetValue<int>() == 2,
            TimeSpan.FromSeconds(5), "the status file flag count");
        var timings = File.ReadAllLines(bridge.DataRoot.TimingLogPath(DateOnly.FromDateTime(DateTime.Now)));
        Assert.Equal(2, timings.Count(line => line.Contains(MonitorFlags.BigResult, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Kit_help_keeps_useful_text_and_flags_only_the_result_above_the_exact_cap()
    {
        static string Member(string name, int chars) =>
            $"<member name=\"M:SwAgent.Kit.Read.{name}\"><summary>{new string('x', chars)}</summary></member>";

        await using var baseline = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            KitXml = "<doc><members>" + Member("LengthC", 1) + "</members></doc>",
            InstallPackage = false,
        });
        await using var probe = await baseline.ConnectAsync();
        var length = Assert.IsType<TextContentBlock>(Assert.Single((await Call(probe, "LengthC")).Content)).Text.Length;
        var padding = 20_000 - length + 1;

        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            KitXml = "<doc><members>" + Member("LengthA", padding) + Member("LengthB", padding + 1) + "</members></doc>",
            InstallPackage = false,
        });
        await using var client = await bridge.ConnectAsync();
        var exact = await Call(client, "LengthA");
        Assert.False(exact.IsError ?? false);
        var exactText = Assert.IsType<TextContentBlock>(Assert.Single(exact.Content)).Text;
        Assert.Equal(20_000, exactText.Length);
        using var exactJson = JsonDocument.Parse(exactText);
        Assert.False(exactJson.RootElement.TryGetProperty("truncated", out _));

        var above = await Call(client, "LengthB");
        Assert.False(above.IsError ?? false);
        Assert.Equal(2, above.Content.Count);
        var trimmed = Assert.IsType<TextContentBlock>(above.Content[0]).Text;
        var hint = Assert.IsType<TextContentBlock>(above.Content[1]).Text;
        Assert.Contains("This result is large", hint, StringComparison.Ordinal);
        Assert.InRange(trimmed.Length + hint.Length, 1, 20_000);
        using var aboveJson = JsonDocument.Parse(trimmed);
        Assert.True(aboveJson.RootElement.GetProperty("truncated").GetBoolean());
        Assert.True(aboveJson.RootElement.GetProperty("text").GetString()!.Length > 18_000);
        Assert.EndsWith("/SwAgent.Kit.xml", aboveJson.RootElement.GetProperty("fullResultPath").GetString(), StringComparison.Ordinal);

        await using var monitor = await MonitorPipeTests.ConnectAsync(bridge);
        using var reader = new StreamReader(monitor, leaveOpen: true);
        var snapshot = await MonitorPipeTests.ReadAsync(reader);
        Assert.Collection(snapshot.Calls!,
            row => Assert.Equal((20_000, 20_000), (row.OriginalResultCharacters, row.ResultCharacters)),
            row => Assert.Equal((20_001, trimmed.Length + hint.Length), (row.OriginalResultCharacters, row.ResultCharacters)));
        Assert.Equal(MonitorFlags.BigResult, Assert.Single(snapshot.Flags!).Code);

        static async Task<CallToolResult> Call(BridgeUnderTest.Client peer, string name) =>
            await peer.Mcp.CallToolAsync("kit_help", new Dictionary<string, object?> { ["name"] = name }, cancellationToken: Ct);
    }

    [Fact]
    public async Task Concurrent_reads_record_repeated_flags_without_duplicate_hint_delivery()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup { InstallPackage = false });
        await using var agent = await bridge.ConnectAsync("concurrent");
        var args = new Dictionary<string, object?> { ["file"] = @"C:\Work\small.SLDPRT" };
        var replies = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            agent.Mcp.CallToolAsync("sw_feature_tree", args, cancellationToken: Ct).AsTask()));
        Assert.All(replies, reply => Assert.False(reply.IsError ?? false));
        Assert.Single(replies, reply => reply.Content.Count == 2);
        var snapshot = bridge.Host.Observations.Snapshot("test");
        Assert.Equal(2, snapshot.Flags!.Count(flag => flag.Code == MonitorFlags.RepeatedReads));
    }

    [Fact]
    public async Task Slow_hint_delivery_does_not_delay_another_session_or_the_monitor()
    {
        using var folder = new TempFolder();
        var observations = new BridgeObservations(TimeProvider.System, new TimingLog(new DataRoot(folder.Path), new MemoryLog()));
        var first = observations.BeginCall("first");
        var second = observations.BeginCall("second");
        var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unblock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = Task.Run(() => observations.FinishCall(first, Row() with { Session = "first" }, deliver: _ =>
        {
            preparing.SetResult();
            unblock.Task.GetAwaiter().GetResult();
            return 100;
        }), Ct);
        try
        {
            await preparing.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            await Task.Run(() => observations.FinishCall(second, Row() with { Session = "second" }), Ct)
                .WaitAsync(TimeSpan.FromSeconds(5), Ct);
            Assert.Equal("second", Assert.Single(observations.Snapshot("test").Calls!).Session);
        }
        finally
        {
            unblock.TrySetResult();
            await slow.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        }
    }

    private static MonitorCall Row() => new(Start, Start.AddSeconds(1), "S1", "agent", "sw_query", "ok", 100, 100, Turn: 1);
}
