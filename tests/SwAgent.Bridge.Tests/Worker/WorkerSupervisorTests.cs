using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Slots;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Watchdog;
using SwAgent.Bridge.Worker;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Bridge.Tests.Worker;

/// <summary>The worker lifecycle (SPEC/01 §5.1, §5.4) with real fake-worker processes.</summary>
public sealed class WorkerSupervisorTests : IAsyncDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private static readonly DateTimeOffset Started = new(2026, 11, 18, 8, 0, 0, TimeSpan.Zero);
    private readonly TempFolder _temp = new();
    private readonly MemoryLog _log = new();
    private readonly WorkerJob _job = new();
    private WorkerSupervisor? _supervisor;
    private JobScheduler? _scheduler;

    private string StartsFile => Path.Combine(_temp.Path, "starts.txt");

    private int Starts => StartLines.Length;

    /// <summary>Whether each start so far was told it is recovering (<c>--recovering</c>), in order.</summary>
    private IReadOnlyList<bool> RecoveringStarts => [.. StartLines.Select(l => l.Contains(" recovering", StringComparison.Ordinal))];

    /// <summary>
    /// The fake workers' starts so far: whole lines of the starts file. A fake worker may be appending
    /// at that moment, so the file is read with sharing (a line counts once its newline is written),
    /// and a sharing violation while one creates it is retried.
    /// </summary>
    private string[] StartLines
    {
        get
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    using var stream = new FileStream(StartsFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream);
                    var text = reader.ReadToEnd();
                    return text[..(text.LastIndexOf('\n') + 1)].Split('\n', StringSplitOptions.RemoveEmptyEntries);
                }
                catch (FileNotFoundException)
                {
                    return [];
                }
                catch (IOException) when (attempt < 100)
                {
                    Thread.Sleep(20);
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _scheduler?.Dispose();
        if (_supervisor is not null)
            await _supervisor.DisposeAsync();
        _job.Dispose();
        _temp.Dispose();
    }

    /// <summary>A supervisor as the product has it: the kill on (<see cref="KillGate.Spike1Settled"/>).</summary>
    private WorkerSupervisor Start(params string[] args) => Start(FakeWorkers.Options(KillGate.Spike1Settled, ["--fake-starts", StartsFile, .. args]));

    /// <summary>A supervisor with the kill switched off (the mode the bridge ran in before the gate opened).</summary>
    private WorkerSupervisor StartKillOff(params string[] args) => Start(FakeWorkers.Options(false, ["--fake-starts", StartsFile, .. args]));

    private WorkerSupervisor Start(SupervisorOptions options, TimeProvider? time = null)
    {
        _supervisor = new WorkerSupervisor(options, _job, _log, time ?? TimeProvider.System);
        // Queued calls wait as long as the tests do: behind a recycle on a busy machine, 5 s ran out (sw_busy) before the new worker attached.
        _scheduler = new JobScheduler(_supervisor, _log, null, new ResultCut(Path.Combine(_temp.Path, "results"), null), TimeProvider.System,
            new SchedulerOptions(Wait, TimeSpan.FromHours(1), TimeSpan.FromMilliseconds(50)));
        _supervisor.Start();
        return _supervisor;
    }

    private Job Submit(string tool, JobKind kind, string payload, JobDeadlines? deadlines = null, TrayStopMode stopMode = TrayStopMode.Legacy) =>
        _scheduler!.Submit(new JobRequest("s1", tool, kind, JsonDocument.Parse(payload).RootElement.Clone(), CallerInfo.Windows,
            deadlines ?? new JobDeadlines(30_000, 600_000), JobResultReader.Client, StopMode: stopMode));

    private static async Task<Job> Done(Job job)
    {
        await FakeWorkers.Until(() => job.IsDone, Wait, $"job {job.Request.Tool} to finish");
        return job;
    }

    private Task Ready() => FakeWorkers.Until(() => _supervisor!.Snapshot().State == BridgeState.Ready, Wait, "the worker to be ready");

    [Fact]
    public async Task Input_release_is_scoped_to_the_displayed_job_and_leaves_it_running()
    {
        var supervisor = Start("--fake-attached", "4242");
        await Ready();
        var previous = await Done(Submit("sw_query", JobKind.Query, """{"code":"1"}"""));
        var job = Submit("sw_query", JobKind.Query, """{"code":"holdoff"}""");
        await FakeWorkers.Until(() => supervisor.Snapshot().HoldOffDeadline is not null, Wait, "the input hold-off");
        var generation = supervisor.Snapshot().WorkerGeneration!;
        Assert.False(await supervisor.ReleaseInputAsync(previous.Id, generation));
        Assert.False(await supervisor.ReleaseInputAsync(job.Id, "another generation"));
        Assert.False(job.IsDone);

        Assert.True(await supervisor.ReleaseInputAsync(job.Id, generation));
        var result = (await Done(job)).Result!;
        Assert.True(result.Ok, result.ToJsonString());
        Assert.Equal("job continued after release", result.ToJson()["value"]!.GetValue<string>());
        Assert.Null(supervisor.Snapshot().HoldOffDeadline);
        Assert.False(await supervisor.ReleaseInputAsync(job.Id, generation));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Worker_death_clears_the_input_hold_and_the_old_notification_cannot_release_the_successor(bool followBridgeClock)
    {
        var supervisor = followBridgeClock
            ? Start("--fake-attached", "4242", "--fake-job-clock")
            : Start("--fake-attached", "4242");
        var deadlines = new JobDeadlines(30_000, 600_000) { FollowBridgeClock = followBridgeClock };
        await Ready();
        var job = Submit("sw_query", JobKind.Query, """{"code":"holdoff"}""", deadlines);
        await FakeWorkers.Until(() => supervisor.Snapshot().HoldOffDeadline is not null, Wait, "the input hold-off");
        var original = supervisor.Snapshot();
        var generation = original.WorkerGeneration!;
        using (var worker = Process.GetProcessById(original.WorkerPid!.Value))
            worker.Kill();

        Assert.False((await Done(job)).Result!.Ok);
        await FakeWorkers.Until(() => supervisor.Snapshot() is { State: BridgeState.Ready, WorkerGeneration: { } id } &&
            id != generation, Wait, "the replacement worker");
        Assert.Null(supervisor.Snapshot().HoldOffDeadline);
        Assert.False(await supervisor.ReleaseInputAsync(job.Id, generation));

        var successor = Submit("sw_query", JobKind.Query, """{"code":"holdoff"}""", deadlines);
        await FakeWorkers.Until(() => supervisor.Snapshot().HoldOffDeadline is not null, Wait, "the replacement hold-off");
        var replacementGeneration = supervisor.Snapshot().WorkerGeneration!;
        Assert.False(await supervisor.ReleaseInputAsync(job.Id, generation));
        Assert.False(await supervisor.ReleaseInputAsync(successor.Id, generation));
        Assert.True(await supervisor.ReleaseInputAsync(successor.Id, replacementGeneration));
        Assert.True((await Done(successor)).Result!.Ok);
    }

    [Fact]
    public async Task The_clock_is_sent_after_run_and_late_dialog_grace_reaches_the_held_worker()
    {
        var clock = AheadClock();
        var supervisor = Start(FakeWorkers.Options(true, "--fake-starts", StartsFile, "--fake-attached", "4242", "--fake-job-clock"), clock);
        var snapshots = new ConcurrentQueue<string>();
        supervisor.ProgressReceived += message =>
        {
            if (message.Line.StartsWith("fake clock ", StringComparison.Ordinal))
                snapshots.Enqueue(message.Line);
        };
        await Ready();
        var job = Submit("sw_query", JobKind.Query, """{"code":"holdoff"}""",
            new JobDeadlines(60_000, 600_000) { FollowBridgeClock = true });
        await FakeWorkers.Until(() => snapshots.TryPeek(out _) && supervisor.Snapshot().HoldOffDeadline is not null,
            Wait, "the first clock frame received after run");
        Assert.StartsWith("fake clock running 1 ", snapshots.First(), StringComparison.Ordinal);

        supervisor.OnWatchdog(new WatchdogReport(Box(clock), false, clock.GetUtcNow(), 4242));
        await FakeWorkers.Until(() => supervisor.HoldOf(job.Id).Held, Wait, "the held call");
        supervisor.DeadlinePassed(job.Id, "the call ran past its deadline");
        await FakeWorkers.Until(() => _log.Has("worker.killWaitsForDialog") &&
            snapshots.Any(line => line.StartsWith("fake clock paused ", StringComparison.Ordinal) &&
                                  line.EndsWith(" 30.000", StringComparison.Ordinal)), Wait, "the transmitted late pause");
        Assert.Equal(Job.HoldGrace, supervisor.Snapshot().HoldOffPausedRemaining);

        supervisor.OnWatchdog(new WatchdogReport(null, false, clock.GetUtcNow(), 4242));
        await FakeWorkers.Until(() => snapshots.Any(line => line.StartsWith("fake clock running ", StringComparison.Ordinal) &&
                                                           line.EndsWith(" 30.000", StringComparison.Ordinal)), Wait, "the transmitted grace");
        var resumed = supervisor.Snapshot();
        Assert.Equal(clock.GetUtcNow() + Job.HoldGrace, resumed.HoldOffDeadline);
        Assert.Null(resumed.HoldOffPausedRemaining);
        Assert.True(await supervisor.ReleaseInputAsync(job.Id, resumed.WorkerGeneration!));
        Assert.True((await Done(job)).Result!.Ok);
    }

    [Fact]
    public async Task Kill_disabled_deadline_does_not_renew_a_workers_hold_if_it_ignores_cancel()
    {
        var supervisor = StartKillOff("--fake-attached", "4242", "--fake-job-clock", "--fake-ignore-cancel");
        var firstClock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        supervisor.ProgressReceived += message =>
        {
            if (message.Line.StartsWith("fake clock running 1 ", StringComparison.Ordinal))
                firstClock.TrySetResult();
        };
        await Ready();
        var job = Submit("sw_query", JobKind.Query, """{"code":"holdoff"}""",
            new JobDeadlines(60_000, 600_000) { FollowBridgeClock = true });
        await firstClock.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
        var generation = supervisor.Snapshot().WorkerGeneration;
        supervisor.DeadlinePassed(job.Id, "the call ran past its deadline");

        var result = (await Done(job)).Result!;
        Assert.Equal("job continued after lease loss", result.ToJson()["value"]!.GetValue<string>());
        Assert.Null(supervisor.Snapshot().HoldOffDeadline);
        Assert.Equal(generation, supervisor.Snapshot().WorkerGeneration);
    }

    [Fact]
    public async Task A_cancel_between_the_queue_and_the_worker_still_reaches_the_job()
    {
        Start("--fake-attached", "4242");
        await Ready();
        // The job has left the queue and the port does not hold it yet: there is nothing in flight to cancel.
        _scheduler!.BeforeDispatch = job =>
        {
            Assert.True(_scheduler.Cancel(job.Id, "s1").Ok);
            return null;
        };
        var job = Submit("sw_query", JobKind.Query, """{"code":"holdoff"}""");
        Assert.Equal(ErrorCode.Cancelled, (await Done(job)).Result!.Error);
    }

    [Fact]
    public async Task A_legacy_worker_receives_no_clock_opt_in_or_control_frame()
    {
        var supervisor = Start("--fake-attached", "4242");
        await Ready();
        var job = Submit("sw_query", JobKind.Query, """{"code":"holdoff"}""",
            new JobDeadlines(60_000, 600_000) { FollowBridgeClock = true });
        await FakeWorkers.Until(() => supervisor.Snapshot().HoldOffDeadline is not null, Wait, "legacy input hold-off");
        Assert.True(await supervisor.ReleaseInputAsync(job.Id, supervisor.Snapshot().WorkerGeneration!));
        var result = (await Done(job)).Result!;
        Assert.Equal("job continued after release", result.ToJson()["value"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_job_deadline_replaces_the_worker_and_clears_its_input_hold()
    {
        var supervisor = Start("--fake-attached", "4242");
        await Ready();
        var job = Submit("sw_query", JobKind.Query, """{"code":"holdoff"}""");
        await FakeWorkers.Until(() => supervisor.Snapshot().HoldOffDeadline is not null, Wait, "the input hold-off");
        var generation = supervisor.Snapshot().WorkerGeneration!;

        supervisor.DeadlinePassed(job.Id, "the call ran past its deadline");

        Assert.Equal(ErrorCode.Timeout, (await Done(job)).Result!.Error);
        await FakeWorkers.Until(() => supervisor.Snapshot() is { State: BridgeState.Ready, WorkerGeneration: { } id } &&
            id != generation, Wait, "the replacement worker");
        Assert.Null(supervisor.Snapshot().HoldOffDeadline);
        Assert.False(await supervisor.ReleaseInputAsync(job.Id, generation));
        Assert.True(_log.Has("worker.deadlineKill"));
    }

    [Fact]
    public async Task A_ready_worker_runs_jobs_and_reports_its_kit_version()
    {
        var supervisor = Start("--fake-attached", "4242");
        await Ready();
        var snapshot = supervisor.Snapshot();
        Assert.Equal("0.1.0", snapshot.KitVersion);
        await FakeWorkers.Until(() => supervisor.Snapshot().Status is not null, Wait, "the status");
        Assert.Equal(4242, supervisor.Snapshot().Connection!.SwPid);

        var job = await Done(Submit("sw_feature_tree", JobKind.Tool, """{"file":"C:\\a.sldprt"}"""));
        Assert.True(job.Result!.Ok, job.Result.ToJsonString());
        Assert.Equal(3, job.Result.ToJson()["rows"]!.AsArray().Count);

        // A selection change gets the worker's selectionResult (SPEC/02 §4.1), read and logged, not unexpected.
        var result = await supervisor.ChangeSelectionAsync(new SelectionMessage([], new InstanceRef(4242, Started))).WaitAsync(Wait, TestContext.Current.CancellationToken);
        Assert.Equal(new SelectionOutcome(true, Attached: new InstanceRef(4242, Started)), result);
        Assert.True(_log.Has("worker.selectionResult"));
        Assert.False(_log.Has("worker.unexpectedMessage"));
        Assert.False(_log.Has("worker.selectionResultStray"));
        Assert.False(supervisor.Snapshot().SelectionPending);
    }

    [Fact]
    public async Task An_answer_nobody_asked_for_is_logged_and_ignored_and_never_taken_for_the_real_one()
    {
        // The review's repro: an extra applied answer read while a refused switch is on its way. Paired by order, it was
        // taken for the switch's answer; paired by seq, it is a stray.
        var supervisor = Start("--fake-attached", "4242", "--fake-instances", "4242,4343", "--fake-refuse-switch", "--fake-stray-selection-results");
        await Ready();

        var result = await supervisor.ChangeSelectionAsync(new SelectionMessage([], new InstanceRef(4343, Started))).WaitAsync(Wait, TestContext.Current.CancellationToken);

        Assert.False(result.Applied);
        Assert.Contains("journal entries", result.Reason, StringComparison.Ordinal);
        Assert.Contains(_log.Lines, l => l.StartsWith("worker.selectionResultStray seq 0:", StringComparison.Ordinal));
        Assert.Equal(new InstanceRef(4242, Started), supervisor.Snapshot().Attached);
    }

    [Fact]
    public async Task A_missing_answer_is_made_good_by_the_next_and_shifts_nothing()
    {
        var supervisor = Start("--fake-attached", "4242", "--fake-instances", "4242,4343", "--fake-skip-selection-result", "1");
        await Ready();

        var first = supervisor.ChangeSelectionAsync(new SelectionMessage([], new InstanceRef(4343, Started)));
        await FakeWorkers.Until(() => supervisor.Snapshot().Attached?.Pid == 4343, Wait, "the first switch, never answered");
        Assert.False(first.IsCompleted);
        Assert.True(supervisor.Snapshot().SelectionPending);

        var second = await supervisor.ChangeSelectionAsync(new SelectionMessage([], new InstanceRef(4242, Started))).WaitAsync(Wait, TestContext.Current.CancellationToken);
        Assert.Equal(new SelectionOutcome(true, Attached: new InstanceRef(4242, Started)), second);
        Assert.Equal(second, await first.WaitAsync(Wait, TestContext.Current.CancellationToken)); // answered by the newer one
        Assert.False(supervisor.Snapshot().SelectionPending);

        // Each later change is answered by its own answer.
        var third = await supervisor.ChangeSelectionAsync(new SelectionMessage([], new InstanceRef(4343, Started))).WaitAsync(Wait, TestContext.Current.CancellationToken);
        Assert.Equal(new SelectionOutcome(true, Attached: new InstanceRef(4343, Started)), third);
        Assert.False(_log.Has("worker.selectionResultStray"));
    }

    [Fact]
    public async Task The_state_that_names_the_instance_is_taken_before_the_ready_that_says_attached()
    {
        // B6's acceptance run: sw_status between the worker's ready and its state said "ready", "attached", but no PID
        // ("SolidWorks is attached."); a job sent then had no in-flight marker either.
        // The worker posts the state before ready (SPEC/02 §4.1 as built): the bridge takes it before it is ready.
        var supervisor = Start("--fake-attached", "4242", "--fake-ready-delay", "1500");
        await FakeWorkers.Until(() => _log.Has("worker.state"), Wait, "the state");
        await Task.Delay(300, TestContext.Current.CancellationToken); // inside the 1.5 s before the ready
        var before = supervisor.Snapshot();
        Assert.NotEqual(BridgeState.Ready, before.State);
        Assert.Equal(4242, before.Attached?.Pid);

        await Ready();
        var snapshot = supervisor.Snapshot();
        Assert.Equal((ConnectionState.Attached, 4242), (snapshot.ConnectionState!.Value, snapshot.Attached!.Pid));
        Assert.Equal(SlotConnection.Attached, snapshot.Answer.Connection);
    }

    [Fact]
    public async Task A_switch_to_another_instance_drops_the_documents_of_the_one_before()
    {
        // B6's acceptance run: after a pin switched the worker to a SolidWorks with no document, sw_status still said
        // "1 document open, active: part.SLDPRT" (the instance before's) until the worker's next status.
        // --fake-direct-switch: the new instance's state comes with no NoSolidWorks before it, so only the bridge's own
        // check (another instance attached) drops the documents.
        var supervisor = Start("--fake-attached", "4242", "--fake-instances", "4242,4343", "--fake-direct-switch");
        await Ready();
        await FakeWorkers.Until(() => supervisor.Snapshot().Status is not null, Wait, "the first instance's status");

        await supervisor.ChangeSelectionAsync(new SelectionMessage([], new InstanceRef(4343, Started))).WaitAsync(Wait, TestContext.Current.CancellationToken);
        var snapshot = supervisor.Snapshot();
        Assert.Equal(4343, snapshot.Attached?.Pid);
        Assert.Null(snapshot.Status); // this fake sends no status after the switch: nothing of 4242's is shown as 4343's
    }

    [Fact]
    public async Task In_start_failed_a_change_of_choice_is_answered_at_once_and_kept_for_the_next_start()
    {
        var supervisor = Start("--test-crash-at-start");
        var early = supervisor.ChangeSelectionAsync(new SelectionMessage([], new InstanceRef(4242, Started))); // while the starts fail
        await FakeWorkers.Until(() => supervisor.Snapshot().State == BridgeState.StartFailed, Wait, "start_failed");

        var waited = await early.WaitAsync(Wait, TestContext.Current.CancellationToken);
        var late = await supervisor.ChangeSelectionAsync(new SelectionMessage([], new InstanceRef(4343, Started))).WaitAsync(Wait, TestContext.Current.CancellationToken);

        Assert.Equal(SelectionOutcome.NextStart, waited); // waited for a ready that never came: answered on entering start_failed
        Assert.Equal(SelectionOutcome.NextStart, late);
        Assert.True(_log.Has("slot.selectionDeferred"));
        var snapshot = supervisor.Snapshot();
        Assert.Equal(new InstanceRef(4343, Started), snapshot.Pinned);
        Assert.True(snapshot.SelectionPending);
        Assert.Equal(" (applies at the next start)", SwAgent.Bridge.Tray.TrayIcon.PendingNote(snapshot));

        supervisor.Retry(); // the next start has it on its command line
        await FakeWorkers.Until(() => Starts == 8, Wait, "the retried starts");
        Assert.Contains("\"pid\":4343", StartLines[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_second_worker_is_never_started_beside_one_that_has_not_exited()
    {
        await using var worker = WorkerProcess.Start(FakeWorkers.Options(false, "--fake-no-connect").Launch, _job);

        var refused = Assert.Throws<InvalidOperationException>(() => WorkerSupervisor.EnsureNoWorkerBeside(worker));
        Assert.Contains($"pid {worker.Pid}", refused.Message, StringComparison.Ordinal);

        worker.Kill();
        await worker.Exited.WaitAsync(Wait, TestContext.Current.CancellationToken);
        WorkerSupervisor.EnsureNoWorkerBeside(worker); // exited: the next may start
        WorkerSupervisor.EnsureNoWorkerBeside(null);
    }

    [Fact]
    public async Task A_worker_that_crashes_at_start_stops_after_three_restarts_and_Retry_starts_it_again()
    {
        var supervisor = Start("--test-crash-at-start");
        await FakeWorkers.Until(() => supervisor.Snapshot().State == BridgeState.StartFailed, Wait, "start_failed");
        Assert.Equal(4, Starts); // the start and three restarts (2 s, 10 s, 30 s in the product)
        Assert.Contains("exited with code 70", supervisor.Snapshot().Problem, StringComparison.Ordinal);

        var busy = Submit("sw_feature_tree", JobKind.Tool, """{"file":"a"}""");
        Assert.True(busy.IsDone);
        Assert.Equal("worker failed to start", busy.Result!.ToJson()["error"]!["what"]!.GetValue<string>());

        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.Equal(4, Starts); // no more restarts until Retry

        supervisor.Retry();
        await FakeWorkers.Until(() => Starts == 8 && supervisor.Snapshot().State == BridgeState.StartFailed, Wait, "the retried starts");
    }

    [Fact]
    public async Task A_worker_that_crashes_mid_job_fails_the_job_and_is_restarted()
    {
        var supervisor = Start();
        await Ready();
        var job = await Done(Submit("sw_query", JobKind.Query, """{"code":"crash"}"""));
        Assert.Equal(ErrorCode.QueryFailed, job.Result!.Error);
        await FakeWorkers.Until(() => Starts == 2 && supervisor.Snapshot().State == BridgeState.Ready, Wait, "the restarted worker");
        Assert.True((await Done(Submit("sw_query", JobKind.Query, """{"code":"1"}"""))).Result!.Ok);
    }

    [Fact]
    public async Task A_crash_mid_job_right_after_recovery_and_ready_always_fails_the_job_and_never_counts_as_a_failed_start()
    {
        // The review's race: ready read while the loop handled the Wake that recovery "done" sent left
        // the worker counted as never ready, so its end was a failed start and the job stayed running.
        // Fifty crashes with a job in flight, each worker fresh from recovery and ready.
        var supervisor = Start("--fake-recovery", "done");
        for (var i = 1; i <= 50; i++)
        {
            await Ready();
            var job = await Done(Submit("sw_query", JobKind.Query, """{"code":"crash"}"""));
            Assert.Equal(ErrorCode.QueryFailed, job.Result!.Error);
            Assert.NotEqual(BridgeState.StartFailed, supervisor.Snapshot().State);
        }
        await Ready();
        Assert.True((await Done(Submit("sw_query", JobKind.Query, """{"code":"1"}"""))).Result!.Ok);
    }

    [Fact]
    public async Task An_idle_worker_that_keeps_dying_soon_after_ready_reaches_the_restart_cap()
    {
        var supervisor = Start("--fake-exit-after-ready", "100");
        await FakeWorkers.Until(() => supervisor.Snapshot().State == BridgeState.StartFailed, Wait, "start_failed");
        Assert.Equal(4, Starts);
    }

    [Fact]
    public async Task A_worker_that_cannot_be_put_in_the_job_object_is_ended_and_never_runs()
    {
        var job = new FailingJob();
        var ex = Assert.Throws<WorkerStartException>(() => WorkerProcess.Start(FakeWorkers.Options(false, "--fake-no-connect").Launch, job));
        Assert.NotNull(job.Pid);
        Assert.Contains($"pid {job.Pid}", ex.Message, StringComparison.Ordinal);
        Assert.Contains("job object", ex.Message, StringComparison.Ordinal);
        var pid = job.Pid!.Value;
        await FakeWorkers.Until(() => ProcessGone(pid), Wait, "the started worker to end"); // TerminateProcess is asynchronous
    }

    [Fact]
    public async Task A_supervisor_whose_job_object_refuses_workers_reaches_start_failed_and_says_why()
    {
        _supervisor = new WorkerSupervisor(FakeWorkers.Options(false, "--fake-no-connect"), new FailingJob(), _log, TimeProvider.System);
        _supervisor.Start();
        await FakeWorkers.Until(() => _supervisor.Snapshot().State == BridgeState.StartFailed, Wait, "start_failed");
        Assert.Contains("job object", _supervisor.Snapshot().Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_process_that_is_not_the_worker_cannot_take_its_pipe()
    {
        await using var worker = WorkerProcess.Start(FakeWorkers.Options(false, "--fake-no-connect").Launch, _job);
        var ct = TestContext.Current.CancellationToken;
        using var impostor = new System.IO.Pipes.NamedPipeClientStream(".", worker.PipeName, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
        await impostor.ConnectAsync(5000, ct);
        var why = await worker.WaitForConnectionAsync(TimeSpan.FromSeconds(10), ct);
        Assert.NotNull(why);
        Assert.Contains("a process other than the worker", why, StringComparison.Ordinal);
        worker.Kill();
    }

    [Fact]
    public async Task A_stack_overflow_during_a_query_is_named()
    {
        Start();
        await Ready();
        var job = await Done(Submit("sw_query", JobKind.Query, """{"code":"overflow"}"""));
        Assert.Equal(ErrorCode.QueryFailed, job.Result!.Error);
        Assert.Contains("probably overflowed the stack", job.Result.ToJsonString(), StringComparison.Ordinal);
        Assert.Contains(_log.Lines, l => l.Contains("STATUS_STACK_OVERFLOW", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Tray_observers_receive_both_running_job_transitions_without_a_status_change()
    {
        var supervisor = StartKillOff();
        await Ready();
        var observations = new System.Collections.Concurrent.ConcurrentQueue<SwAgent.Core.Jobs.JobId?>();
        supervisor.Changed += () => observations.Enqueue(supervisor.Snapshot().RunningJob);

        var job = await Done(Submit("sw_query", JobKind.Query, """{"code":"sleep:200"}"""));
        Assert.True(job.Result!.Ok);
        Assert.Contains((SwAgent.Core.Jobs.JobId?)job.Id, observations);
        Assert.Null(observations.Last());
    }

    [Fact]
    public async Task With_the_kill_switched_off_a_job_past_its_deadline_is_asked_to_stop_and_ends_timeout()
    {
        var supervisor = StartKillOff();
        await Ready();
        var notices = new System.Collections.Concurrent.ConcurrentQueue<string?>();
        supervisor.Changed += () => notices.Enqueue(supervisor.Snapshot().Notice);
        var pid = supervisor.Snapshot().WorkerPid;
        var job = await Done(Submit("sw_query", JobKind.Query, """{"code":"sleep:20000"}""", new JobDeadlines(300, 600_000)));
        Assert.Equal(ErrorCode.Timeout, job.Result!.Error);
        Assert.Contains("asked to stop", job.Result.ToJsonString(), StringComparison.Ordinal);
        Assert.True(_log.Has("deadline.killGated"));
        Assert.Equal(pid, supervisor.Snapshot().WorkerPid); // the same worker: nothing was killed
        Assert.Equal(1, Starts);

        // The tray hears both: the notice when the deadline passed, and its end with the result.
        Assert.Contains(notices, n => n is not null);
        await FakeWorkers.Until(() => notices.LastOrDefault() is null, Wait, "a Changed event after the notice cleared");
        Assert.Null(supervisor.Snapshot().Notice);
    }

    [Fact]
    public async Task With_the_kill_switched_off_a_job_that_ignores_cancel_runs_on_and_the_worker_lives()
    {
        var supervisor = StartKillOff("--fake-ignore-cancel");
        await Ready();
        var job = Submit("sw_query", JobKind.Query, """{"code":"hang"}""", new JobDeadlines(200, 600_000));
        await FakeWorkers.Until(() => _log.Has("deadline.killGated"), Wait, "the gated deadline");
        await Task.Delay(500, TestContext.Current.CancellationToken);
        Assert.False(job.IsDone);
        Assert.NotNull(supervisor.Snapshot().Notice);
        Assert.Equal(1, Starts);
        var pid = supervisor.Snapshot().WorkerPid!.Value;
        Assert.False(Process.GetProcessById(pid).HasExited);
    }

    [Fact]
    public async Task A_job_past_its_deadline_kills_the_worker_and_a_recovering_one_starts()
    {
        var supervisor = Start("--fake-ignore-cancel");
        await Ready();
        var first = supervisor.Snapshot().WorkerPid!.Value;
        var job = await Done(Submit("sw_query", JobKind.Query, """{"code":"hang"}""", new JobDeadlines(200, 600_000)));
        Assert.Equal(ErrorCode.Timeout, job.Result!.Error);
        await FakeWorkers.Until(() => Starts == 2 && supervisor.Snapshot().State == BridgeState.Ready, Wait, "the new worker");
        Assert.NotEqual(first, supervisor.Snapshot().WorkerPid);
        await FakeWorkers.Until(() => ProcessGone(first), Wait, "the killed worker to be gone");
        Assert.Equal([false, true], RecoveringStarts); // its successor waits and replays (SPEC/01 §5.4)
        Assert.True(_log.Has("worker.deadlineKill"));
        Assert.Contains("SW-Agent stopped the worker", job.Result.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_worker_that_never_sends_ready_is_a_failed_start()
    {
        var supervisor = Start(FakeWorkers.Options(KillGate.Spike1Settled, "--fake-starts", StartsFile, "--fake-no-ready") with
        {
            ReadyTimeout = TimeSpan.FromMilliseconds(500),
            RestartBackoff = [TimeSpan.FromMilliseconds(50)],
        });
        await FakeWorkers.Until(() => supervisor.Snapshot().State == BridgeState.StartFailed, Wait, "start_failed");
        Assert.Equal(2, Starts);
        Assert.Contains("did not send ready", supervisor.Snapshot().Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Recovery_stages_show_and_waiting_does_not_count_against_the_ready_timeout()
    {
        var supervisor = Start(FakeWorkers.Options(KillGate.Spike1Settled, "--fake-starts", StartsFile, "--fake-recovery", "waiting:4000,replaying:300,done") with
        {
            ReadyTimeout = TimeSpan.FromSeconds(3),
            WaitingWaitableFor = TimeSpan.Zero,
        });
        await FakeWorkers.Until(() => supervisor.Snapshot().State == BridgeState.WaitingForSolidWorks, Wait, "waiting_for_solidworks");
        var busy = Submit("sw_feature_tree", JobKind.Tool, """{"file":"a"}""");
        Assert.True(busy.IsDone); // answered at once past its first seconds: waiting can last minutes
        Assert.Equal("waiting for SolidWorks to respond", busy.Result!.ToJson()["error"]!["what"]!.GetValue<string>()); // no dialog seen: none named
        await Ready();
        Assert.Equal(1, Starts);
    }

    [Fact]
    public async Task A_call_in_the_first_seconds_of_waiting_waits_for_the_worker()
    {
        var supervisor = Start("--fake-recovery", "waiting:800,done");
        await FakeWorkers.Until(() => supervisor.Snapshot().State == BridgeState.WaitingForSolidWorks, Wait, "waiting_for_solidworks");
        var job = Submit("sw_feature_tree", JobKind.Tool, """{"file":"a"}""");
        Assert.False(job.IsDone); // most waits end in milliseconds: the call waits its 5 s
        Assert.True((await Done(job)).Result!.Ok);
    }

    [Fact]
    public async Task A_replay_that_finishes_after_ready_ends_left_open_and_its_report_is_kept()
    {
        var supervisor = Start("--fake-recovery", "left_open", "--fake-attached", "777", "--fake-after-ready", "waiting:1500,replaying:200,done=b.SLDPRT-left-open");
        await FakeWorkers.Until(() => _log.Has("worker.leftOpenCleared"), Wait, "the late replay's done");
        await Ready(); // nothing is left open

        Assert.Equal(["LeftOpen", "Waiting", "Replaying", "Done"], _log.Lines.Where(l => l.StartsWith("worker.recovery ", StringComparison.Ordinal)).Select(l => l.Split(' ')[1]));
        Assert.Equal("b.SLDPRT-left-open", supervisor.Snapshot().RecoveryReport);
        Assert.True((await Done(Submit("sw_feature_tree", JobKind.Tool, """{"file":"a"}"""))).Result!.Ok);
        Assert.Equal(1, Starts);
    }

    [Fact]
    public async Task Each_recoverys_report_replaces_the_last_even_with_none()
    {
        var supervisor = Start("--fake-recovery", "waiting:50,done=b.SLDPRT-left-open", "--fake-after-ready", "replaying:300,done");
        await FakeWorkers.Until(() => _log.Lines.Count(l => l.StartsWith("worker.recovery Done", StringComparison.Ordinal)) == 2, Wait, "the later replay's done");

        Assert.Null(supervisor.Snapshot().RecoveryReport); // the later recovery reported nothing: the old report is not kept
        Assert.Contains(_log.Lines, l => l.StartsWith("worker.recovery Done", StringComparison.Ordinal) && l.Contains("b.SLDPRT-left-open", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_worker_that_dies_during_a_later_replay_is_followed_by_a_recovering_one_for_that_solidworks()
    {
        var supervisor = Start(FakeWorkers.Options(KillGate.Spike1Settled, "--fake-starts", StartsFile, "--fake-attached", "777", "--fake-after-ready", "replaying:300,crash") with
        {
            RestartBackoff = [TimeSpan.FromMilliseconds(50)],
        });
        await FakeWorkers.Until(() => Starts >= 2, Wait, "the next worker");

        var second = StartLines[1];
        Assert.Contains(" recovering", second, StringComparison.Ordinal);
        Assert.Contains(" instance=777@" + new DateTimeOffset(2026, 11, 18, 8, 0, 0, TimeSpan.Zero).UtcTicks, second, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Left_open_answers_busy_at_once_until_Retry_replaces_the_worker()
    {
        var supervisor = Start("--fake-recovery", "left_open", "--fake-attached", "777");
        await FakeWorkers.Until(() => supervisor.Snapshot().State == BridgeState.LeftOpen && supervisor.Snapshot().KitVersion is not null, Wait, "left_open");
        var busy = Submit("sw_feature_tree", JobKind.Tool, """{"file":"a"}""");
        Assert.True(busy.IsDone);
        Assert.Contains("restart SolidWorks", busy.Result!.ToJsonString(), StringComparison.Ordinal);

        supervisor.Retry();
        await FakeWorkers.Until(() => Starts == 2, Wait, "the replacement worker");
        await FakeWorkers.Until(() => supervisor.Snapshot().State == BridgeState.LeftOpen, Wait, "left_open again (the fake replays the same)");
    }

    [Fact]
    public async Task Left_open_because_a_dialog_stayed_up_with_nothing_to_replay_names_the_dialog_not_documents_or_settings()
    {
        // B5: the worker's report said a dialog stayed up while every refused call said "documents open or settings changed".
        var supervisor = Start("--fake-recovery", "left_open_dialog=Options", "--fake-attached", "777");
        await FakeWorkers.Until(() => supervisor.Snapshot().State == BridgeState.LeftOpen && supervisor.Snapshot().KitVersion is not null, Wait, "left_open");
        var snapshot = supervisor.Snapshot();
        Assert.Equal("a SolidWorks dialog (“Options”) stayed up after a stopped call, with nothing left to undo: answer the dialog in SolidWorks, then use Retry in the SW-Agent tray menu", snapshot.What);
        Assert.StartsWith("a SolidWorks dialog stayed up after a stopped call", snapshot.RecoveryReport, StringComparison.Ordinal);
        var busy = Submit("sw_feature_tree", JobKind.Tool, """{"file":"a"}""");
        Assert.True(busy.IsDone);
        var text = busy.Result!.ToJsonString();
        Assert.Contains("Options", text, StringComparison.Ordinal);
        Assert.DoesNotContain("documents open", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Stop_asks_the_worker_to_shut_down()
    {
        var supervisor = Start();
        await Ready();
        var pid = supervisor.Snapshot().WorkerPid!.Value;
        await supervisor.StopAsync();
        await FakeWorkers.Until(() => ProcessGone(pid), Wait, "the worker to exit");
        Assert.Contains(_log.Lines, l => l.StartsWith("worker.exited code=0", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Closing_the_job_object_ends_a_worker_that_ignores_shutdown()
    {
        var supervisor = Start("--fake-ignore-shutdown");
        await Ready();
        var pid = supervisor.Snapshot().WorkerPid!.Value;
        _job.Dispose();
        await FakeWorkers.Until(() => ProcessGone(pid), Wait, "the job object to end the worker");
    }

    [Fact]
    public void The_product_kills_workers()
    {
        Assert.True(KillGate.Spike1Settled);
        var config = BridgeConfig.ForProduct(new BridgeOptions(Instance: FakeWorkers.NewInstance()), new MemoryLog());
        using var knowledge = config.Knowledge;
        Assert.True(config.Supervisor.KillEnabled);
    }

    [Fact]
    public async Task A_worker_that_crashes_mid_job_is_followed_by_a_recovering_one()
    {
        Start();
        await Ready();
        await Done(Submit("sw_query", JobKind.Query, """{"code":"crash"}"""));
        await FakeWorkers.Until(() => Starts == 2, Wait, "the restarted worker");
        Assert.Equal([false, true], RecoveringStarts);
    }

    [Fact]
    public async Task An_idle_crash_or_a_failed_start_is_not_recovery()
    {
        // The idle worker dies soon after ready (a failed start each time), so no start is recovering:
        // nothing was running, and entries it left are found by the next worker's own journal check.
        var supervisor = Start("--fake-exit-after-ready", "100");
        await FakeWorkers.Until(() => supervisor.Snapshot().State == BridgeState.StartFailed, Wait, "start_failed");
        Assert.All(RecoveringStarts, Assert.False);
    }

    [Fact]
    public async Task A_worker_that_crashes_while_it_waits_or_replays_leaves_the_recovery_to_the_next()
    {
        var supervisor = Start(FakeWorkers.Options(KillGate.Spike1Settled, "--fake-starts", StartsFile, "--fake-recovery", "waiting:50,crash") with
        {
            RestartBackoff = [TimeSpan.FromMilliseconds(50)],
        });
        await FakeWorkers.Until(() => supervisor.Snapshot().State == BridgeState.StartFailed, Wait, "start_failed");
        Assert.Equal([false, true], RecoveringStarts);
    }

    [Fact]
    public async Task Retry_in_left_open_starts_a_recovering_worker()
    {
        var supervisor = Start("--fake-recovery", "left_open", "--fake-attached", "777");
        await FakeWorkers.Until(() => supervisor.Snapshot().State == BridgeState.LeftOpen && supervisor.Snapshot().KitVersion is not null, Wait, "left_open");
        supervisor.Retry();
        await FakeWorkers.Until(() => Starts == 2, Wait, "the replacement worker");
        Assert.Equal([false, true], RecoveringStarts);
    }

    [Fact]
    public async Task A_start_that_reports_nothing_for_20_s_says_solidworks_is_not_answering_and_still_times_out()
    {
        var supervisor = Start(FakeWorkers.Options(KillGate.Spike1Settled, "--fake-starts", StartsFile, "--fake-no-ready", "--fake-ignore-shutdown") with
        {
            NotAnsweringAfter = TimeSpan.FromMilliseconds(300),
            ReadyTimeout = TimeSpan.FromSeconds(3),
            ShutdownWait = TimeSpan.FromMilliseconds(500),
            RestartBackoff = [],
        });
        Assert.Equal(BridgeState.Starting, supervisor.Snapshot().State);
        await FakeWorkers.Until(() => supervisor.Snapshot().State == BridgeState.NotAnswering, Wait, "not answering");
        var first = supervisor.Snapshot().WorkerPid!.Value;
        Assert.Equal("starting", supervisor.Snapshot().State.ToWire());
        var busy = Submit("sw_feature_tree", JobKind.Tool, """{"file":"a"}""");
        Assert.True(busy.IsDone); // answered at once
        Assert.Equal("SolidWorks is not answering", busy.Result!.ToJson()["error"]!["what"]!.GetValue<string>());

        // The 60 s start timeout (3 s here) still applies: the worker, which ignores shutdown, is killed.
        await FakeWorkers.Until(() => supervisor.Snapshot().State == BridgeState.StartFailed, Wait, "the start timeout");
        await FakeWorkers.Until(() => ProcessGone(first), Wait, "the killed worker to be gone");
        Assert.True(_log.Has("worker.kill"));
        Assert.Equal([false], RecoveringStarts); // a kill for a failed start is not recovery
    }

    [Fact]
    public async Task A_start_that_reports_waiting_is_not_reported_as_not_answering_after_it()
    {
        // The worker finds journal entries itself: the bridge learns it is recovering from its first
        // message. The supervisor's clock moves only when the test says, so the 20 s rule (200 ms
        // here) cannot fire before that message however slow the machine is; once waiting is in, the
        // clock is moved well past it but not past the 60 s start timeout.
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 18, 8, 0, 0, TimeSpan.Zero));
        var supervisor = Start(FakeWorkers.Options(KillGate.Spike1Settled, "--fake-starts", StartsFile, "--fake-recovery", "waiting:1500,done") with
        {
            NotAnsweringAfter = TimeSpan.FromMilliseconds(200),
        }, clock);
        var seen = new System.Collections.Concurrent.ConcurrentQueue<BridgeState>();
        supervisor.Changed += () => seen.Enqueue(supervisor.Snapshot().State);
        await FakeWorkers.Until(() => supervisor.Snapshot().State == BridgeState.WaitingForSolidWorks, Wait, "waiting_for_solidworks");

        clock.Advance(TimeSpan.FromSeconds(5));

        await Ready();
        Assert.DoesNotContain(BridgeState.NotAnswering, seen);
        Assert.False(_log.Has("worker.notAnswering"));
        Assert.Equal(1, Starts); // the same worker got there: nothing timed out on the way
    }

    [Fact]
    public async Task A_start_the_bridge_makes_recovering_is_never_reported_as_not_answering_however_long_it_is_silent()
    {
        // A deadline kill makes the next start recovering (--recovering); that worker connects and then
        // says nothing, as a recovering worker whose process is slow to get to its first message would.
        // Only that start is judged: the first one may rightly be reported not answering on a slow machine.
        // The real clock on purpose: the way there (a job deadline, the kill, the restart) runs on the
        // supervisor's and the scheduler's timers, which a fake clock would have to drive step by step,
        // and what is checked is that the not-answering timer is never armed for this start: with the
        // fix there is nothing to fire however long the wait, so the test cannot fail by timing, and
        // without it the 200 ms timer fires well within the 1 s wait (30 of 30 runs).
        var supervisor = Start(FakeWorkers.Options(KillGate.Spike1Settled, "--fake-starts", StartsFile, "--fake-ignore-cancel", "--fake-silent-when-recovering") with
        {
            NotAnsweringAfter = TimeSpan.FromMilliseconds(200),
        });
        var seen = new System.Collections.Concurrent.ConcurrentQueue<(int? Pid, BridgeState State)>();
        supervisor.Changed += () =>
        {
            var snapshot = supervisor.Snapshot();
            seen.Enqueue((snapshot.WorkerPid, snapshot.State));
        };
        await Ready();
        var job = await Done(Submit("sw_query", JobKind.Query, """{"code":"hang"}""", new JobDeadlines(200, 600_000)));
        Assert.Equal(ErrorCode.Timeout, job.Result!.Error);
        await FakeWorkers.Until(() => Starts == 2, Wait, "the recovering start");
        Assert.Equal([false, true], RecoveringStarts);
        var pid = int.Parse(StartLines[1].Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture);

        await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken); // five times the 200 ms

        Assert.Equal(pid, supervisor.Snapshot().WorkerPid);
        Assert.NotEqual(BridgeState.NotAnswering, supervisor.Snapshot().State);
        Assert.DoesNotContain((pid, BridgeState.NotAnswering), seen);
        Assert.DoesNotContain(_log.Lines, l => l.StartsWith($"worker.notAnswering pid={pid}:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task While_replay_holds_for_a_dialog_calls_get_sw_modal_dialog_naming_it()
    {
        var supervisor = Start("--fake-recovery", "waiting:300,waiting=Save changes?:4000,replaying:300,done");
        await FakeWorkers.Until(() => supervisor.Snapshot().Dialog is not null, Wait, "the dialog hold");
        var snapshot = supervisor.Snapshot();
        Assert.Equal(BridgeState.WaitingForSolidWorks, snapshot.State);
        Assert.Equal("a SolidWorks dialog is waiting: “Save changes?”", snapshot.What);
        Assert.Equal(("4", SlotConnection.ModalDialog), (snapshot.Answer.Row, snapshot.Answer.Connection));
        var held = Submit("sw_feature_tree", JobKind.Tool, """{"file":"a"}""");
        Assert.True(held.IsDone); // at once (SPEC/02 §5.1 row 4)
        var error = held.Result!.ToJson()["error"]!;
        Assert.Equal(("sw_modal_dialog", "Save changes?"), (error["code"]!.GetValue<string>(), error["title"]!.GetValue<string>()));

        await FakeWorkers.Until(() => supervisor.Snapshot().State == BridgeState.Recovering, Wait, "replaying");
        Assert.Null(supervisor.Snapshot().Dialog);
        await Ready();
    }

    [Fact]
    public async Task Quit_kills_a_worker_that_does_not_shut_down()
    {
        var supervisor = Start("--fake-ignore-shutdown");
        await Ready();
        var pid = supervisor.Snapshot().WorkerPid!.Value;
        await supervisor.StopAsync();
        await FakeWorkers.Until(() => ProcessGone(pid), Wait, "the worker to be killed");
        Assert.DoesNotContain(_log.Lines, l => l.StartsWith("worker.killGated", StringComparison.Ordinal));
        Assert.True(supervisor.KilledAtStop); // the bridge writes the quit report
    }

    [Fact]
    public async Task A_worker_that_shuts_down_when_asked_is_not_killed_at_stop()
    {
        var supervisor = Start();
        await Ready();
        await supervisor.StopAsync();
        Assert.False(supervisor.KilledAtStop);
    }

    [Fact]
    public async Task Owned_stop_now_cancels_on_the_pipe_and_preserves_the_worker()
    {
        var supervisor = Start();
        await Ready();
        var generation = supervisor.Snapshot().WorkerGeneration!;
        var job = Submit("test_sleep", JobKind.Tool, """{"seconds":60}""", stopMode: TrayStopMode.OwnedDocumentAct);
        await FakeWorkers.Until(() => supervisor.Snapshot().RunningJob == job.Id, Wait, "the owned act to run");

        Assert.Equal("no call is running", await supervisor.ForceStopAsync(job.Id, generation + "-stale"));
        Assert.Null(await supervisor.StopNowAsync(job.Id, generation).WaitAsync(Wait, TestContext.Current.CancellationToken));
        Assert.Equal(ErrorCode.Cancelled, (await Done(job)).Result!.Error);
        Assert.Equal(generation, supervisor.Snapshot().WorkerGeneration);
        Assert.False(supervisor.Snapshot().StopNowPending);
        Assert.False(_log.Has("worker.kill"));
        Assert.Equal("no call is running", await supervisor.ForceStopAsync(job.Id, generation));
    }

    [Fact]
    public async Task Owned_stop_now_accepts_ordinary_completion_during_the_cooperative_wait()
    {
        var supervisor = Start("--fake-ignore-cancel");
        await Ready();
        var generation = supervisor.Snapshot().WorkerGeneration!;
        var job = Submit("test_sleep", JobKind.Tool, """{"seconds":2}""", stopMode: TrayStopMode.OwnedDocumentAct);
        await FakeWorkers.Until(() => supervisor.Snapshot().RunningJob == job.Id, Wait, "the owned act to run");
        var stopping = supervisor.StopNowAsync(job.Id, generation);

        Assert.Null(await stopping.WaitAsync(Wait, TestContext.Current.CancellationToken));
        Assert.True((await Done(job)).Result!.Ok);
        Assert.Equal(generation, supervisor.Snapshot().WorkerGeneration);
        Assert.False(_log.Has("worker.kill"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Owned_stop_escalates_at_the_bound_or_when_force_is_confirmed(bool immediateForce, bool force)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var supervisor = Start(FakeWorkers.Options(KillGate.Spike1Settled, "--fake-ignore-cancel") with
        {
            StopJobWait = TimeSpan.FromSeconds(30),
            // This clock is moved half a minute at a time, which must not use up the time the kill has to end the worker.
            KillExitWait = TimeSpan.FromMinutes(10),
        }, clock);
        await Ready();
        var generation = supervisor.Snapshot().WorkerGeneration!;
        var job = Submit("test_sleep", JobKind.Tool, """{"seconds":60}""", stopMode: TrayStopMode.OwnedDocumentAct);
        await FakeWorkers.Until(() => supervisor.Snapshot().RunningJob == job.Id, Wait, "the owned act to run");
        Assert.True(supervisor.Snapshot().CanForceStop);
        var stopping = immediateForce ? supervisor.ForceStopAsync(job.Id, generation) : supervisor.StopNowAsync(job.Id, generation);
        if (!immediateForce)
        {
            await FakeWorkers.Until(() => _log.Has("worker.stopCancelsJob"), Wait, "the cooperative cancellation");
            Assert.True(supervisor.Snapshot().StopNowPending);
            Assert.False(stopping.IsCompleted);
            if (force)
                Assert.Same(stopping, supervisor.ForceStopAsync(job.Id, generation));
            else
                for (var step = 0; step < 4 && !stopping.IsCompleted; ++step)
                {
                    clock.Advance(TimeSpan.FromSeconds(30));
                    await Task.WhenAny(stopping, Task.Delay(250, TestContext.Current.CancellationToken));
                }
        }
        Assert.Null(await stopping.WaitAsync(Wait, TestContext.Current.CancellationToken));
        var result = (await Done(job)).Result!;
        Assert.Equal(ErrorCode.Cancelled, result.Error);
        Assert.True(result.ToJson()["workerTerminated"]!.GetValue<bool>());
        Assert.True(_log.Has("worker.kill"));
        Assert.Equal("no call is running", await supervisor.ForceStopAsync(job.Id, generation));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_owned_force_kill_can_only_rely_on_hold_evidence_before_cancellation(bool stopFirst)
    {
        var supervisor = Start(FakeWorkers.Options(KillGate.Spike1Settled, "--fake-ignore-cancel") with
        {
            StopJobWait = TimeSpan.FromSeconds(30),
        });
        await Ready();
        var generation = supervisor.Snapshot().WorkerGeneration!;
        var job = Submit("sw_query", JobKind.Query, """{"code":"holdoff"}""", stopMode: TrayStopMode.OwnedDocumentAct);
        await FakeWorkers.Until(() => supervisor.Snapshot().HoldOffDeadline is not null, Wait, "the input hold");
        if (stopFirst)
        {
            _ = supervisor.StopNowAsync(job.Id, generation);
            await FakeWorkers.Until(() => _log.Has("job.cancelSent"), Wait, "the cooperative cancellation frame");
            // The fake worker keeps its advertised hold and ignores cancellation. The bridge
            // must already treat that earlier hold sample as untrustworthy.
            Assert.NotNull(supervisor.Snapshot().HoldOffDeadline);
        }

        Assert.Null(await supervisor.ForceStopAsync(job.Id, generation).WaitAsync(Wait, TestContext.Current.CancellationToken));
        var result = (await Done(job)).Result!;
        Assert.Equal(ErrorCode.Cancelled, result.Error);
        Assert.Equal(!stopFirst, result.ToJson()["inputHeldAtKill"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Hard_deadline_interrupts_the_owned_stop_wait_and_preserves_timeout_cause()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var supervisor = Start(FakeWorkers.Options(KillGate.Spike1Settled, "--fake-ignore-cancel") with
        {
            StopJobWait = TimeSpan.FromSeconds(30),
        }, clock);
        await Ready();
        var generation = supervisor.Snapshot().WorkerGeneration!;
        var job = Submit("test_sleep", JobKind.Tool, """{"seconds":60}""",
            new JobDeadlines(600_000, 600_000), TrayStopMode.OwnedDocumentAct);
        await FakeWorkers.Until(() => supervisor.Snapshot().RunningJob == job.Id, Wait, "the owned act to run");
        var stop = supervisor.StopNowAsync(job.Id, generation);
        await FakeWorkers.Until(() => _log.Has("worker.stopCancelsJob"), Wait, "the cooperative stop");
        Assert.False(stop.IsCompleted);

        supervisor.DeadlinePassed(job.Id, "the act passed its deadline");

        // The fake clock has not advanced through the thirty-second cooperative window.
        Assert.Null(await stop.WaitAsync(Wait, TestContext.Current.CancellationToken));
        var ended = await Done(job);
        Assert.Equal(ErrorCode.Timeout, ended.Result!.Error);
        Assert.Equal(generation, ended.EndedWorkerGeneration);
        Assert.True(_log.Has("worker.deadlineKill"));
    }

    [Fact]
    public void Ownership_disposition_requires_a_fresh_hold_with_a_live_clock_and_no_pending_release()
    {
        var now = DateTimeOffset.UtcNow;
        var observed = now.AddSeconds(-2);
        var expires = now.AddSeconds(10);
        var clock = new JobClockMessage(JobId.New(), 1, observed, expires, false);
        Assert.True(WorkerSupervisor.HasFreshInputHold(now, observed, expires, false, true, clock, true));
        Assert.False(WorkerSupervisor.HasFreshInputHold(now, observed, expires, true, true, clock, true));
        Assert.False(WorkerSupervisor.HasFreshInputHold(now, now.AddSeconds(-5), expires, false, true, clock, true));
        Assert.False(WorkerSupervisor.HasFreshInputHold(now, observed, now, false, true, clock, true));
        Assert.False(WorkerSupervisor.HasFreshInputHold(now, observed, expires, false, true, clock, false));
        Assert.False(WorkerSupervisor.HasFreshInputHold(now, observed, expires, false, true,
            clock with { SampledAt = now - JobClockMessage.Lease }, true));
        Assert.False(WorkerSupervisor.HasFreshInputHold(now, null, expires, false, false, null, false));
    }

    [Fact]
    public async Task Force_armed_during_a_deadline_dialog_wait_stops_as_soon_as_the_dialog_closes()
    {
        var clock = AheadClock();
        var supervisor = Start(FakeWorkers.Options(KillGate.Spike1Settled, "--fake-attached", "4242"), clock);
        await Ready();
        var generation = supervisor.Snapshot().WorkerGeneration!;
        var job = Submit("test_sleep", JobKind.Tool, """{"seconds":60}""",
            new JobDeadlines(600_000, 600_000), TrayStopMode.OwnedDocumentAct);
        await FakeWorkers.Until(() => supervisor.Snapshot().RunningJob == job.Id, Wait, "the owned act to run");
        supervisor.OnWatchdog(new WatchdogReport(Box(clock), false, clock.GetUtcNow(), 4242));
        await FakeWorkers.Until(() => supervisor.HoldOf(job.Id).Held, Wait, "the held act to be detected");
        supervisor.DeadlinePassed(job.Id, "the act passed its deadline");
        await FakeWorkers.Until(() => supervisor.KillWaitsForDialog, Wait, "the deadline kill waiting for the dialog");
        Assert.True(supervisor.Snapshot().CanForceStop);

        var force = supervisor.ForceStopAsync(job.Id, generation);
        await FakeWorkers.Until(() => _log.Lines.Any(line => line.Contains("Force stop", StringComparison.Ordinal)),
            Wait, "the confirmed force waiting in the protected dialog");
        Assert.False(force.IsCompleted);
        Assert.False(_log.Has("worker.kill"));

        supervisor.OnWatchdog(new WatchdogReport(null, false, clock.GetUtcNow(), 4242));
        Assert.Null(await force.WaitAsync(Wait, TestContext.Current.CancellationToken));
        Assert.True((await Done(job)).Result!.ToJson()["workerTerminated"]!.GetValue<bool>());
        Assert.False(_log.Has("worker.killAfterDialog"));
    }

    // A clock ahead of the worker's: the calls its heartbeats report look long under way (held as soon as a dialog is
    // seen), and a heartbeat's age is what the test makes it.
    private static FakeTimeProvider AheadClock() => new(DateTimeOffset.UtcNow.AddMinutes(1));

    private static SeenDialog Box(FakeTimeProvider clock) => new(0x4321, "SOLIDWORKS", "Rebuild errors occurred.", clock.GetUtcNow());

    [Fact]
    public async Task On_its_clock_a_hold_ends_when_the_heartbeats_stop_and_a_Stop_now_waiting_for_it_then_kills()
    {
        var clock = AheadClock();
        var supervisor = Start(FakeWorkers.Options(KillGate.Spike1Settled, "--fake-starts", StartsFile, "--fake-attached", "4242", "--fake-heartbeats", "3"), clock);
        await Ready();
        var job = Submit("test_sleep", JobKind.Tool, """{"seconds":60}""", new JobDeadlines(600_000, 600_000));
        await FakeWorkers.Until(() => supervisor.Snapshot().RunningJob == job.Id, Wait, "the job to run");
        supervisor.OnWatchdog(new WatchdogReport(Box(clock), false, clock.GetUtcNow(), 4242));
        await FakeWorkers.Until(() => supervisor.HoldOf(job.Id).Held, Wait, "the held call");
        Assert.Equal(("10", SlotConnection.ModalDialog), (supervisor.Snapshot().Answer.Row, supervisor.Snapshot().Answer.Connection));

        var stopping = supervisor.StopNowAsync(job.Id);
        await FakeWorkers.Until(() => supervisor.KillWaitsForDialog, Wait, "the kill waiting for the dialog");
        await Task.Delay(500, TestContext.Current.CancellationToken); // the worker's three heartbeats, 100 ms apart, are all in
        clock.Advance(TimeSpan.FromSeconds(2.9));
        Assert.True(supervisor.HoldOf(job.Id).Held); // the last heartbeat is 2.9 s old: still fresh
        Assert.False(stopping.IsCompleted);
        Assert.False(_log.Has("worker.kill"));

        clock.Advance(TimeSpan.FromSeconds(0.2));
        Assert.False(supervisor.HoldOf(job.Id).Held); // 3.1 s: stale, the dialog up or not (SPEC/02 §5.3)
        Assert.True(_log.Has("worker.holdEnded"));
        Assert.Null(await stopping.WaitAsync(Wait, TestContext.Current.CancellationToken));
        Assert.True(_log.Has("worker.kill"));
        Assert.Equal(ErrorCode.Cancelled, (await Done(job)).Result!.Error);
    }

    [Fact]
    public async Task A_deadline_kill_that_finds_the_call_held_waits_for_the_dialog_then_gives_the_job_thirty_seconds_on_its_clock()
    {
        var clock = AheadClock();
        var supervisor = Start(FakeWorkers.Options(KillGate.Spike1Settled, "--fake-starts", StartsFile, "--fake-attached", "4242"), clock);
        await Ready();
        var job = Submit("test_sleep", JobKind.Tool, """{"seconds":120}""", new JobDeadlines(600_000, 600_000));
        await FakeWorkers.Until(() => supervisor.Snapshot().RunningJob == job.Id, Wait, "the job to run");
        supervisor.OnWatchdog(new WatchdogReport(Box(clock), false, clock.GetUtcNow(), 4242));
        await FakeWorkers.Until(() => supervisor.HoldOf(job.Id).Held, Wait, "the held call");

        // The scheduler decided the kill a moment before the call was seen held (it tracks holds no further).
        supervisor.DeadlinePassed(job.Id, "the call ran past its deadline");
        await FakeWorkers.Until(() => _log.Has("worker.killWaitsForDialog"), Wait, "the kill waiting for the dialog");
        supervisor.OnWatchdog(new WatchdogReport(null, false, clock.GetUtcNow(), 4242)); // answered
        await FakeWorkers.Until(() => _log.Has("worker.killAfterDialog"), Wait, "the grace");

        var advanced = TimeSpan.Zero;
        while (!_log.Has("worker.kill") && advanced < TimeSpan.FromSeconds(40))
        {
            clock.Advance(TimeSpan.FromMilliseconds(250));
            advanced += TimeSpan.FromMilliseconds(250);
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        Assert.True(_log.Has("worker.kill"));
        Assert.InRange(advanced, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(35)); // never before the 30 s
        Assert.Equal(ErrorCode.Timeout, (await Done(job)).Result!.Error);
    }

    [Fact]
    public async Task A_deadline_kill_waiting_out_its_grace_does_not_kill_a_job_that_finishes_meanwhile()
    {
        var clock = AheadClock();
        var supervisor = Start(FakeWorkers.Options(KillGate.Spike1Settled, "--fake-starts", StartsFile, "--fake-attached", "4242"), clock);
        await Ready();
        var job = Submit("test_sleep", JobKind.Tool, """{"seconds":5}""", new JobDeadlines(600_000, 600_000));
        await FakeWorkers.Until(() => supervisor.Snapshot().RunningJob == job.Id, Wait, "the job to run");
        supervisor.OnWatchdog(new WatchdogReport(Box(clock), false, clock.GetUtcNow(), 4242));
        await FakeWorkers.Until(() => supervisor.HoldOf(job.Id).Held, Wait, "the held call");
        supervisor.DeadlinePassed(job.Id, "the call ran past its deadline");
        await FakeWorkers.Until(() => _log.Has("worker.killWaitsForDialog"), Wait, "the kill waiting for the dialog");
        supervisor.OnWatchdog(new WatchdogReport(null, false, clock.GetUtcNow(), 4242));

        var done = await Done(job); // its 5 s of real time, inside the grace the clock never ends
        Assert.Null(done.Result!.Error);
        await FakeWorkers.Until(() => _log.Has("worker.killNotNeeded"), Wait, "the kill dropped");
        Assert.False(_log.Has("worker.kill"));
        Assert.Equal(1, Starts);
    }

    // Advances the clock in steps the worker's heartbeats (100 ms apart, real time) keep up with: a held call stays held.
    private static async Task AdvanceAsync(FakeTimeProvider clock, TimeSpan by)
    {
        for (var advanced = TimeSpan.Zero; advanced < by; advanced += TimeSpan.FromMilliseconds(100))
        {
            clock.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task A_stop_with_a_job_in_flight_cancels_it_and_sends_shutdown_only_once_it_has_ended()
    {
        var supervisor = Start("--fake-attached", "4242");
        await Ready();
        var job = Submit("test_sleep", JobKind.Tool, """{"seconds":60}""");
        await FakeWorkers.Until(() => supervisor.Snapshot().RunningJob == job.Id, Wait, "the job to run");

        await supervisor.StopAsync().WaitAsync(Wait, TestContext.Current.CancellationToken);

        Assert.Equal(ErrorCode.Cancelled, (await Done(job)).Result!.Error); // its own result: cancelled, not a worker end
        var lines = _log.Lines.ToList();
        var cancelled = lines.FindIndex(l => l.StartsWith("worker.stopCancelsJob ", StringComparison.Ordinal));
        var ended = lines.FindIndex(l => l.StartsWith("worker.stopJobEnded ", StringComparison.Ordinal));
        var shutdown = lines.FindIndex(l => l.StartsWith("worker.shutdown ", StringComparison.Ordinal));
        Assert.True(cancelled >= 0 && ended > cancelled && shutdown > ended, string.Join("\n", lines));
        Assert.False(supervisor.KilledAtStop);
    }

#if DEBUG // BeforeRunSent, the hook that holds a run before it is written, is in Debug builds only
    [Fact]
    public async Task An_ambiguous_run_write_failure_restarts_the_worker_in_recovery()
    {
        var failFirst = 1;
        var supervisor = Start(FakeWorkers.Options(KillGate.Spike1Settled, "--fake-starts", StartsFile, "--fake-attached", "4242",
            "--fake-recovery", "done") with
        {
            ForceRunWriteFailure = _ => Interlocked.Exchange(ref failFirst, 0) == 1,
        });
        await Ready();

        var interrupted = await Done(Submit("sw_query", JobKind.Query, """{"code":"sleep:60000"}"""));
        Assert.False(interrupted.Result!.Ok);
        await FakeWorkers.Until(() => Starts == 2 && supervisor.Snapshot().State == BridgeState.Ready, Wait,
            "a replacement worker after the uncertain send");
        Assert.Contains(_log.Lines, line => line.StartsWith("worker.started ", StringComparison.Ordinal) &&
            line.Contains("recovering=True", StringComparison.Ordinal));
        Assert.True((await Done(Submit("sw_query", JobKind.Query, """{"code":"1"}"""))).Result!.Ok);
    }

    [Fact]
    public async Task A_stop_that_comes_while_a_job_is_being_sent_cancels_it_after_its_run_and_kills_nothing()
    {
        // B4 second verification #1: the job was marked in flight, then the stop's cancel went out ahead of the run; the
        // worker ignored a cancel for a job it did not know, ran the job, and the stop killed it after StopJobWait.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var supervisor = Start(FakeWorkers.Options(KillGate.Spike1Settled, "--fake-starts", StartsFile, "--fake-attached", "4242") with
        {
            StopJobWait = TimeSpan.FromSeconds(5), // the job sleeps 60 s: without the fix, the stop kills it after 5 s
            BeforeRunSent = _ =>
            {
                held.TrySetResult();
                return gate.Task;
            },
        });
        await Ready();
        var job = Submit("test_sleep", JobKind.Tool, """{"seconds":60}""");
        await held.Task.WaitAsync(Wait, TestContext.Current.CancellationToken); // in flight, its run not written yet
        Assert.Equal(job.Id, supervisor.Snapshot().RunningJob);

        var stop = supervisor.StopAsync();
        await FakeWorkers.Until(() => _log.Has("worker.stopCancelsJob"), Wait, "the stop to take the job");
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.False(stop.IsCompleted);
        gate.SetResult(); // the run goes out; the cancel follows it

        await stop.WaitAsync(Wait, TestContext.Current.CancellationToken);
        Assert.Equal(ErrorCode.Cancelled, (await Done(job)).Result!.Error);
        Assert.False(supervisor.KilledAtStop);
        Assert.False(_log.Has("worker.kill"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stop_before_the_owned_run_is_sent_cannot_requeue_the_act(bool confirmForce)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var supervisor = Start(FakeWorkers.Options(KillGate.Spike1Settled, "--fake-attached", "4242") with
        {
            StopJobWait = TimeSpan.FromSeconds(5),
            BeforeRunSent = _ =>
            {
                held.TrySetResult();
                return gate.Task;
            },
        }, clock);
        await Ready();
        var generation = supervisor.Snapshot().WorkerGeneration!;
        var job = Submit("test_sleep", JobKind.Tool, """{"seconds":60}""", stopMode: TrayStopMode.OwnedDocumentAct);
        try
        {
            await held.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
            var stop = supervisor.StopNowAsync(job.Id, generation);
            await FakeWorkers.Until(() => _log.Has("worker.stopCancelsJob"), Wait, "the stop waiting for the run");
            if (confirmForce)
                Assert.Same(stop, supervisor.ForceStopAsync(job.Id, generation));
            else
                for (var step = 0; step < 4 && !stop.IsCompleted; ++step)
                {
                    clock.Advance(TimeSpan.FromSeconds(5));
                    await Task.WhenAny(stop, Task.Delay(250, TestContext.Current.CancellationToken));
                }
            Assert.Null(await stop.WaitAsync(Wait, TestContext.Current.CancellationToken));
            Assert.False(job.SendAttempted);
            Assert.Equal(ErrorCode.Cancelled, (await Done(job)).Result!.Error);
            Assert.False(_log.Has("job.requeued"));
        }
        finally
        {
            gate.TrySetResult();
        }
    }

    [Fact]
    public async Task A_cancel_asked_while_a_job_is_being_sent_goes_out_after_its_run()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var supervisor = Start(FakeWorkers.Options(KillGate.Spike1Settled, "--fake-starts", StartsFile, "--fake-attached", "4242") with
        {
            BeforeRunSent = _ =>
            {
                held.TrySetResult();
                return gate.Task;
            },
        });
        await Ready();
        var job = Submit("test_sleep", JobKind.Tool, """{"seconds":60}""");
        await held.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);

        var cancel = supervisor.CancelAsync(job.Id);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.False(cancel.IsCompleted); // it waits for the run
        gate.SetResult();
        await cancel.WaitAsync(Wait, TestContext.Current.CancellationToken);
        var done = await Done(job).WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken); // well before its 60 s
        Assert.Equal(ErrorCode.Cancelled, done.Result!.Error);
    }
#endif

    [Fact]
    public async Task On_its_clock_a_stop_kills_a_job_that_outlives_its_cancel_by_thirty_seconds_not_counting_a_dialog_shown_meanwhile()
    {
        var clock = AheadClock();
        var supervisor = Start(FakeWorkers.Options(KillGate.Spike1Settled, "--fake-starts", StartsFile, "--fake-attached", "4242", "--fake-ignore-cancel") with
        {
            StopJobWait = TimeSpan.FromSeconds(30),
        }, clock);
        await Ready();
        var job = Submit("test_sleep", JobKind.Tool, """{"seconds":120}""", new JobDeadlines(600_000, 600_000));
        await FakeWorkers.Until(() => supervisor.Snapshot().RunningJob == job.Id, Wait, "the job to run");

        var stop = supervisor.StopAsync();
        await FakeWorkers.Until(() => _log.Has("worker.stopCancelsJob"), Wait, "the cancel");
        await AdvanceAsync(clock, TimeSpan.FromSeconds(20)); // 20 of its 30 s
        supervisor.OnWatchdog(new WatchdogReport(Box(clock), false, clock.GetUtcNow(), 4242)); // a box in the cancelled call
        await FakeWorkers.Until(() => supervisor.KillWaitsForDialog, Wait, "the stop waiting for the dialog");
        await AdvanceAsync(clock, TimeSpan.FromSeconds(15)); // held: not counted
        Assert.False(_log.Has("worker.kill"));
        Assert.False(_log.Has("worker.shutdown"));
        Assert.False(stop.IsCompleted);

        supervisor.OnWatchdog(new WatchdogReport(null, false, clock.GetUtcNow(), 4242)); // answered; the call goes on
        var advanced = TimeSpan.Zero;
        while (!_log.Has("worker.kill") && advanced < TimeSpan.FromSeconds(40))
        {
            clock.Advance(TimeSpan.FromMilliseconds(250));
            advanced += TimeSpan.FromMilliseconds(250);
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        Assert.True(_log.Has("worker.kill"));
        Assert.InRange(advanced, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(35)); // the 30 s again after the hold
        await stop.WaitAsync(Wait, TestContext.Current.CancellationToken);
        Assert.True(supervisor.KilledAtStop);
        Assert.False(_log.Has("worker.shutdown")); // never sent while the job was in flight
    }

    [Fact]
    public async Task A_stop_the_loop_has_taken_is_awaited_with_no_limit_and_one_it_has_not_taken_only_up_to_its_limit()
    {
        // Taken: the worker takes far longer to exit than the limit, and the stop still ends only once it has.
        var supervisor = Start(FakeWorkers.Options(KillGate.Spike1Settled, "--fake-starts", StartsFile, "--fake-slow-exit", "2500") with
        {
            ShutdownWait = TimeSpan.FromSeconds(20),
            StopPickupWait = TimeSpan.FromMilliseconds(300),
        });
        await Ready();
        var pid = supervisor.Snapshot().WorkerPid!.Value;
        await supervisor.StopAsync().WaitAsync(Wait, TestContext.Current.CancellationToken);
        Assert.True(ProcessGone(pid), "the stop ended before the worker exited");
        Assert.True(_log.Has("worker.exited"));
        Assert.False(_log.Has("worker.stopTimedOut"));
        Assert.False(supervisor.KilledAtStop);
    }

    [Fact]
    public async Task A_stop_the_loop_has_not_taken_gives_up_after_its_limit()
    {
        // The loop waits for a worker to connect (it reads no command meanwhile), for longer than the limit.
        var supervisor = Start(FakeWorkers.Options(KillGate.Spike1Settled, "--fake-starts", StartsFile, "--fake-no-connect") with
        {
            ConnectTimeout = TimeSpan.FromSeconds(20),
            StopPickupWait = TimeSpan.FromMilliseconds(500),
        });
        await FakeWorkers.Until(() => _log.Has("worker.started"), Wait, "the worker to start");
        var clock = Stopwatch.StartNew();
        await supervisor.StopAsync().WaitAsync(Wait, TestContext.Current.CancellationToken);
        Assert.True(_log.Has("worker.stopTimedOut"));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), $"took {clock.Elapsed}");
    }

    [Fact]
    public async Task A_stop_wait_ending_within_a_millisecond_does_not_spin()
    {
        // The plain fake clock, stepped exactly: its timers run on the stepping thread, so a wait that is over as soon as
        // it begins keeps that thread in the supervisor's loop and the clock never reaches the end of the wait.
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var supervisor = Start(FakeWorkers.Options(true, "--fake-starts", StartsFile, "--fake-ignore-cancel") with
        {
            StopJobWait = TimeSpan.FromMilliseconds(1000.5),
        }, time);
        await Ready();
        var job = Submit("sw_query", JobKind.Query, """{"code":"holdoff"}""", stopMode: TrayStopMode.OwnedDocumentAct);
        await FakeWorkers.Until(() => supervisor.Snapshot().HoldOffDeadline is not null, Wait, "the held job");
        var stopping = supervisor.StopNowAsync(job.Id, supervisor.Snapshot().WorkerGeneration);
        await FakeWorkers.Until(() => _log.Has("worker.stopCancelsJob"), Wait, "the cooperative stop");
        await Task.Delay(500, TestContext.Current.CancellationToken); // the loop arms its first wait

        var stepping = Task.Run(async () =>
        {
            for (var step = 0; step < 40; step++)
            {
                time.Advance(TimeSpan.FromMilliseconds(50));
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }
        }, TestContext.Current.CancellationToken);
        await stepping.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

        Assert.Null(await stopping.WaitAsync(Wait, TestContext.Current.CancellationToken));
        Assert.True((await Done(job)).IsDone);
        Assert.True(_log.Has("worker.kill")); // the wait ran out: the job did not end by itself
        Assert.False(_log.Has("worker.deadlineKill")); // nor at its own 30 s deadline, on the real clock
    }

    [Fact]
    public async Task A_clock_set_back_during_a_stop_does_not_lengthen_its_wait()
    {
        var time = new SteppedBackClock(DateTimeOffset.UtcNow);
        var supervisor = Start(FakeWorkers.Options(true, "--fake-starts", StartsFile, "--fake-ignore-cancel") with
        {
            StopJobWait = TimeSpan.FromSeconds(2),
        }, time);
        await Ready();
        var job = Submit("sw_query", JobKind.Query, """{"code":"holdoff"}""", stopMode: TrayStopMode.OwnedDocumentAct);
        await FakeWorkers.Until(() => supervisor.Snapshot().HoldOffDeadline is not null, Wait, "the held job");
        var stopping = supervisor.StopNowAsync(job.Id, supervisor.Snapshot().WorkerGeneration);
        await FakeWorkers.Until(() => _log.Has("worker.stopCancelsJob"), Wait, "the cooperative stop");
        await Task.Delay(500, TestContext.Current.CancellationToken); // the loop arms its first wait
        var mark = time.GetTimestamp();
        time.SetBack = TimeSpan.FromHours(1);
        Assert.True(time.GetTimestamp() >= mark); // only the wall clock moved

        for (var step = 0; step < 100 && !stopping.IsCompleted; step++)
        {
            time.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        Assert.Null(await stopping.WaitAsync(Wait, TestContext.Current.CancellationToken));
        Assert.True((await Done(job)).IsDone);
        Assert.True(_log.Has("worker.kill")); // the wait ran out: the job did not end by itself, as it does in the end
        Assert.False(_log.Has("worker.deadlineKill")); // nor at its own 30 s deadline, on the real clock
    }

#if DEBUG
    // Windows takes the kill and the process stays: stuck in a driver, say.
    [Fact]
    public async Task A_recycle_whose_kill_ends_nothing_recovers_once_the_worker_is_gone()
    {
        var kills = 0;
        var supervisor = Start(FakeWorkers.Options(true, "--fake-starts", StartsFile, "--fake-attached", "4242", "--fake-ignore-shutdown") with
        {
            ShutdownWait = TimeSpan.FromSeconds(1),
            KillExitWait = TimeSpan.FromSeconds(1),
            RestartBackoff = [TimeSpan.FromMilliseconds(50)],
            SpareOnKill = () => Interlocked.Increment(ref kills) == 1,
        });
        await Ready();
        using var old = Process.GetProcessById(supervisor.Snapshot().WorkerPid!.Value);

        var recycled = supervisor.RecycleAsync("test");
        await FakeWorkers.Until(() => supervisor.Snapshot().State == BridgeState.StartFailed, Wait, "the failed start");

        Assert.NotNull(await recycled.WaitAsync(Wait, TestContext.Current.CancellationToken));
        Assert.False(old.HasExited);
        Assert.Equal(1, Starts); // never a second worker beside it
        old.Kill();
        await old.WaitForExitAsync(TestContext.Current.CancellationToken);
        supervisor.Retry();
        await FakeWorkers.Until(() => Starts == 2, Wait, "the next worker");
        await Ready();
        Assert.Equal([false, true], RecoveringStarts);
    }

    [Fact]
    public async Task A_worker_that_closes_its_pipe_and_outlives_the_kill_is_not_said_to_have_ended()
    {
        var supervisor = Start(FakeWorkers.Options(true, "--fake-starts", StartsFile, "--fake-ignore-shutdown") with
        {
            ShutdownWait = TimeSpan.FromSeconds(1),
            KillExitWait = TimeSpan.FromSeconds(1),
            RestartBackoff = [TimeSpan.FromMilliseconds(50)],
            SpareOnKill = static () => true,
        });
        await Ready();
        using var old = Process.GetProcessById(supervisor.Snapshot().WorkerPid!.Value);
        try
        {
            var result = (await Done(Submit("sw_query", JobKind.Query, """{"code":"close-pipe"}"""))).Result!;

            Assert.Equal(ErrorCode.QueryFailed, result.Error);
            Assert.Contains("may still be running", result.ToJson().ToJsonString(), StringComparison.Ordinal);
            Assert.DoesNotContain("worker ended", result.ToJson().ToJsonString(), StringComparison.Ordinal);
            Assert.False(old.HasExited);
            Assert.Equal(1, Starts);
        }
        finally
        {
            old.Kill();
        }
    }

    [Fact]
    public async Task A_quit_whose_kill_ends_nothing_still_ends()
    {
        var supervisor = Start(FakeWorkers.Options(true, "--fake-starts", StartsFile, "--fake-attached", "4242",
            "--fake-ignore-cancel", "--fake-ignore-shutdown") with
        {
            StopJobWait = TimeSpan.FromSeconds(1),
            ShutdownWait = TimeSpan.FromSeconds(1),
            KillExitWait = TimeSpan.FromSeconds(1),
            SpareOnKill = static () => true,
        });
        await Ready();
        var job = Submit("sw_query", JobKind.Query, """{"code":"holdoff"}""");
        await FakeWorkers.Until(() => supervisor.Snapshot().HoldOffDeadline is not null, Wait, "the held job");
        using var old = Process.GetProcessById(supervisor.Snapshot().WorkerPid!.Value);
        try
        {
            await supervisor.StopAsync().WaitAsync(Wait, TestContext.Current.CancellationToken);

            Assert.True((await Done(job)).IsDone);
            Assert.False(old.HasExited);
            Assert.True(_log.Has("worker.killFailed"));
        }
        finally
        {
            old.Kill();
        }
    }

    [Fact]
    public async Task A_result_that_arrives_while_a_kill_ends_nothing_is_still_taken()
    {
        var supervisor = Start(FakeWorkers.Options(true, "--fake-starts", StartsFile, "--fake-ignore-cancel") with
        {
            KillExitWait = TimeSpan.FromSeconds(8),
            SpareOnKill = static () => true,
        });
        await Ready();
        var job = Submit("sw_query", JobKind.Query, """{"code":"sleep:3000"}""", stopMode: TrayStopMode.OwnedDocumentAct);
        await FakeWorkers.Until(() => supervisor.Snapshot().RunningJob == job.Id, Wait, "the running job");
        await Task.Delay(500, TestContext.Current.CancellationToken); // its run is written before the kill claims it

        var answer = await supervisor.ForceStopAsync(job.Id, supervisor.Snapshot().WorkerGeneration!)
            .WaitAsync(Wait, TestContext.Current.CancellationToken);

        Assert.Equal("the call had finished", answer);
        var result = (await Done(job)).Result!;
        Assert.True(result.Ok, result.ToJson().ToJsonString());
        Assert.True(_log.Has("worker.killFailed"));
        Assert.Null(supervisor.Snapshot().Notice);
    }

    [Fact]
    public async Task A_stop_whose_kill_ends_nothing_says_so_and_can_be_asked_again()
    {
        var kills = 0;
        var supervisor = Start(FakeWorkers.Options(true, "--fake-starts", StartsFile, "--fake-ignore-cancel") with
        {
            KillExitWait = TimeSpan.FromSeconds(1),
            SpareOnKill = () => Interlocked.Increment(ref kills) == 1,
        });
        await Ready();
        var job = Submit("sw_query", JobKind.Query, """{"code":"holdoff"}""");
        await FakeWorkers.Until(() => supervisor.Snapshot().HoldOffDeadline is not null, Wait, "the held job");

        var first = await supervisor.StopNowAsync(job.Id).WaitAsync(Wait, TestContext.Current.CancellationToken);

        Assert.Equal("SW-Agent could not stop its worker process", first);
        Assert.False(job.IsDone);
        Assert.Contains("Press Stop now", supervisor.Snapshot().Notice, StringComparison.Ordinal);
        Assert.Null(await supervisor.StopNowAsync(job.Id).WaitAsync(Wait, TestContext.Current.CancellationToken));
        Assert.True((await Done(job)).IsDone);
    }
#endif

    [Fact]
    public async Task A_stop_the_loop_has_not_taken_reports_the_job_in_flight_lost()
    {
        // The loop sits in a tray Stop now, waiting far past the pickup limit for a job that ignores cancel.
        var supervisor = Start(FakeWorkers.Options(true, "--fake-starts", StartsFile, "--fake-ignore-cancel") with
        {
            StopJobWait = TimeSpan.FromSeconds(60),
            StopPickupWait = TimeSpan.FromSeconds(1),
        });
        await Ready();
        var job = Submit("sw_query", JobKind.Query, """{"code":"holdoff"}""", stopMode: TrayStopMode.OwnedDocumentAct);
        await FakeWorkers.Until(() => supervisor.Snapshot().HoldOffDeadline is not null, Wait, "the held job");
        _ = supervisor.StopNowAsync(job.Id, supervisor.Snapshot().WorkerGeneration);
        await FakeWorkers.Until(() => _log.Has("worker.stopCancelsJob"), Wait, "the cooperative stop");

        await supervisor.StopAsync().WaitAsync(Wait, TestContext.Current.CancellationToken);

        Assert.True(_log.Has("worker.stopTimedOut"));
        Assert.Equal(ErrorCode.BridgeRestarted, (await Done(job)).Result!.Error);
    }

    [Fact]
    public async Task Every_caller_of_stop_gets_the_same_stop_and_a_Stop_now_after_it_is_answered_at_once()
    {
        var supervisor = Start("--fake-attached", "4242");
        await Ready();
        var job = Submit("test_sleep", JobKind.Tool, """{"seconds":60}""");
        await FakeWorkers.Until(() => supervisor.Snapshot().RunningJob == job.Id, Wait, "the job to run");
        var stop = supervisor.StopAsync();
        Assert.Same(stop, supervisor.StopAsync());
        Assert.Equal("SW-Agent is shutting down", await supervisor.StopNowAsync(job.Id).WaitAsync(Wait, TestContext.Current.CancellationToken));
        await stop.WaitAsync(Wait, TestContext.Current.CancellationToken);
        Assert.Equal("SW-Agent is shutting down", await supervisor.StopNowAsync(job.Id).WaitAsync(Wait, TestContext.Current.CancellationToken));
    }

    /// <summary>A job object that refuses every process (access denied), as a broken one would.</summary>
    private sealed class FailingJob : IProcessJob
    {
        public int? Pid { get; private set; }

        public void Assign(Process process)
        {
            Pid = process.Id;
            throw new System.ComponentModel.Win32Exception(5);
        }
    }

    private static bool ProcessGone(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    [Fact]
    public async Task A_recycle_starts_the_new_worker_only_after_the_old_one_has_exited_and_queued_calls_then_run()
    {
        // SPEC/02 §8: never two workers; the running job finishes first, the queued ones wait and then run.
        var supervisor = Start("--fake-attached", "4242", "--fake-slow-exit", "400");
        await Ready();
        var firstPid = supervisor.Snapshot().WorkerPid!.Value;
        using var first = Process.GetProcessById(firstPid);
        var states = new System.Collections.Concurrent.ConcurrentQueue<BridgeState>();
        supervisor.Changed += () => states.Enqueue(supervisor.Snapshot().State);

        var running = Submit("sw_query", JobKind.Query, """{"code":"sleep:600"}""");
        await FakeWorkers.Until(() => running.Stage == JobStage.Running, Wait, "the running job");
        bool? firstAliveAtSecondStart = null;
        using var watching = new CancellationTokenSource();
        var watcher = Task.Run(async () =>
        {
            // From outside (SPEC/02 §16): at the moment the second worker's start shows, the first must be gone.
            while (!watching.IsCancellationRequested && firstAliveAtSecondStart is null)
            {
                if (StartLines.Length >= 2)
                    firstAliveAtSecondStart = !first.HasExited;
                await Task.Delay(2, CancellationToken.None);
            }
        }, CancellationToken.None);
        var recycled = supervisor.RecycleAsync("test");
        var queued = Enumerable.Range(0, 3).Select(_ => Submit("sw_query", JobKind.Query, """{"code":"1"}""")).ToList();

        Assert.Null(await recycled.WaitAsync(Wait, TestContext.Current.CancellationToken));
        Assert.True((await Done(running)).Result!.Ok, running.Result!.ToJsonString()); // the running job was not cut short
        foreach (var job in queued)
            Assert.True((await Done(job)).Result!.Ok, job.Result!.ToJsonString());

        Assert.Contains(BridgeState.Recycling, states);
        Assert.Equal(2, Starts);
        var secondPid = int.Parse(StartLines[1].Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture);
        Assert.NotEqual(firstPid, secondPid);
        await watching.CancelAsync();
        await watcher;
        Assert.False(firstAliveAtSecondStart, "the new worker started while the old one ran");
        Assert.True(first.HasExited);
        Assert.DoesNotContain(" recovering", StartLines[1], StringComparison.Ordinal);
        Assert.NotEqual(BridgeState.StartFailed, supervisor.Snapshot().State);
    }

    [Fact]
    public async Task A_worker_that_will_not_exit_for_a_recycle_is_killed_and_the_next_one_recovers()
    {
        var supervisor = Start("--fake-attached", "4242", "--fake-ignore-shutdown");
        await Ready();

        Assert.Null(await supervisor.RecycleAsync("test").WaitAsync(Wait, TestContext.Current.CancellationToken));

        Assert.Equal(2, Starts);
        Assert.True(StartLines[1].Contains(" recovering", StringComparison.Ordinal), string.Join("\n", _log.Lines)); // killed: its SolidWorks may still be busy
        Assert.True(_log.Has("worker.kill"));
    }

    [Fact]
    public async Task Quit_during_a_recycle_never_starts_a_new_worker()
    {
        var supervisor = Start("--fake-attached", "4242", "--fake-slow-exit", "1500");
        await Ready();
        // The quit is asked the moment the state turns recycling: polling the log could wake, on a loaded machine, only after
        // the 1.5 s exit and the new worker's start, which is the race this test would then lose (C2: seen in its twin below).
        Task? stop = null;
        supervisor.Changed += () =>
        {
            if (supervisor.Snapshot().State == BridgeState.Recycling)
                Interlocked.CompareExchange(ref stop, Task.Run(supervisor.StopAsync), null);
        };

        var recycled = supervisor.RecycleAsync("test");
        await FakeWorkers.Until(() => Volatile.Read(ref stop) is not null, Wait, "the quit, asked while recycling");
        await stop!;

        Assert.Equal("SW-Agent is shutting down", await recycled.WaitAsync(Wait, TestContext.Current.CancellationToken));
        Assert.Equal(1, Starts);
        Assert.Single(_log.Lines, l => l.StartsWith("worker.started ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restart_worker_asked_after_a_stop_that_came_as_the_old_worker_exited_is_answered_at_once()
    {
        // A reviewer's finding: the stop came while the recycled worker was exiting, so once it had exited the loop ended
        // with the state still recycling; a Restart worker asked then joined "the recycle under way" and waited forever.
        // The old worker takes 1.5 s to exit; the stop is asked the moment the state turns recycling (not by polling, which
        // a loaded machine can wake too late, after the new worker is ready).
        var supervisor = Start("--fake-attached", "4242", "--fake-slow-exit", "1500");
        await Ready();
        Task? stop = null;
        supervisor.Changed += () =>
        {
            if (supervisor.Snapshot().State == BridgeState.Recycling)
                Interlocked.CompareExchange(ref stop, Task.Run(supervisor.StopAsync), null);
        };
        var recycled = supervisor.RecycleAsync("test");
        await FakeWorkers.Until(() => Volatile.Read(ref stop) is not null, Wait, "the stop, asked while recycling");
        await stop!.WaitAsync(Wait, TestContext.Current.CancellationToken);
        Assert.Contains(await recycled.WaitAsync(Wait, TestContext.Current.CancellationToken), new[] { "SW-Agent is shutting down", null });

        Assert.Equal("SW-Agent is shutting down", await supervisor.RecycleAsync("after the stop").WaitAsync(Wait, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Restart_worker_asked_twice_recycles_once()
    {
        var supervisor = Start("--fake-attached", "4242", "--fake-slow-exit", "600");
        await Ready();

        // Asked again while the old worker exits: the same recycle answers both.
        var first = supervisor.RecycleAsync("first click");
        await FakeWorkers.Until(() => supervisor.Snapshot().State == BridgeState.Recycling, Wait, "recycling");
        var second = supervisor.RecycleAsync("second click");
        Assert.Null(await first.WaitAsync(Wait, TestContext.Current.CancellationToken));
        Assert.Null(await second.WaitAsync(Wait, TestContext.Current.CancellationToken));

        // Asked twice before either was read: one command.
        var third = supervisor.RecycleAsync("third click");
        var fourth = supervisor.RecycleAsync("fourth click");
        Assert.Null(await third.WaitAsync(Wait, TestContext.Current.CancellationToken));
        Assert.Null(await fourth.WaitAsync(Wait, TestContext.Current.CancellationToken));

        await Task.Delay(1500, TestContext.Current.CancellationToken); // a stray Recycle would stop the new worker by now
        Assert.Equal(3, Starts);
        Assert.Equal(BridgeState.Ready, supervisor.Snapshot().State);
    }

    [Fact]
    public async Task Restart_worker_asked_while_the_new_worker_starts_joins_the_recycle_under_way()
    {
        // The state reads recycling until the new worker is ready, also after the old one has gone and the new one is
        // launched: a click seen as "recycling" then is answered by that recycle, never refused as not ready.
        var supervisor = Start("--fake-attached", "4242", "--fake-ready-delay", "1500");
        await Ready();
        var oldPid = supervisor.Snapshot().WorkerPid;

        var first = supervisor.RecycleAsync("first click");
        await FakeWorkers.Until(() => supervisor.Snapshot().WorkerPid is { } pid && pid != oldPid, Wait, "the new worker launched");
        Assert.Equal(BridgeState.Recycling, supervisor.Snapshot().State);
        var second = supervisor.RecycleAsync("second click");

        Assert.Null(await first.WaitAsync(Wait, TestContext.Current.CancellationToken));
        Assert.Null(await second.WaitAsync(Wait, TestContext.Current.CancellationToken));
        await Task.Delay(1500, TestContext.Current.CancellationToken); // a stray Recycle would stop the new worker by now
        Assert.Equal(2, Starts);
        Assert.Equal(BridgeState.Ready, supervisor.Snapshot().State);
    }

    [Fact]
    public async Task A_recycle_is_refused_while_the_worker_is_not_ready()
    {
        var supervisor = Start("--fake-no-ready");
        await FakeWorkers.Until(() => supervisor.Snapshot().WorkerPid is not null, Wait, "the worker");
        var why = await supervisor.RecycleAsync("test").WaitAsync(Wait, TestContext.Current.CancellationToken);
        Assert.Contains("not running and ready", why, StringComparison.Ordinal);
    }
}
