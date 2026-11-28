using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Slots;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Tray;
using SwAgent.Bridge.Worker;
using SwAgent.Core.Ipc;
using SwAgent.Tests.Shared;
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
            QueueWait = TimeSpan.FromMinutes(1), // "at once" is then far from the queue wait, however slow the machine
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

        // Another session's call: sw_modal_dialog at once, not sw_busy after the queue wait.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var (refused, isError) = await other.CallAsync("sw_query", new { code = "1" });
        Assert.True(isError);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"took {clock.Elapsed}");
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
        await Until(() => StatusJsonFile.ReadText(bridge.DataRoot.StatusJsonPath) is { } json && json.Contains("Rebuild errors occurred.", StringComparison.Ordinal), "status.json naming the dialog");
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
        await Until(() => supervisor.Snapshot().UserDialog?.Title == "System Options - General", "the user's dialog");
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
        await Until(() => notices.Contains("SW-Agent will stop its call when you answer “SOLIDWORKS” in SolidWorks"), "the notice");
        Assert.False(stopping.IsCompleted); // the box is never left answering nobody
        Assert.False(bridge.Log.Has("worker.kill"));
        Assert.False(TrayIcon.StopNowEnabled(bridge.Host.Supervisor.Snapshot(), quitting: false)); // a second Stop now would wait for the same box
        Assert.Equal("SW-Agent will stop its call when you answer “SOLIDWORKS” in SolidWorks", TrayIcon.StatusLine(bridge.Host.Supervisor.Snapshot()));
        Assert.Equal(BridgeState.Ready, bridge.Host.Supervisor.Snapshot().State);

        windows.Close(Pid);
        Assert.Null(await stopping.WaitAsync(Wait, TestContext.Current.CancellationToken));
        var (stopped, _) = await client.CallAsync("sw_change", new { id = pending["id"]!.GetValue<string>(), waitSeconds = 10 });
        Assert.Equal("cancelled", Error(stopped));
        Assert.True(bridge.Log.Has("worker.killWaitsForDialog"));
    }

    [Fact]
    public async Task Quit_with_a_held_call_sends_no_shutdown_until_the_dialog_closes_and_the_job_ends_then_the_worker_exits_unkilled()
    {
        // The real worker exits by itself a while after shutdown (WorkerHost.ShutdownJobWait), with its call or without it:
        // so does this fake, 1 s after shutdown, its job stuck as a call held by a box is (it ignores cancel). The call
        // returns 12 s after it began, once the box has been answered.
        var (windows, text) = Desktop();
        var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InlineWindow = TimeSpan.FromMilliseconds(300),
            KillEnabled = true,
            WorkerArgs = ["--fake-attached", "4242", "--fake-ignore-cancel", "--fake-shutdown-job-wait", "1000"],
            Supervisor = o => o with { StopJobWait = TimeSpan.FromSeconds(30) }, // the product's: the job ends well within it
            Windows = windows,
            DialogText = text,
        });
        await using (bridge)
        {
            var notices = new ConcurrentQueue<string>();
            bridge.Host.Notice += notices.Enqueue;
            await using var client = await bridge.ConnectAsync();
            _ = await client.CallAsync("test_sleep", new { seconds = 12 });
            windows.Dialog(Pid, "SOLIDWORKS");
            await Until(() => bridge.Host.Supervisor.Snapshot().Answer.Row == "10", "the held call");
            var supervisor = bridge.Host.Supervisor;
            var pid = supervisor.Snapshot().WorkerPid!.Value;

            var quitting = bridge.Host.StopAsync();
            Assert.Same(quitting, bridge.Host.StopAsync()); // every caller awaits the one stop (Program's end too)

            // Told at once, not after a shutdown wait: the tray, the connection and status.json name the dialog.
            await Until(() => supervisor.KillWaitsForDialog, "the stop waiting for the dialog");
            await Until(() => notices.Contains("SW-Agent will stop its call when you answer “SOLIDWORKS” in SolidWorks"), "the notice");
            var snapshot = supervisor.Snapshot();
            Assert.Equal((BridgeState.Stopping, "1", SlotConnection.ModalDialog, "SOLIDWORKS"), (snapshot.State, snapshot.Answer.Row, snapshot.Answer.Connection, snapshot.ModalDialog?.Title));
            Assert.Null(snapshot.UserDialog);
            Assert.Equal("SW-Agent will stop its call when you answer “SOLIDWORKS” in SolidWorks", TrayIcon.StatusLine(snapshot));
            Assert.False(TrayIcon.StopNowEnabled(snapshot, quitting: false));
            await Until(() => StatusJsonFile.ReadText(bridge.DataRoot.StatusJsonPath) is { } json
                && json.Contains("\"modal_dialog\"", StringComparison.Ordinal) && json.Contains("Rebuild errors occurred.", StringComparison.Ordinal), "status.json naming the dialog");
            Assert.True(bridge.Log.Has("worker.stopCancelsJob"));
            Assert.True(bridge.Log.Has("worker.shutdownWaitsForDialog"));

            // No shutdown has gone out: the worker, which would be gone 1 s after one, still runs and the box still has its call.
            await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            Assert.False(bridge.Log.Has("worker.shutdown"));
            Assert.False(ProcessGone(pid));
            Assert.False(quitting.IsCompleted);

            windows.Close(Pid); // the user answers: the call returns, then shutdown, and the worker exits by itself
            await quitting.WaitAsync(Wait, TestContext.Current.CancellationToken);
            AssertShutdownOnlyAfterTheJobEnded(bridge.Log);
            Assert.True(bridge.Log.Has("worker.exited"));
            Assert.False(bridge.Log.Has("worker.kill"));
            Assert.False(supervisor.KilledAtStop); // no quit report: nothing was killed
        }
    }

    [Fact]
    public async Task Quit_with_a_job_in_flight_cancels_first_and_a_dialog_shown_after_that_keeps_the_worker_until_it_closes()
    {
        // The finding the old stop missed: no dialog is up when the user quits (an open under way, say), so shutdown went
        // out at once, and the real worker (this fake: 1 s after shutdown) left a "missing references" box shown next
        // answering nobody. Now the stop sends cancel, and the job, stuck in its call (it ignores cancel), returns 12 s
        // after it began, once the box has been answered.
        var (windows, text) = Desktop();
        var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InlineWindow = TimeSpan.FromMilliseconds(300),
            KillEnabled = true,
            WorkerArgs = ["--fake-attached", "4242", "--fake-ignore-cancel", "--fake-shutdown-job-wait", "1000"],
            Supervisor = o => o with { StopJobWait = TimeSpan.FromSeconds(30) }, // the product's: the job ends well within it
            Windows = windows,
            DialogText = text,
        });
        await using (bridge)
        {
            var notices = new ConcurrentQueue<string>();
            bridge.Host.Notice += notices.Enqueue;
            await using var client = await bridge.ConnectAsync();
            _ = await client.CallAsync("test_sleep", new { seconds = 12 });
            var supervisor = bridge.Host.Supervisor;
            await Until(() => supervisor.Snapshot().RunningJob is not null, "the job to run");
            var pid = supervisor.Snapshot().WorkerPid!.Value;

            var quitting = bridge.Host.StopAsync();
            await Until(() => bridge.Log.Has("worker.stopCancelsJob"), "the stop to cancel the job"); // where shutdown went out before
            Assert.False(bridge.Log.Has("worker.shutdown"));
            windows.Dialog(Pid, "SOLIDWORKS"); // shown in the call after the stop began
            await Until(() => supervisor.KillWaitsForDialog, "the stop waiting for the dialog");
            await Until(() => notices.Contains("SW-Agent will stop its call when you answer “SOLIDWORKS” in SolidWorks"), "the notice");
            Assert.Equal((BridgeState.Stopping, SlotConnection.ModalDialog), (supervisor.Snapshot().State, supervisor.Snapshot().Answer.Connection));

            // The worker, which would be gone 1 s after a shutdown, still runs while the box is up.
            await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            Assert.False(bridge.Log.Has("worker.shutdown"));
            Assert.False(ProcessGone(pid));
            Assert.False(quitting.IsCompleted);

            windows.Close(Pid); // answered: the job ends, then shutdown, and the worker exits by itself, unkilled
            await quitting.WaitAsync(Wait, TestContext.Current.CancellationToken);
            AssertShutdownOnlyAfterTheJobEnded(bridge.Log);
            Assert.True(bridge.Log.Has("worker.exited"));
            Assert.False(bridge.Log.Has("worker.kill"));
            Assert.False(supervisor.KilledAtStop);
        }
    }

    // The stop's order (SPEC/02 §6): cancel, the job's end, and only then shutdown.
    private static void AssertShutdownOnlyAfterTheJobEnded(MemoryLog log)
    {
        var lines = log.Lines.ToList();
        var cancelled = lines.FindIndex(l => l.StartsWith("worker.stopCancelsJob ", StringComparison.Ordinal));
        var ended = lines.FindIndex(l => l.StartsWith("worker.stopJobEnded ", StringComparison.Ordinal));
        var shutdown = lines.FindIndex(l => l.StartsWith("worker.shutdown ", StringComparison.Ordinal));
        Assert.True(cancelled >= 0 && ended > cancelled && shutdown > ended, string.Join("\n", lines));
    }

    [Fact]
    public async Task A_dialog_that_holds_no_call_delays_neither_Stop_now_nor_the_kill_of_a_worker_that_will_not_shut_down()
    {
        var (windows, text) = Desktop();
        var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InlineWindow = TimeSpan.FromMilliseconds(300),
            KillEnabled = true,
            WorkerArgs = ["--fake-attached", "4242", "--fake-no-com-call", "--fake-ignore-shutdown"],
            Windows = windows,
            DialogText = text,
        });
        await using (bridge)
        {
            await using var client = await bridge.ConnectAsync();
            var supervisor = bridge.Host.Supervisor;
            windows.Dialog(Pid, "System Options - General"); // the user's; the job works outside COM
            await Until(() => supervisor.Snapshot().UserDialog?.Title == "System Options - General", "the user's dialog");

            var (pending, _) = await client.CallAsync("test_sleep", new { seconds = 60 });
            await Until(() => supervisor.Snapshot().RunningJob is not null, "the job to run");
            Assert.Null(await bridge.Host.StopNowAsync().WaitAsync(Wait, TestContext.Current.CancellationToken));
            var (stopped, _) = await client.CallAsync("sw_change", new { id = pending["id"]!.GetValue<string>(), waitSeconds = 10 });
            Assert.Equal("cancelled", Error(stopped));
            await Until(() => supervisor.Snapshot().State == BridgeState.Ready, "the recovered worker");

            _ = await client.CallAsync("test_sleep", new { seconds = 60 });
            await Until(() => supervisor.Snapshot().RunningJob is not null, "the second job to run");
            await bridge.Host.StopAsync().WaitAsync(Wait, TestContext.Current.CancellationToken);
            Assert.True(supervisor.KilledAtStop); // it would not shut down: killed after the shutdown wait alone
            Assert.False(bridge.Log.Has("worker.killWaitsForDialog"));
            Assert.False(bridge.Log.Has("worker.shutdownWaitsForDialog"));
            Assert.False(bridge.Log.Has("worker.killAfterDialog"));
        }
    }

    [Fact]
    public async Task A_Stop_now_left_queued_when_the_supervisor_ends_is_answered_and_one_asked_during_a_quit_at_once()
    {
        var (windows, text) = Desktop();
        var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InlineWindow = TimeSpan.FromMilliseconds(300),
            KillEnabled = true,
            WorkerArgs = ["--fake-attached", "4242"],
            Windows = windows,
            DialogText = text,
        });
        await using (bridge)
        {
            await using var client = await bridge.ConnectAsync();
            var supervisor = bridge.Host.Supervisor;
            _ = await client.CallAsync("test_sleep", new { seconds = 60 });
            windows.Dialog(Pid, "SOLIDWORKS");
            await Until(() => supervisor.Snapshot().Answer.Row == "10", "the held call");
            var job = supervisor.Snapshot().RunningJob!.Value;

            var first = supervisor.StopNowAsync(job); // waits for the dialog
            await Until(() => supervisor.KillWaitsForDialog, "the kill waiting for the dialog");
            var second = supervisor.StopNowAsync(job); // queued behind it
            var quitting = supervisor.StopAsync(); // queued behind both
            Assert.Equal("SW-Agent is shutting down", await supervisor.StopNowAsync(job).WaitAsync(Wait, TestContext.Current.CancellationToken)); // at once

            windows.Close(Pid);
            Assert.Null(await first.WaitAsync(Wait, TestContext.Current.CancellationToken));
            await quitting.WaitAsync(Wait, TestContext.Current.CancellationToken);
            Assert.Equal("SW-Agent is shutting down", await second.WaitAsync(Wait, TestContext.Current.CancellationToken)); // never left hanging
        }
    }

    private static bool ProcessGone(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return process.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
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
        // A counter 1, 2, 3, … with none missing or repeated. Not checked in arrival order: the MCP C# client
        // runs each incoming notification's handler as its own task, so under load they reach Report out of
        // order although the bridge sent them in order (the bridge's order is JobProgressTests').
        await Until(() => progress.Values.Order().SequenceEqual(Enumerable.Range(1, progress.Values.Count).Select(i => (float)i)), "progress counters 1 to n");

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
