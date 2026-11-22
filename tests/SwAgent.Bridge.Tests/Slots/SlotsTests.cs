using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Slots;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Worker;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Journal;
using SwAgent.Tests.Shared;
using Xunit;

namespace SwAgent.Bridge.Tests.Slots;

/// <summary>
/// The bridge's instance slots over fake workers (SPEC/02 §3, §4.1, §7.1, §8, §9.2, §12, §16): two slots run
/// independently, routing, exclusions, the pin and its settings, the allow list, the Debug commands, the
/// in-flight marker, recycle by memory, the sw_status additions and status.json.
/// </summary>
public sealed class SlotsTests
{
    private static readonly DateTimeOffset Started = new DateTimeOffset(2026, 11, 18, 8, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private static string Ref(int pid) => Endpoints.FormatInstance(pid, Started);

    private static Task Until(Func<bool> condition, string what) => FakeWorkers.Until(condition, Wait, what);

    [Fact]
    public async Task A_hung_query_in_one_slot_never_delays_the_others_and_its_kill_leaves_the_other_ready()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InlineWindow = TimeSpan.FromMilliseconds(300),
            KillEnabled = true,
            WorkerArgs = ["--fake-attached", "4242"],
            TestSlots = [["--fake-attached", "5005"]],
        });
        await using var client = await bridge.ConnectAsync();
        var user = bridge.Host.UserSlot;
        var test = bridge.Host.Slots.Find(SlotId.Test(1))!;

        var (hung, _) = await client.CallAsync("sw_query", new { code = "hang", slot = "test-1", timeoutSeconds = 2 });
        Assert.True(hung["pending"]!.GetValue<bool>());
        await Until(() => test.Scheduler.Running is not null, "the hung query to run in test-1");

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var (answer, isError) = await client.CallAsync("sw_query", new { code = "1" });
        Assert.False(isError, answer.ToJsonString());
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"the user slot's query took {clock.Elapsed}");

        // test-1's deadline kill and recovery leave the user slot ready all along.
        await Until(() => test.Supervisor.Snapshot().State != BridgeState.Ready, "test-1's kill");
        Assert.Equal(BridgeState.Ready, user.Supervisor.Snapshot().State);
        await Until(() => test.Supervisor.Snapshot().State == BridgeState.Ready, "test-1 to recover");
        Assert.Equal(BridgeState.Ready, user.Supervisor.Snapshot().State);
        Assert.Contains(bridge.Starts, l => l.Contains(" recovering", StringComparison.Ordinal) && l.Contains("slot=test-1", StringComparison.Ordinal));
        Assert.DoesNotContain(bridge.Starts, l => l.Contains(" recovering", StringComparison.Ordinal) && l.Contains("slot=user", StringComparison.Ordinal));
        var (after, afterError) = await client.CallAsync("sw_query", new { code = "1" });
        Assert.False(afterError, after.ToJsonString());
    }

    [Fact]
    public async Task The_slot_argument_names_a_slot_that_exists_and_is_there_only_with_test_slots()
    {
        await using (var withSlots = await BridgeUnderTest.StartAsync(new BridgeSetup { TestSlots = [[]] }))
        {
            await using var client = await withSlots.ConnectAsync();
            var (bad, isError) = await client.CallAsync("sw_query", new { code = "1", slot = "test-9" });
            Assert.True(isError);
            Assert.Equal("invalid_argument", bad["error"]!["code"]!.GetValue<string>());
            Assert.Contains("user, test-1", bad["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
            var (study, studyError) = await client.CallAsync("sw_query", new { code = "1", slot = "study" });
            Assert.True(studyError);
            Assert.Equal("invalid_argument", study["error"]!["code"]!.GetValue<string>());
            Assert.Contains("user, test-1", study["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
            var (good, goodError) = await client.CallAsync("sw_query", new { code = "1", slot = "test-1" });
            Assert.False(goodError, good.ToJsonString());
            Assert.Contains(withSlots.Log.Lines, l => l.StartsWith("job.done", StringComparison.Ordinal));
        }

        await using var plain = await BridgeUnderTest.StartAsync();
        await using var plainClient = await plain.ConnectAsync();
        var (refused, refusedError) = await plainClient.CallAsync("sw_query", new { code = "1", slot = "user" });
        Assert.True(refusedError);
        Assert.Contains("unknown argument 'slot'", refused["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_exact_reservation_is_in_the_first_worker_launch_and_survives_the_owner_detaching_and_restarting()
    {
        var studySlot = SlotId.Test(1);
        var study = new InstanceRef(5005, Started);
        var reused = study with { Start = study.Start.AddMinutes(1) };
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            WorkerArgs = ["--fake-attached", "4242", "--fake-instances", "4242,5005"],
            TestSlots = [["--fake-attached", "5005"]],
            Reservations = new Dictionary<SlotId, InstanceRef> { [studySlot] = study },
            BeforeStart = root =>
            {
                new BridgeSettings(root.SettingsJsonPath, new MemoryLog()).SetPinned(SlotId.User, study);
                new InflightMarker(root.InflightPath(SlotId.User), new MemoryLog()).Write(JobId.New(), study, Started);
            },
        });
        await Until(() => bridge.Starts.Count >= 2, "both initial selections");
        var userInitial = bridge.Starts.First(line => line.Contains("slot=user", StringComparison.Ordinal));
        var studyInitial = bridge.Starts.First(line => line.Contains("slot=test-1", StringComparison.Ordinal));
        Assert.Contains(study, ReadSelection(userInitial).Excluded);
        Assert.Null(ReadSelection(userInitial).Pinned);
        Assert.DoesNotContain(" recovering", userInitial, StringComparison.Ordinal);
        Assert.Equal([study], ReadSelection(studyInitial).AllowedOnly);
        Assert.Null(new BridgeSettings(bridge.DataRoot.SettingsJsonPath, bridge.Log).Pinned(SlotId.User));

        var owner = bridge.Host.Slots.Find(studySlot)!;
        await Until(() => owner.Supervisor.Snapshot().Attached == study, "the reserved study generation to attach");
        Assert.Contains("used by another slot", await bridge.Host.PinAsync(study), StringComparison.Ordinal);
        await owner.AllowOnlyAsync([reused]);
        await Until(() => owner.Supervisor.Snapshot().Attached is null, "the study to detach without adopting a reused PID");
        Assert.Contains(study, bridge.Host.Supervisor.Selection.Excluded);
        Assert.DoesNotContain(reused, bridge.Host.Supervisor.Selection.Excluded);

        await owner.RestartWorkerAsync();
        await Until(() => bridge.Starts.Count(line => line.Contains("slot=test-1", StringComparison.Ordinal)) >= 2,
            "the restarted study worker's selection");
        var studyRestart = bridge.Starts.Last(line => line.Contains("slot=test-1", StringComparison.Ordinal));
        Assert.Empty(ReadSelection(studyRestart).AllowedOnly!);
        Assert.Contains(study, bridge.Host.Supervisor.Selection.Excluded);
        Assert.Contains("used by another slot", await bridge.Host.PinAsync(study), StringComparison.Ordinal);
        _ = await bridge.Host.PinAsync(reused);
        Assert.Contains(bridge.Log.Lines, line => line.StartsWith("slot.pin user:", StringComparison.Ordinal) &&
            line.Contains(Endpoints.FormatInstance(reused.Pid, reused.Start), StringComparison.Ordinal));

        static SelectionMessage ReadSelection(string line)
        {
            const string marker = " selection=";
            var start = line.IndexOf(marker, StringComparison.Ordinal);
            Assert.True(start >= 0, line);
            return SelectionMessage.FromCommandLine(line[(start + marker.Length)..]);
        }
    }

    [Fact]
    public async Task Two_slots_on_one_solidworks_the_first_to_attach_keeps_it_and_the_other_moves_off()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            WorkerArgs = ["--fake-attached", "4242", "--fake-instances", "4242,4343"],
            TestSlots = [["--fake-attached", "4242", "--fake-instances", "4242,4343"]],
        });
        var slots = bridge.Host.Slots.All;

        await Until(() => bridge.Log.Has("slot.conflict"), "the conflict");
        await Until(() => slots.Select(s => s.Supervisor.Snapshot().Attached?.Pid).Distinct().Count() == 2
            && slots.All(s => s.Supervisor.Snapshot().Attached is not null), "the two slots on two instances");
        var keeper = slots.Single(s => s.Supervisor.Snapshot().Attached!.Pid == 4242);
        var other = slots.Single(s => s.Supervisor.Snapshot().Attached!.Pid == 4343);
        Assert.Equal([new InstanceRef(4242, Started)], other.Supervisor.Selection.Excluded);
        Assert.Contains(bridge.Log.Lines, l => l.StartsWith("slot.conflict", StringComparison.Ordinal) && l.Contains(other.Id + " gets it", StringComparison.Ordinal));
        Assert.DoesNotContain(keeper.Supervisor.Selection.Excluded, e => e.Pid == 4242);
    }

#if DEBUG
    [Fact]
    public async Task Pin_and_unpin_switch_the_worker_keep_the_choice_in_settings_and_answer_once_done()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            TestCommands = true,
            WorkerArgs = ["--fake-attached", "4242", "--fake-instances", "4242,4343"],
        });
        var supervisor = bridge.Host.Supervisor;

        var pinned = await bridge.CommandAsync("pin " + Ref(4343));
        Assert.True(pinned.GetProperty("ok").GetBoolean(), pinned.ToString());
        Assert.Equal(new InstanceRef(4343, Started), supervisor.Snapshot().Attached); // answered once attached to it
        Assert.Equal(new InstanceRef(4343, Started), supervisor.Snapshot().Pinned);
        Assert.Equal(new InstanceRef(4343, Started), new BridgeSettings(bridge.DataRoot.SettingsJsonPath, bridge.Log).Pinned(SlotId.User));

        // The pin outlives the worker: the next one starts with it (--selection).
        var restarted = await bridge.CommandAsync("restart-worker");
        Assert.True(restarted.GetProperty("ok").GetBoolean(), restarted.ToString());
        Assert.Equal(2, bridge.Starts.Count);
        Assert.Contains("selection=", bridge.Starts[1], StringComparison.Ordinal);
        Assert.Contains("\"pid\":4343", bridge.Starts[1], StringComparison.Ordinal);
        await Until(() => supervisor.Snapshot().Attached == new InstanceRef(4343, Started), "the new worker attached to the pinned one"); // its state follows its ready

        var unpinned = await bridge.CommandAsync("unpin");
        Assert.True(unpinned.GetProperty("ok").GetBoolean(), unpinned.ToString());
        Assert.Null(supervisor.Snapshot().Pinned);
        Assert.Null(new BridgeSettings(bridge.DataRoot.SettingsJsonPath, bridge.Log).Pinned(SlotId.User));
    }

    [Fact]
    public async Task A_refused_switch_keeps_the_old_choice_and_says_why()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            TestCommands = true,
            WorkerArgs = ["--fake-attached", "4242", "--fake-instances", "4242,4343", "--fake-refuse-switch"],
        });
        var notices = new System.Collections.Concurrent.ConcurrentQueue<string>();
        bridge.Host.Notice += notices.Enqueue;

        var answer = await bridge.CommandAsync("pin " + Ref(4343));

        Assert.False(answer.GetProperty("ok").GetBoolean());
        Assert.True(answer.GetProperty("error").GetString()!.Contains("journal entries", StringComparison.Ordinal), string.Join("\n", bridge.Log.Lines));
        Assert.Null(bridge.Host.Supervisor.Snapshot().Pinned);
        Assert.Null(bridge.Host.Supervisor.Selection.Pinned);
        Assert.Null(new BridgeSettings(bridge.DataRoot.SettingsJsonPath, bridge.Log).Pinned(SlotId.User));
        Assert.Equal(new InstanceRef(4242, Started), bridge.Host.Supervisor.Snapshot().Attached);
        Assert.Contains(notices, n => n.StartsWith("SolidWorks instance not switched", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_allow_list_limits_what_the_worker_sees_and_an_empty_allow_is_an_error()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            TestCommands = true,
            WorkerArgs = ["--fake-attached", "4242", "--fake-instances", "4242,4343"],
        });
        var supervisor = bridge.Host.Supervisor;

        var allowed = await bridge.CommandAsync("allow " + Ref(4343));
        Assert.True(allowed.GetProperty("ok").GetBoolean(), allowed.ToString());
        Assert.Equal(new InstanceRef(4343, Started), supervisor.Snapshot().Attached);
        await Until(() => supervisor.Snapshot().Instances?.List.Select(i => i.Pid).SequenceEqual([4343]) == true, "the report limited to the list");

        var none = await bridge.CommandAsync("allow-none");
        Assert.True(none.GetProperty("ok").GetBoolean(), none.ToString());
        Assert.Null(supervisor.Snapshot().Attached);
        Assert.Equal([], supervisor.Selection.AllowedOnly);

        var empty = await bridge.CommandAsync("allow");
        Assert.False(empty.GetProperty("ok").GetBoolean());
        Assert.Contains("allow-none", empty.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_pin_refused_by_sw_pid_is_an_error_and_changes_nothing()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            TestCommands = true,
            PinRefused = "--sw-pid wins over a pin",
            WorkerArgs = ["--fake-attached", "4242", "--fake-instances", "4242,4343"],
        });
        // Ready comes before the worker's state message: the attach is in only once that has been read.
        await Until(() => bridge.Host.Supervisor.Snapshot().Attached is not null, "the attach");
        var answer = await bridge.CommandAsync("pin " + Ref(4343));
        Assert.False(answer.GetProperty("ok").GetBoolean());
        Assert.Contains("--sw-pid wins", answer.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Equal(new InstanceRef(4242, Started), bridge.Host.Supervisor.Snapshot().Attached);
    }
#endif

    [Fact]
    public async Task A_pin_waits_for_its_instance_to_finish_starting_and_calls_get_sw_busy_saying_so()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            WorkerArgs = ["--fake-attached", "4242", "--fake-instances", "4242,5151", "--fake-unusable", "5151"],
        });
        await using var client = await bridge.ConnectAsync();

        Assert.Null(await bridge.Host.PinAsync(new InstanceRef(5151, Started)));
        await Until(() => bridge.Host.Supervisor.Snapshot().PinWaitingFor is not null, "the pin's wait");

        var (busy, isError) = await client.CallAsync("sw_query", new { code = "1" });
        Assert.True(isError);
        Assert.Equal("sw_busy", busy["error"]!["code"]!.GetValue<string>());
        Assert.Contains("waiting for the pinned SolidWorks (PID 5151) to finish starting", busy["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);

        var (status, _) = await client.CallAsync("sw_status");
        Assert.True(status["pinned"]!.GetValue<bool>());
        Assert.Equal(5151, status["waitingFor"]!["pid"]!.GetValue<int>());
        Assert.Equal("still starting", status["waitingFor"]!["reason"]!.GetValue<string>());
        Assert.Equal("no_solidworks", status["connection"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_pinned_process_that_exits_clears_the_pin_once_and_the_worker_ranks_again()
    {
        var gone = 0;
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            WorkerArgs = ["--fake-attached", "4242", "--fake-instances", "4242,4343", "--fake-instances-every", "200"],
            IsRunning = (pid, _) => !(pid == 4343 && Volatile.Read(ref gone) == 1),
        });
        var notices = new System.Collections.Concurrent.ConcurrentQueue<string>();
        bridge.Host.Notice += notices.Enqueue;
        Assert.Null(await bridge.Host.PinAsync(new InstanceRef(4343, Started)));
        await Until(() => bridge.Host.Supervisor.Snapshot().Attached?.Pid == 4343, "the switch to the pinned one");

        Volatile.Write(ref gone, 1);

        await Until(() => bridge.Host.Supervisor.Selection.Pinned is null, "the pin cleared");
        Assert.Null(new BridgeSettings(bridge.DataRoot.SettingsJsonPath, bridge.Log).Pinned(SlotId.User));
        await Until(() => notices.Contains("Pinned SolidWorks closed; back to Automatic"), "the notice");
        await Task.Delay(500, TestContext.Current.CancellationToken);
        Assert.Single(notices, n => n.StartsWith("Pinned SolidWorks closed", StringComparison.Ordinal)); // once
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_pin_read_at_start_goes_to_the_first_worker_or_is_dropped_when_its_process_is_gone(bool running)
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            WorkerArgs = ["--fake-instances", "4242,4343"],
            IsRunning = (pid, _) => pid != 4343 || running,
            BeforeStart = root => new BridgeSettings(root.SettingsJsonPath, new MemoryLog()).SetPinned(SlotId.User, new InstanceRef(4343, Started)),
        });

        var first = Assert.Single(bridge.Starts);
        if (running)
        {
            Assert.Contains("selection=", first, StringComparison.Ordinal);
            await Until(() => bridge.Host.Supervisor.Snapshot().Attached?.Pid == 4343, "the attach to the pinned one");
        }
        else
        {
            Assert.DoesNotContain("selection=", first, StringComparison.Ordinal);
            Assert.True(bridge.Log.Has("slot.pinDropped"));
            Assert.Null(new BridgeSettings(bridge.DataRoot.SettingsJsonPath, bridge.Log).Pinned(SlotId.User));
        }
    }

    [Fact]
    public async Task The_in_flight_marker_is_written_while_a_job_runs_attached_and_deleted_with_its_result()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup { InlineWindow = TimeSpan.FromMilliseconds(200), WorkerArgs = ["--fake-attached", "4242"] });
        await using var client = await bridge.ConnectAsync();
        var marker = bridge.DataRoot.InflightPath(SlotId.User);
        await Until(() => bridge.Host.Supervisor.Snapshot().Attached is not null, "the attach after ready"); // a marker is written only while attached

        var (pending, submitError) = await client.CallAsync("sw_query", new { code = "holdoff" });
        Assert.False(submitError, pending.ToJsonString());
        Assert.True(JobId.TryParse(pending["id"]?.GetValue<string>(), out var job));
        string? generation = null;
        // The fake reports its hold only after receiving the Run whose marker the bridge writes first.
        await Until(() =>
        {
            var running = bridge.Host.Supervisor.Snapshot();
            if (running.RunningJob != job || running.HoldOffDeadline is null)
                return false;
            generation = running.WorkerGeneration;
            return generation is not null;
        }, "the worker receiving the marked run");

        bool released;
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(marker));
            Assert.Equal(job.Value, json.RootElement.GetProperty("jobId").GetString());
            Assert.Equal(4242, json.RootElement.GetProperty("swPid").GetInt32());
        }
        finally
        {
            released = await bridge.Host.Supervisor.ReleaseInputAsync(job, generation!);
        }
        Assert.True(released);

        var (final, resultError) = await client.CallAsync("sw_change", new { id = job.Value, waitSeconds = 5 });
        for (var retry = 0; retry < 5 && final["pending"] is not null; retry++)
            (final, resultError) = await client.CallAsync("sw_change", new { id = job.Value, waitSeconds = 5 });
        Assert.False(resultError, final.ToJsonString());
        Assert.Null(final["pending"]);
        Assert.Equal("job continued after release", final["value"]?.GetValue<string>());
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task A_marker_left_by_a_bridge_that_died_starts_the_first_worker_recovering_for_that_solidworks()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            WorkerArgs = ["--fake-attached", "4242"],
            IsRunning = (pid, start) => pid == 4242 && start == Started,
            BeforeStart = root => new InflightMarker(root.InflightPath(SlotId.User), new MemoryLog()).Write(JobId.New(), new InstanceRef(4242, Started), Started),
        });

        var first = Assert.Single(bridge.Starts);
        Assert.Contains(" recovering", first, StringComparison.Ordinal);
        Assert.Contains(" instance=" + Ref(4242), first, StringComparison.Ordinal);
        Assert.False(File.Exists(bridge.DataRoot.InflightPath(SlotId.User)));
    }

    [Fact]
    public async Task Phase_as_journal_is_merged_before_the_first_worker_starts()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            BeforeStart = root => new JournalStore(root.LegacyJournalPath).Save(JournalDocument.Empty.WithEntry(42, Started, new DocumentVisibleEntry("a", Started, 1, true))),
        });
        Assert.True(bridge.Log.Has("journal.migrated"));
        Assert.Equal(["a"], new JournalStore(bridge.DataRoot.JournalPath(SlotId.User)).Load()!.EntriesFor(42, Started).Select(e => e.Id));
        var migrated = bridge.Log.Lines.ToList().FindIndex(l => l.StartsWith("journal.migrated", StringComparison.Ordinal));
        var started = bridge.Log.Lines.ToList().FindIndex(l => l.StartsWith("worker.started", StringComparison.Ordinal));
        Assert.True(migrated < started, "the merge comes before the worker");
    }

    [Fact]
    public async Task An_idle_worker_past_its_memory_threshold_is_recycled_without_counting_as_a_failure()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            WorkerArgs = ["--fake-attached", "4242", "--fake-private-bytes", "5000", "--fake-private-bytes-first-only"],
            BeforeStart = root => File.WriteAllText(root.SettingsJsonPath, """{"worker": {"recycle": {"privateBytes": 1000}}}"""),
            Supervisor = o => o with { StableUptime = TimeSpan.FromSeconds(1.5) },
        });

        // Not within StableUptime of its ready: its status says 5000 bytes every 200 ms, and it is left alone that long.
        await Task.Delay(700, TestContext.Current.CancellationToken);
        Assert.Single(bridge.Starts);

        await Until(() => bridge.Starts.Count == 2 && bridge.Host.Supervisor.Snapshot().State == BridgeState.Ready, "the recycled worker");
        Assert.Contains(bridge.Log.Lines, l => l.StartsWith("worker.recycle ", StringComparison.Ordinal) && l.Contains("MB private", StringComparison.Ordinal));
        Assert.DoesNotContain(" recovering", bridge.Starts[1], StringComparison.Ordinal);
        await Task.Delay(800, TestContext.Current.CancellationToken);
        Assert.Equal(2, bridge.Starts.Count); // the new worker is lean: no second recycle
        Assert.Null(bridge.Host.Supervisor.Snapshot().Problem);
    }

    [Fact]
    public async Task A_worker_still_past_its_threshold_after_a_recycle_is_recycled_no_more_and_it_is_logged()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            WorkerArgs = ["--fake-attached", "4242", "--fake-private-bytes", "5000"], // every worker starts above it
            BeforeStart = root => File.WriteAllText(root.SettingsJsonPath, """{"worker": {"recycle": {"privateBytes": 1000}}}"""),
            Supervisor = o => o with { StableUptime = TimeSpan.FromMilliseconds(300) },
        });

        await Until(() => bridge.Log.Has("worker.recycleGaveUp"), "the recycle given up");
        await Task.Delay(1500, TestContext.Current.CancellationToken);
        Assert.Equal(2, bridge.Starts.Count); // one recycle, then none
        Assert.Single(bridge.Log.Lines, l => l.StartsWith("worker.recycleGaveUp ", StringComparison.Ordinal)); // said once
        Assert.Equal(BridgeState.Ready, bridge.Host.Supervisor.Snapshot().State);
    }

    [Fact]
    public async Task After_a_deadline_kill_the_in_flight_marker_is_deleted_at_the_next_workers_ready()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InlineWindow = TimeSpan.FromMilliseconds(300),
            KillEnabled = true,
            WorkerArgs = ["--fake-attached", "4242"],
        });
        await using var client = await bridge.ConnectAsync();
        var supervisor = bridge.Host.Supervisor;
        var marker = bridge.DataRoot.InflightPath(SlotId.User);
        await Until(() => supervisor.Snapshot().Attached is not null, "the attach after ready"); // a marker is written only while attached

        var (hung, _) = await client.CallAsync("sw_query", new { code = "hang", timeoutSeconds = 2 });
        Assert.True(hung["pending"]!.GetValue<bool>());
        Assert.True(File.Exists(marker)); // written before the run went out
        await Until(() => supervisor.Snapshot().State != BridgeState.Ready, "the deadline kill");

        // The killed worker sent no result: the marker goes when its successor is ready (SPEC/02 §4.1).
        await Until(() => supervisor.Snapshot().State == BridgeState.Ready, "the recovering worker's ready");
        Assert.False(File.Exists(marker));
        Assert.Contains(bridge.Starts, l => l.Contains(" recovering", StringComparison.Ordinal));
        Assert.False(bridge.Log.Has("inflight.notDeleted"));
    }

    [Fact]
    public async Task Exclusions_from_slots_reporting_at_once_are_applied_in_order()
    {
        // SPEC/02 §3.3: two slots' state messages arrive on their own threads. Each list is applied to its slot under the
        // lock that computes it, so no slot is left with an older list than the newest (which nothing would correct).
        using var temp = new TempFolder();
        var log = new MemoryLog();
        var root = new DataRoot(temp.Path);
        InstanceSlot Slot(SlotId id) => new(new SlotConfig(id, FakeWorkers.Options(false) with { Launch = FakeWorkers.Options(false).Launch with { Slot = id } }),
            root, null, log, TimeProvider.System, new SwAgent.Bridge.Tools.ResultCut(Path.Combine(temp.Path, "results"), null), null,
            new SwAgent.Bridge.Jobs.SchedulerOptions(TimeSpan.FromSeconds(5), TimeSpan.FromHours(1), TimeSpan.FromMilliseconds(50)), null, (_, _) => true);
        await using var slots = new BridgeSlots([Slot(SlotId.User), Slot(SlotId.Test(1))], log);
        StateMessage On(int pid) => new(ConnectionState.Attached, pid, Started, "34.0.0");
        int[] pids = [4242, 4343, 5005];

        for (var round = 0; round < 20; round++)
        {
            using var go = new Barrier(2);
            Task Report(SlotId id, int offset, int last) => Task.Run(() =>
            {
                go.SignalAndWait(TestContext.Current.CancellationToken);
                for (var i = 0; i < 200; i++)
                    slots.OnState(id, i % 7 == 0 ? new StateMessage(ConnectionState.NoSolidWorks) : On(pids[(i + offset) % pids.Length]));
                slots.OnState(id, On(last));
            }, TestContext.Current.CancellationToken);
            await Task.WhenAll(Report(SlotId.User, 0, 4242), Report(SlotId.Test(1), 1, 5005));

            Assert.Equal([new InstanceRef(5005, Started)], slots.User.Excluded);
            Assert.Equal([new InstanceRef(4242, Started)], slots.Find(SlotId.Test(1))!.Excluded);
        }
    }

    [Fact]
    public async Task Sw_status_reports_the_sessions_the_pin_and_with_full_detail_the_instances()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup { WorkerArgs = ["--fake-attached", "4242", "--fake-instances", "4242,4343"] });
        await using var client = await bridge.ConnectAsync();
        await using var second = await bridge.ConnectAsync();
        await Until(() => bridge.Host.Supervisor.Snapshot().Instances is not null, "the instances report");

        var (status, _) = await client.CallAsync("sw_status");
        Assert.Equal(2, status["sessions"]!.GetValue<int>());
        Assert.False(status["pinned"]!.GetValue<bool>());
        Assert.Equal("attached", status["connection"]!.GetValue<string>());
        Assert.False(status["elevation"]!["bridge"]!.GetValue<bool>());
        Assert.Null(status["instances"]);

        var (full, _) = await client.CallAsync("sw_status", new { detail = "full" });
        Assert.Equal([4242, 4343], full["instances"]!.AsArray().Select(i => i!["pid"]!.GetValue<int>()));
    }

    [Fact]
    public async Task Test_job_runs_as_a_queued_test_kind_job()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup { TestJobs = true });
        await using var client = await bridge.ConnectAsync();
        var (answer, isError) = await client.CallAsync("test_job", new { what = "messageBox", args = new { text = "hi" } });
        Assert.False(isError, answer.ToJsonString());
        Assert.Contains(bridge.Log.Lines, l => l.StartsWith("job.queued", StringComparison.Ordinal) && l.Contains("test_job", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Status_json_follows_a_call_and_the_sessions_and_says_stopped_after_quit()
    {
        var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup { WorkerArgs = ["--fake-attached", "4242"] });
        var path = bridge.DataRoot.StatusJsonPath;
        try
        {
            await using (var client = await bridge.ConnectAsync())
            {
                await client.CallAsync("sw_status");
                await Until(() => Read(path) is { } json && json["lastCallAt"] is not null && json["sessions"]!["agent"]!.GetValue<int>() == 1, "status.json after the call");
                var json = Read(path)!;
                Assert.Equal("ready", json["solidWorks"]!["state"]!.GetValue<string>());
                Assert.Equal(4242, json["solidWorks"]!["pid"]!.GetValue<int>());
                Assert.Equal(Environment.ProcessId, json["bridge"]!["pid"]!.GetValue<int>());
            }
            await Until(() => Read(path)?["sessions"]!["agent"]!.GetValue<int>() == 0, "the session's close in status.json");
        }
        finally
        {
            await bridge.Host.StopAsync();
        }
        Assert.Equal("stopped", Read(path)!["solidWorks"]!["state"]!.GetValue<string>());
        await bridge.DisposeAsync();
    }

    private static JsonNode? Read(string path) => StatusJsonFile.Read(path);
}
