using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Slots;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Tray;
using SwAgent.Bridge.Worker;
using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Bridge.Tests.Watchdog;

/// <summary>
/// The watchdog through a whole bridge over fake workers and a recorded desktop (SPEC/02 §5, §6, §10.6, §12): a call
/// held by a SolidWorks dialog (rows 10 and 4, sw_change's waiting-for-dialog, sw_status, status.json, the tray's one
/// notification), a dialog that holds no call (the user's), tray Stop now and every kill waiting for a dialog, the
/// connection after a deadline kill, MCP progress, and elevation in sw_not_running.
/// </summary>
public sealed class HeldCallTests
{
    private const int Pid = 4242;
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private static readonly DateTimeOffset Started = new(2026, 11, 18, 8, 0, 0, TimeSpan.Zero);

    private static Task Until(Func<bool> condition, string what) => FakeWorkers.Until(condition, Wait, what);

    private static (FakeWindows Windows, FakeDialogText Text) Desktop()
    {
        var windows = new FakeWindows();
        windows.Frame(Pid);
        var text = new FakeDialogText();
        text.Set(FakeWindows.DialogOf(Pid), "Rebuild errors occurred.");
        return (windows, text);
    }

    private static string Error(JsonObject result) => result["error"]!["code"]!.GetValue<string>();

    [Fact]
    public async Task A_call_held_by_a_dialog_is_reported_everywhere_and_finishes_when_the_dialog_is_answered()
    {
        var (windows, text) = Desktop();
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InlineWindow = TimeSpan.FromMilliseconds(300),
            WorkerArgs = ["--fake-attached", Pid.ToString(System.Globalization.CultureInfo.InvariantCulture)],
            Windows = windows,
            DialogText = text,
        });
        var notices = new ConcurrentQueue<string>();
        bridge.Host.Notice += notices.Enqueue;
        await using var agent = await bridge.ConnectAsync();
        await using var other = await bridge.ConnectAsync();
        var slot = bridge.Host.UserSlot;

        var (pending, _) = await agent.CallAsync("test_sleep", new { seconds = 6 });
        var id = pending["id"]!.GetValue<string>();
        windows.Dialog(Pid, "SOLIDWORKS"); // the call's box: SendMsgToUser2 while the STA waits in the call
        await Until(() => slot.Supervisor.Snapshot().Answer.Row == "10", "row 10");

        // Another session's call: sw_modal_dialog at once, not sw_busy after 5 s.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var (refused, isError) = await other.CallAsync("sw_query", new { code = "1" });
        Assert.True(isError);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"took {clock.Elapsed}");
        Assert.Equal("sw_modal_dialog", Error(refused));
        Assert.Equal("SOLIDWORKS", refused["error"]!["title"]!.GetValue<string>());

        // The held job's own sw_change: pending, waiting-for-dialog, with the dialog (its text read through the reader).
        await Until(() => slot.Scheduler.Running?.Stage == JobStage.WaitingForDialog, "the held stage");
        await Until(() => slot.Scheduler.Running?.HeldDialog?.Text is not null, "the dialog's text");
        var (change, _) = await agent.CallAsync("sw_change", new { id, waitSeconds = 1 });
        Assert.True(change["pending"]!.GetValue<bool>());
        Assert.Equal("waiting-for-dialog", change["stage"]!.GetValue<string>());
        Assert.Equal(("SOLIDWORKS", "Rebuild errors occurred."), (change["dialog"]!["title"]!.GetValue<string>(), change["dialog"]!["text"]!.GetValue<string>()));

        var (status, _) = await other.CallAsync("sw_status");
        Assert.Equal("modal_dialog", status["connection"]!.GetValue<string>());
        Assert.Equal("Rebuild errors occurred.", status["dialog"]!["text"]!.GetValue<string>());
        Assert.StartsWith("SolidWorks dialog waiting: “SOLIDWORKS”", status["summary"]!.GetValue<string>(), StringComparison.Ordinal);
        await Until(() => File.Exists(bridge.DataRoot.StatusJsonPath) && File.ReadAllText(bridge.DataRoot.StatusJsonPath).Contains("Rebuild errors occurred.", StringComparison.Ordinal), "status.json naming the dialog");
        Assert.Equal("SolidWorks dialog waiting: “SOLIDWORKS”", TrayIcon.StatusLine(slot.Supervisor.Snapshot()));
        Assert.True(bridge.Log.Has("job.heldByDialog"));

        windows.Close(Pid); // the user answers
        await Until(() => slot.Supervisor.Snapshot().Answer.Row == "12", "the hold to end");
        var (done, doneError) = await agent.CallAsync("sw_change", new { id, waitSeconds = 20 });
        while (done["pending"] is not null)
            (done, doneError) = await agent.CallAsync("sw_change", new { id, waitSeconds = 20 });
        Assert.False(doneError, done.ToJsonString());
        Assert.Equal("slept 6 s", done["summary"]!.GetValue<string>());
        Assert.Single(notices, n => n == "SolidWorks is showing “SOLIDWORKS”. SW-Agent's call waits for your answer."); // once per dialog
        var (after, afterError) = await other.CallAsync("sw_query", new { code = "1" });
        Assert.False(afterError, after.ToJsonString());
    }

    [Fact]
    public async Task A_dialog_that_holds_no_call_is_the_users_and_a_looping_job_is_killed_at_its_deadline_anyway()
    {
        var (windows, text) = Desktop();
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            KillEnabled = true,
            WorkerArgs = ["--fake-attached", "4242", "--fake-no-com-call", "--fake-silent-when-recovering"],
            Windows = windows,
            DialogText = text,
        });
        await using var client = await bridge.ConnectAsync();
        var supervisor = bridge.Host.Supervisor;
        windows.Dialog(Pid, "System Options - General"); // the user's Tools > Options
        await Until(() => supervisor.Snapshot().UserDialog == "System Options - General", "the user's dialog");
        var (status, _) = await client.CallAsync("sw_status");
        Assert.Equal("attached", status["connection"]!.GetValue<string>());
        Assert.Equal("System Options - General", status["userDialog"]!["title"]!.GetValue<string>());

        var (killed, isError) = await client.CallAsync("sw_query", new { code = "hang", timeoutSeconds = 1 });
        Assert.True(isError);
        Assert.Equal("timeout", Error(killed));
        Assert.True(bridge.Log.Has("job.deadlineWaitsForHeartbeat"));
        Assert.False(bridge.Log.Has("job.heldByDialog"));

        // SPEC/02 §6: unresponsive from the deadline until the new worker's recovery stage or ready.
        await Until(() => supervisor.Snapshot() is { State: BridgeState.Recovering, Answer.Connection: SlotConnection.Unresponsive }, "unresponsive while the next worker starts");
    }

    [Fact]
    public async Task Stop_now_kills_the_running_jobs_worker_which_recovers_and_the_job_ends_cancelled()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InlineWindow = TimeSpan.FromMilliseconds(300),
            KillEnabled = true,
            TestCommands = true,
            WorkerArgs = ["--fake-attached", "4242"],
        });
        await using var client = await bridge.ConnectAsync();
        Assert.Equal("no call is running", await bridge.Host.StopNowAsync());

        var (pending, _) = await client.CallAsync("test_sleep", new { seconds = 60 });
        var id = pending["id"]!.GetValue<string>();
        await Until(() => bridge.Host.Supervisor.Snapshot().RunningJob is not null, "the job to run");
        Assert.Null(await bridge.Host.StopNowAsync());
        var (stopped, isError) = await client.CallAsync("sw_change", new { id, waitSeconds = 10 });
        Assert.True(isError);
        Assert.Equal("cancelled", Error(stopped));
        Assert.Contains("stopped from the tray", stopped["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
        await Until(() => bridge.Host.Supervisor.Snapshot().State == BridgeState.Ready, "the recovered worker");
        Assert.Contains(bridge.Starts, l => l.Contains(" recovering", StringComparison.Ordinal));

#if DEBUG
        // The Debug pipe command calls the same handler.
        var (again, _) = await client.CallAsync("test_sleep", new { seconds = 60 });
        await Until(() => bridge.Host.Supervisor.Snapshot().RunningJob is not null, "the second job to run");
        Assert.True((await bridge.CommandAsync("stop-now")).GetProperty("ok").GetBoolean());
        var (second, _) = await client.CallAsync("sw_change", new { id = again["id"]!.GetValue<string>(), waitSeconds = 10 });
        Assert.Equal("cancelled", Error(second));
        await Until(() => bridge.Host.Supervisor.Snapshot().State == BridgeState.Ready, "the recovered worker");
        var none = await bridge.CommandAsync("stop-now");
        Assert.False(none.GetProperty("ok").GetBoolean());
        Assert.Contains("no call is running", none.GetProperty("error").GetString(), StringComparison.Ordinal);
#endif
    }

    [Fact]
    public async Task Stop_now_while_a_dialog_holds_the_call_waits_for_it_to_close_and_says_so()
    {
        var (windows, text) = Desktop();
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InlineWindow = TimeSpan.FromMilliseconds(300),
            KillEnabled = true,
            WorkerArgs = ["--fake-attached", "4242"],
            Windows = windows,
            DialogText = text,
        });
        var notices = new ConcurrentQueue<string>();
        bridge.Host.Notice += notices.Enqueue;
        await using var client = await bridge.ConnectAsync();
        var (pending, _) = await client.CallAsync("test_sleep", new { seconds = 60 });
        windows.Dialog(Pid, "SOLIDWORKS");
        await Until(() => bridge.Host.Supervisor.Snapshot().Answer.Row == "10", "the held call");

        var stopping = bridge.Host.StopNowAsync();
        await Until(() => bridge.Host.Supervisor.Snapshot().KillWaitsFor is not null, "the kill waiting for the dialog");
        await Task.Delay(1000, TestContext.Current.CancellationToken);
        Assert.False(stopping.IsCompleted); // the box is never left answering nobody
        Assert.Contains("SW-Agent will stop its call when you answer “SOLIDWORKS” in SolidWorks", notices);
        Assert.Equal("SW-Agent will stop its call when you answer “SOLIDWORKS” in SolidWorks", TrayIcon.StatusLine(bridge.Host.Supervisor.Snapshot()));
        Assert.Equal(BridgeState.Ready, bridge.Host.Supervisor.Snapshot().State);

        windows.Close(Pid);
        Assert.Null(await stopping.WaitAsync(Wait, TestContext.Current.CancellationToken));
        var (stopped, _) = await client.CallAsync("sw_change", new { id = pending["id"]!.GetValue<string>(), waitSeconds = 10 });
        Assert.Equal("cancelled", Error(stopped));
        Assert.True(bridge.Log.Has("worker.killWaitsForDialog"));
    }

    [Fact]
    public async Task Quit_with_a_held_call_waits_for_the_dialog_with_no_limit_then_kills()
    {
        var (windows, text) = Desktop();
        var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InlineWindow = TimeSpan.FromMilliseconds(300),
            KillEnabled = true,
            WorkerArgs = ["--fake-attached", "4242", "--fake-ignore-shutdown"],
            Windows = windows,
            DialogText = text,
        });
        await using (bridge)
        {
            await using var client = await bridge.ConnectAsync();
            _ = await client.CallAsync("test_sleep", new { seconds = 120 });
            windows.Dialog(Pid, "SOLIDWORKS");
            await Until(() => bridge.Host.Supervisor.Snapshot().Answer.Row == "10", "the held call");

            var quitting = bridge.Host.StopAsync();
            await Until(() => bridge.Host.Supervisor.KillWaitsForDialog, "the kill at Quit waiting for the dialog");
            await Task.Delay(TimeSpan.FromSeconds(6), TestContext.Current.CancellationToken); // past the shutdown wait (5 s here) + 5 s of the stop's own wait
            Assert.False(quitting.IsCompleted);

            windows.Close(Pid);
            await quitting.WaitAsync(Wait, TestContext.Current.CancellationToken);
            Assert.True(bridge.Host.Supervisor.KilledAtStop);
        }
    }

    [Fact]
    public async Task Progress_goes_to_a_call_with_a_progress_token_and_never_to_one_without()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup { WorkerArgs = ["--fake-attached", "4242"] });
        await using var client = await bridge.ConnectAsync();
        var progress = new Collector();
        var result = await client.Mcp.CallToolAsync("test_sleep", new Dictionary<string, object?> { ["seconds"] = 1 }, progress, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotEqual(true, result.IsError);
        await Until(() => progress.Messages.Contains("fake worker: running"), "the worker's progress line");
        Assert.Contains("running", progress.Messages);
        Assert.Equal(progress.Values.Order(), progress.Values); // a rising counter

        var stray = 0;
        await using (client.Mcp.RegisterNotificationHandler(ModelContextProtocol.Protocol.NotificationMethods.ProgressNotification, (_, _) =>
        {
            Interlocked.Increment(ref stray);
            return ValueTask.CompletedTask;
        }))
        {
            var (plain, isError) = await client.CallAsync("test_sleep", new { seconds = 1 });
            Assert.False(isError, plain.ToJsonString());
            await Task.Delay(200, TestContext.Current.CancellationToken);
        }
        Assert.Equal(0, stray);
    }

    [Fact]
    public async Task Sw_not_running_says_elevation_mismatch_when_every_solidworks_runs_at_another_elevation()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup { WorkerArgs = ["--fake-not-running", "--fake-instances", "777", "--fake-elevated", "777"] });
        await using var client = await bridge.ConnectAsync();
        await Until(() => bridge.Host.Supervisor.Snapshot().Instances is not null, "the instances report");
        var (answer, isError) = await client.CallAsync("sw_query", new { code = "1" });
        Assert.True(isError);
        Assert.Equal("sw_not_running", Error(answer));
        Assert.Equal("elevation-mismatch", answer["error"]!["reason"]!.GetValue<string>());
        Assert.Contains("restart SolidWorks normally", answer["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_answer_that_arrives_before_an_older_applied_one_never_reverts_it()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            WorkerArgs = ["--fake-attached", "4242", "--fake-instances", "4242,5151", "--fake-refuse-allowed-only", "--fake-answer-late", "1"],
        });
        var supervisor = bridge.Host.Supervisor;
        var pin = new InstanceRef(5151, Started);
        var sent = supervisor.SentSelectionVersion;
        var first = supervisor.ChangeSelectionAsync(new SelectionMessage([], pin)); // applied, its answer held back
        await Until(() => supervisor.SentSelectionVersion > sent, "the first selection sent");
        var second = supervisor.ChangeSelectionAsync(new SelectionMessage([], pin, [pin])); // refused at once, answered first

        var refused = await second.WaitAsync(Wait, TestContext.Current.CancellationToken);
        var applied = await first.WaitAsync(Wait, TestContext.Current.CancellationToken);
        Assert.False(refused.Applied);
        Assert.Contains("Debug builds only", refused.Reason, StringComparison.Ordinal);
        Assert.True(applied.Applied, applied.Reason);
        Assert.Equal(pin, applied.Attached);
        Assert.False(bridge.Log.Has("worker.selectionResultStray"));
    }

    private sealed class Collector : IProgress<ProgressNotificationValue>
    {
        private readonly ConcurrentQueue<(float Value, string? Message)> _seen = new();

        public IReadOnlyList<string?> Messages => [.. _seen.Select(s => s.Message)];

        public IReadOnlyList<float> Values => [.. _seen.Select(s => s.Value)];

        public void Report(ProgressNotificationValue value) => _seen.Enqueue((value.Progress, value.Message));
    }
}
