using System.Diagnostics;
using System.Text.Json;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Worker;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Bridge.Tests.Worker;

/// <summary>The worker lifecycle (SPEC/01 §5.1, §5.4) with real fake-worker processes.</summary>
public sealed class WorkerSupervisorTests : IAsyncDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private readonly TempFolder _temp = new();
    private readonly MemoryLog _log = new();
    private readonly KillOnCloseJob _job = new();
    private WorkerSupervisor? _supervisor;
    private JobScheduler? _scheduler;

    private string StartsFile => Path.Combine(_temp.Path, "starts.txt");

    /// <summary>
    /// The fake workers' starts so far: whole lines of the starts file. A fake worker may be appending
    /// at that moment, so the file is read with sharing (a line counts once its newline is written),
    /// and a sharing violation while one creates it is retried.
    /// </summary>
    private int Starts
    {
        get
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    using var stream = new FileStream(StartsFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream);
                    return reader.ReadToEnd().Count(c => c == '\n');
                }
                catch (FileNotFoundException)
                {
                    return 0;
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

    private WorkerSupervisor Start(bool killEnabled, params string[] args) => Start(FakeWorkers.Options(killEnabled, ["--fake-starts", StartsFile, .. args]));

    private WorkerSupervisor Start(SupervisorOptions options)
    {
        _supervisor = new WorkerSupervisor(options, _job, _log, TimeProvider.System);
        _scheduler = new JobScheduler(_supervisor, _log, null, new ResultCut(Path.Combine(_temp.Path, "results"), null), TimeProvider.System,
            new SchedulerOptions(TimeSpan.FromSeconds(5), TimeSpan.FromHours(1), TimeSpan.FromMilliseconds(50)));
        _supervisor.Start();
        return _supervisor;
    }

    private Job Submit(string tool, JobKind kind, string payload, JobDeadlines? deadlines = null) =>
        _scheduler!.Submit(new JobRequest("s1", tool, kind, JsonDocument.Parse(payload).RootElement.Clone(), CallerInfo.Windows, deadlines ?? new JobDeadlines(30_000, 600_000)));

    private static async Task<Job> Done(Job job)
    {
        await FakeWorkers.Until(() => job.IsDone, Wait, $"job {job.Request.Tool} to finish");
        return job;
    }

    private Task Ready() => FakeWorkers.Until(() => _supervisor!.Snapshot().State == BridgeState.Ready, Wait, "the worker to be ready");

    [Fact]
    public async Task A_ready_worker_runs_jobs_and_reports_its_kit_version()
    {
        var supervisor = Start(false, "--fake-attached", "4242");
        await Ready();
        var snapshot = supervisor.Snapshot();
        Assert.Equal("0.1.0", snapshot.KitVersion);
        await FakeWorkers.Until(() => supervisor.Snapshot().Status is not null, Wait, "the status");
        Assert.Equal(4242, supervisor.Snapshot().Connection!.SwPid);

        var job = await Done(Submit("sw_feature_tree", JobKind.Tool, """{"file":"C:\\a.sldprt"}"""));
        Assert.True(job.Result!.Ok, job.Result.ToJsonString());
        Assert.Equal(3, job.Result.ToJson()["rows"]!.AsArray().Count);
    }

    [Fact]
    public async Task A_worker_that_crashes_at_start_stops_after_three_restarts_and_Retry_starts_it_again()
    {
        var supervisor = Start(false, "--test-crash-at-start");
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
        var supervisor = Start(false);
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
        var supervisor = Start(false, "--fake-recovery", "done");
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
        var supervisor = Start(false, "--fake-exit-after-ready", "100");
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
        Start(false);
        await Ready();
        var job = await Done(Submit("sw_query", JobKind.Query, """{"code":"overflow"}"""));
        Assert.Equal(ErrorCode.QueryFailed, job.Result!.Error);
        Assert.Contains("probably overflowed the stack", job.Result.ToJsonString(), StringComparison.Ordinal);
        Assert.Contains(_log.Lines, l => l.Contains("STATUS_STACK_OVERFLOW", StringComparison.Ordinal));
    }

    [Fact]
    public async Task With_the_kill_gated_a_job_past_its_deadline_is_asked_to_stop_and_ends_timeout()
    {
        var supervisor = Start(false);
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
    public async Task With_the_kill_gated_a_job_that_ignores_cancel_runs_on_and_the_worker_lives()
    {
        var supervisor = Start(false, "--fake-ignore-cancel");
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
    public async Task With_the_kill_enabled_a_job_past_its_deadline_kills_the_worker_and_a_new_one_starts()
    {
        var supervisor = Start(true, "--fake-ignore-cancel");
        await Ready();
        var first = supervisor.Snapshot().WorkerPid!.Value;
        var job = await Done(Submit("sw_query", JobKind.Query, """{"code":"hang"}""", new JobDeadlines(200, 600_000)));
        Assert.Equal(ErrorCode.Timeout, job.Result!.Error);
        await FakeWorkers.Until(() => Starts == 2 && supervisor.Snapshot().State == BridgeState.Ready, Wait, "the new worker");
        Assert.NotEqual(first, supervisor.Snapshot().WorkerPid);
        await FakeWorkers.Until(() => ProcessGone(first), Wait, "the killed worker to be gone");
    }

    [Fact]
    public async Task A_worker_that_never_sends_ready_is_a_failed_start()
    {
        var supervisor = Start(FakeWorkers.Options(false, "--fake-starts", StartsFile, "--fake-no-ready") with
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
        var supervisor = Start(FakeWorkers.Options(false, "--fake-starts", StartsFile, "--fake-recovery", "waiting:4000,replaying:300,done") with
        {
            ReadyTimeout = TimeSpan.FromSeconds(3),
        });
        await FakeWorkers.Until(() => supervisor.Snapshot().State == BridgeState.WaitingForSolidWorks, Wait, "waiting_for_solidworks");
        var busy = Submit("sw_feature_tree", JobKind.Tool, """{"file":"a"}""");
        Assert.True(busy.IsDone); // answered at once: waiting can last minutes
        Assert.Contains("a SolidWorks dialog may be waiting", busy.Result!.ToJsonString(), StringComparison.Ordinal);
        await Ready();
        Assert.Equal(1, Starts);
    }

    [Fact]
    public async Task Left_open_answers_busy_at_once_until_Retry_replaces_the_worker()
    {
        var supervisor = Start(false, "--fake-recovery", "left_open", "--fake-attached", "777");
        await FakeWorkers.Until(() => supervisor.Snapshot().State == BridgeState.LeftOpen && supervisor.Snapshot().KitVersion is not null, Wait, "left_open");
        var busy = Submit("sw_feature_tree", JobKind.Tool, """{"file":"a"}""");
        Assert.True(busy.IsDone);
        Assert.Contains("restart SolidWorks", busy.Result!.ToJsonString(), StringComparison.Ordinal);

        supervisor.Retry();
        await FakeWorkers.Until(() => Starts == 2, Wait, "the replacement worker");
        await FakeWorkers.Until(() => supervisor.Snapshot().State == BridgeState.LeftOpen, Wait, "left_open again (the fake replays the same)");
    }

    [Fact]
    public async Task A_recycle_request_replaces_the_worker_once_its_job_is_done()
    {
        var supervisor = Start(false);
        await Ready();
        var first = supervisor.Snapshot().WorkerPid;
        var job = await Done(Submit("sw_query", JobKind.Query, """{"code":"recycle"}"""));
        Assert.Equal(ErrorCode.CompileError, job.Result!.Error);
        await FakeWorkers.Until(() => Starts == 2 && supervisor.Snapshot().State == BridgeState.Ready, Wait, "the replacement");
        Assert.NotEqual(first, supervisor.Snapshot().WorkerPid);
        Assert.True(_log.Has("worker.recycle"));
    }

    [Fact]
    public async Task Stop_asks_the_worker_to_shut_down()
    {
        var supervisor = Start(false);
        await Ready();
        var pid = supervisor.Snapshot().WorkerPid!.Value;
        await supervisor.StopAsync();
        await FakeWorkers.Until(() => ProcessGone(pid), Wait, "the worker to exit");
        Assert.Contains(_log.Lines, l => l.StartsWith("worker.exited code=0", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Closing_the_job_object_ends_a_worker_that_ignores_shutdown()
    {
        var supervisor = Start(false, "--fake-ignore-shutdown");
        await Ready();
        var pid = supervisor.Snapshot().WorkerPid!.Value;
        _job.Dispose();
        await FakeWorkers.Until(() => ProcessGone(pid), Wait, "the job object to end the worker");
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
}
