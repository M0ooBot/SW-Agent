using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Tools;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Bridge.Tests.Jobs;

/// <summary>The job queue (SPEC/01 §5.3) against an in-memory worker.</summary>
public sealed class JobSchedulerTests : IDisposable
{
    private static readonly JsonElement NoArguments = JsonDocument.Parse("{}").RootElement.Clone();
    private readonly TempFolder _temp = new();
    private readonly FakePort _port = new();
    private readonly MemoryLog _log = new();

    public void Dispose() => _temp.Dispose();

    private JobScheduler Scheduler(TimeSpan? queueWait = null, TimeSpan? retention = null, TimeProvider? time = null) => new(
        _port, _log, null, new ResultCut(Path.Combine(_temp.Path, "results"), null), time ?? TimeProvider.System,
        new SchedulerOptions(queueWait ?? TimeSpan.FromSeconds(5), retention ?? TimeSpan.FromHours(1), TimeSpan.FromMilliseconds(20)));

    private static JobRequest Request(string session = "s1", string tool = "sw_feature_tree", JobKind kind = JobKind.Tool, JobDeadlines? deadlines = null) =>
        new(session, tool, kind, NoArguments, CallerInfo.Windows, deadlines ?? new JobDeadlines(30_000, 600_000), JobResultReader.Client);

    private static ResultMessage Rows(SwAgent.Core.Jobs.JobId id) =>
        ResultMessage.Success(id, JsonDocument.Parse("""{"summary":"2 features","columns":["name"],"rows":[["a"],["b"]],"total":2}""").RootElement.Clone(), new JobTiming(0, 10, 1, 12));

    // SPEC/11 §6.1 item 6: a call queued behind a read the worker reported as observed waits for it, up to the read's own deadline plus
    // the margin; behind any other job, an auto read the worker resolved to verified included, it answers sw_busy after the queue wait.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_call_queued_behind_an_observed_read_waits_for_it(bool observed)
    {
        using var scheduler = Scheduler(queueWait: TimeSpan.FromMilliseconds(200));
        var read = scheduler.Submit(Request(tool: SnippetRequest.Tool, kind: JobKind.Snippet));
        await FakeWorkers.Until(() => _port.Sent.Count == 1, TimeSpan.FromSeconds(5), "the read's dispatch");
        if (observed)
            _port.Observed(read.Id);
        var queued = scheduler.Submit(Request(tool: AgentWriteRequest.Tool));
        await Task.Delay(800, TestContext.Current.CancellationToken);
        Assert.Equal(observed, read.RunsObserved);
        Assert.Equal(!observed, queued.IsDone);
        if (!observed)
        {
            Assert.Equal(ErrorCode.SwBusy, queued.Result!.Error);
            return;
        }
        _port.Result(Rows(read.Id));
        await FakeWorkers.Until(() => _port.Sent.Count == 2, TimeSpan.FromSeconds(5), "the queued call's dispatch");
        Assert.False(queued.IsDone);
    }

    [Fact]
    public async Task A_hung_observed_read_holds_the_queue_no_longer_than_its_deadline_and_the_margin()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var scheduler = new JobScheduler(_port, _log, null, new ResultCut(Path.Combine(_temp.Path, "results"), null), clock,
            new SchedulerOptions(TimeSpan.FromSeconds(5), TimeSpan.FromHours(1), TimeSpan.FromHours(1)) { ObservedReadMargin = TimeSpan.FromSeconds(30) });
        var read = scheduler.Submit(Request(tool: SnippetRequest.Tool, kind: JobKind.Snippet, deadlines: new JobDeadlines(60_000, 600_000)));
        await FakeWorkers.Until(() => _port.Sent.Count == 1, TimeSpan.FromSeconds(5), "the read's dispatch");
        _port.Observed(read.Id);
        var queued = scheduler.Submit(Request(tool: AgentWriteRequest.Tool));
        for (var waited = 0; waited < 85; waited += 5)
            clock.Advance(TimeSpan.FromSeconds(5)); // 85 s: inside the read's 60 s deadline and the 30 s margin
        Assert.False(queued.IsDone);
        clock.Advance(TimeSpan.FromSeconds(10)); // 95 s: past both
        await FakeWorkers.Until(() => queued.IsDone, TimeSpan.FromSeconds(5), "the queued call's refusal");
        Assert.Equal(ErrorCode.SwBusy, queued.Result!.Error);
        Assert.False(read.IsDone);
        Assert.Contains(_log.Lines, line => line.Contains("job.waitsForObservedRead", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_call_waiting_behind_an_observed_read_can_be_cancelled()
    {
        using var scheduler = Scheduler(queueWait: TimeSpan.FromMilliseconds(200));
        var read = scheduler.Submit(Request(tool: SnippetRequest.Tool, kind: JobKind.Snippet));
        await FakeWorkers.Until(() => _port.Sent.Count == 1, TimeSpan.FromSeconds(5), "the read's dispatch");
        _port.Observed(read.Id);
        var queued = scheduler.Submit(Request(session: "s2", tool: SnippetRequest.Tool, kind: JobKind.Snippet));
        await Task.Delay(500, TestContext.Current.CancellationToken);
        Assert.False(queued.IsDone);
        Assert.True(scheduler.Cancel(queued.Id, "s2").Ok);
        Assert.True(queued.IsDone);
        Assert.Equal(ErrorCode.Cancelled, queued.Result!.Error);
        _port.Result(Rows(read.Id));
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.Single(_port.Sent);
    }

    [Fact]
    public void Owned_stages_only_renew_for_the_next_planned_start_and_stop_renewing_after_cancellation()
    {
        var time = new FakeTimeProvider();
        using var scheduler = Scheduler(time: time);
        var plan = new OwnedStagePlan([
            new(null, "setup", 1000),
            new(null, "snippet", 600, Starts: 2),
            new("document:fixture", "save", 700),
            new("document:fixture", "verify", 900),
        ]);
        var job = scheduler.Submit(Request(deadlines: new(plan.ComputeMs, 600_000) { FollowBridgeClock = true }) with
        {
            OwnedStagePlan = plan,
        });
        Assert.Equal(0, job.OwnedStage!.Sequence);
        var dispatch = time.GetUtcNow();

        _port.Stage(new(job.Id, null, "snippet", 1));
        time.Advance(TimeSpan.FromMilliseconds(400));
        _port.Stage(new(job.Id, null, "setup", 1));
        var setup = _port.Clocks.Last();
        Assert.Equal(1, setup.StageSeq);
        Assert.Equal(dispatch.AddMilliseconds(1000), setup.EffectiveDeadline);

        time.Advance(TimeSpan.FromMilliseconds(400));
        _port.Stage(new(job.Id, "document:foreign", "save", 2));
        _port.Stage(new(job.Id, "document:fixture", "save", 3));
        Assert.Equal(1, job.OwnedStage!.Sequence);
        _port.Stage(new(job.Id, "document:fixture", "save", 2));
        var save = _port.Clocks.Last();
        Assert.Equal(700, save.StageAllowanceMs);
        Assert.Equal(time.GetUtcNow().AddMilliseconds(700), save.EffectiveDeadline);

        _port.Stage(new(job.Id, null, "snippet", 3));
        _port.Stage(new(job.Id, null, "snippet", 3));
        _port.Stage(new(job.Id, null, "snippet", 4));
        _port.Stage(new(job.Id, null, "snippet", 5));
        _port.Stage(new(job.Id, "document:fixture", "save", 5));
        Assert.Equal(4, job.OwnedStage!.Sequence);
        Assert.Equal(4, _port.Clocks.Last().StageSeq);

        scheduler.Cancel(job.Id, "s1");
        _port.Stage(new(job.Id, "document:fixture", "verify", 5));
        Assert.Equal(4, job.OwnedStage!.Sequence);
        Assert.Contains(job.Id, _port.Cancelled);
        Assert.True(_log.Has("job.stageRefused"));
    }

    [Fact]
    public void A_terminal_worker_loss_records_the_dispatch_guard_before_any_acknowledgement()
    {
        var time = new FakeTimeProvider();
        using var scheduler = Scheduler(time: time);
        var plan = new OwnedStagePlan([new(null, "setup", 1000)]);
        var job = scheduler.Submit(Request(deadlines: new(plan.ComputeMs, 600_000) { FollowBridgeClock = true }) with
        {
            OwnedStagePlan = plan,
        });

        _port.End(new WorkerEnd(WorkerEndKind.DeadlineKill, -1, "setup deadline"));
        _port.Stage(new(job.Id, null, "setup", 1));

        var receipt = job.Receipt(SlotId.User, "preflight", time.GetUtcNow());
        Assert.Equal("setup", receipt.HangGuard!.Name);
        Assert.Equal(0, receipt.HangGuard.Sequence);
        Assert.Equal(1000, receipt.HangGuard.AllowanceMs);
    }

    [Fact]
    public void A_late_stage_message_cannot_hide_a_stage_deadline()
    {
        var time = new FakeTimeProvider();
        using var scheduler = Scheduler(time: time);
        var plan = new OwnedStagePlan([new(null, "setup", 100), new(null, "snippet", 600)]);
        var job = scheduler.Submit(Request(deadlines: new(plan.ComputeMs, 600_000) { FollowBridgeClock = true }) with
        {
            OwnedStagePlan = plan,
        });
        _port.Stage(new(job.Id, null, "setup", 1));
        time.Advance(TimeSpan.FromMilliseconds(120));
        _port.Stage(new(job.Id, null, "snippet", 2));
        Assert.Equal(1, job.OwnedStage!.Sequence);
        Assert.Contains(_port.Deadlines, deadline => deadline.Id == job.Id && deadline.What.Contains("setup", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_worker_that_dies_while_verifying_preserves_findings_and_withholds_value()
    {
        using var scheduler = Scheduler();
        var job = scheduler.Submit(Request(tool: SnippetRequest.Tool, kind: JobKind.Snippet));
        await FakeWorkers.Until(() => _port.Sent.Count == 1, TimeSpan.FromSeconds(5), "snippet dispatch");
        _port.Phase(job.Id, JobPhase.Verifying);
        _port.Finding(job.Id, new JobFinding("inputChanged", "doc:Part1", "The measured input changed."));
        _port.End(new WorkerEnd(WorkerEndKind.DeadlineKill, -1, "verification deadline"));
        var result = job.Result!.ToJson();
        Assert.Equal("verify_incomplete", result["error"]!["code"]!.GetValue<string>());
        Assert.Equal("doc:Part1", result["findings"]![0]!["path"]!.GetValue<string>());
        Assert.False(result.ContainsKey("value"));
        Assert.False(result.ContainsKey("fullResultPath"));
    }

    // Issue #18: the client result cap must not cut protocol data the bridge reads itself, such as a write plan.
    [Fact]
    public async Task Only_a_result_a_client_reads_is_cut_to_the_result_cap()
    {
        using var scheduler = Scheduler();
        var value = JsonSerializer.SerializeToElement(new { agentWritePlan = new { code = new string('"', 20_000) } });
        var bridgeJob = scheduler.Submit(Request(tool: AgentWriteRequest.Tool) with { ResultReader = JobResultReader.Bridge });
        var clientJob = scheduler.Submit(Request(tool: AgentWriteRequest.Tool));
        await FakeWorkers.Until(() => _port.Sent.Count == 1, TimeSpan.FromSeconds(5), "the private job's dispatch");
        _port.Result(ResultMessage.Success(bridgeJob.Id, value, new JobTiming(0, 10, 1, 12)));
        await FakeWorkers.Until(() => _port.Sent.Count == 2, TimeSpan.FromSeconds(5), "the client job's dispatch");
        _port.Result(ResultMessage.Success(clientJob.Id, value, new JobTiming(0, 10, 1, 12)));

        var whole = bridgeJob.Result!.ToJson();
        Assert.False(whole.ContainsKey("truncated"));
        Assert.Equal(20_000, whole["agentWritePlan"]!["code"]!.GetValue<string>().Length);
        var cut = clientJob.Result!;
        Assert.True(cut.ToJsonString().Length <= ResultText.MaxResultChars);
        Assert.True(cut.ToJson()["truncated"]!.GetValue<bool>());
        Assert.False(File.Exists(Path.Combine(_temp.Path, "results", bridgeJob.Id.Value + ".json")));

        // The bridge takes the whole result once; the job then holds only the result within the cap.
        var taken = scheduler.TakeResult(bridgeJob);
        Assert.True(JsonNode.DeepEquals(whole, taken.ToJson()));
        var kept = bridgeJob.Result!;
        Assert.True(kept.ToJsonString().Length <= ResultText.MaxResultChars);
        Assert.Equal(taken.ToJsonString(), File.ReadAllText(kept.ToJson()["fullResultPath"]!.GetValue<string>()));
        Assert.Same(cut, scheduler.TakeResult(clientJob));
        // Review item C: the whole result can be taken once.
        Assert.Throws<InvalidOperationException>(() => scheduler.TakeResult(bridgeJob));
        Assert.EndsWith(bridgeJob.Id.Value + "-worker.json", kept.ToJson()["fullResultPath"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Read_only_handoff_is_announced_once_per_affected_document()
    {
        using var scheduler = Scheduler();
        List<JobFinding> notices = [];
        scheduler.ReadOnlyHandoff += notices.Add;
        var job = scheduler.Submit(Request(tool: SnippetRequest.Tool, kind: JobKind.Snippet));
        await FakeWorkers.Until(() => _port.Sent.Count == 1, TimeSpan.FromSeconds(5), "snippet dispatch");
        var handoff = new JobFinding("leftReadOnly", @"C:\Fixture\Part.sldprt", "SolidWorks still reports read-only.");
        _port.Finding(job.Id, handoff);
        _port.Result(Rows(job.Id) with
        {
            Findings = [handoff, handoff with { Path = handoff.Path.ToLowerInvariant(), Detail = "Repeated report" },
                new JobFinding("outsideScopeUncertain", @"C:\Fixture\Other.sldprt", "Unrelated")],
        });
        Assert.True(job.IsDone);
        Assert.Equal(handoff, Assert.Single(notices));
    }

    [Fact]
    public async Task Worker_death_during_comparison_preserves_the_original_callback_error()
    {
        using var scheduler = Scheduler();
        var job = scheduler.Submit(Request(tool: SnippetRequest.Tool, kind: JobKind.Snippet));
        await FakeWorkers.Until(() => _port.Sent.Count == 1, TimeSpan.FromSeconds(5), "snippet dispatch");
        _port.Finding(job.Id, new("callbackFailed", "", "Callback fault."));
        _port.Phase(job.Id, JobPhase.Verifying, new(ErrorCode.QueryFailed, "Callback fault."));
        _port.End(new WorkerEnd(WorkerEndKind.DeadlineKill, -1, "verification deadline"));
        var result = job.Result!.ToJson();
        Assert.Equal("query_failed", result["error"]!["code"]!.GetValue<string>());
        Assert.Equal("Callback fault.", result["error"]!["message"]!.GetValue<string>());
        Assert.Equal("callbackFailed", result["findings"]![0]!["kind"]!.GetValue<string>());
        Assert.Equal("comparisonInterrupted", result["findings"]![1]!["kind"]!.GetValue<string>());
        Assert.False(result.ContainsKey("value"));
    }

    [Fact]
    public async Task Jobs_go_to_the_worker_one_at_a_time_in_order()
    {
        using var scheduler = Scheduler();
        var first = scheduler.Submit(Request());
        var second = scheduler.Submit(Request());

        await FakeWorkers.Until(() => _port.Sent.Count == 1, TimeSpan.FromSeconds(5), "first dispatch");
        Assert.Equal(first.Id, _port.Sent.Single().JobId);
        Assert.Equal(JobStage.Running, first.Stage);
        Assert.Equal(JobStage.Queued, second.Stage);

        _port.Result(Rows(first.Id));
        await FakeWorkers.Until(() => _port.Sent.Count == 2, TimeSpan.FromSeconds(5), "second dispatch");
        Assert.True(first.IsDone);
        Assert.True(first.Result!.Ok);
        Assert.Equal("2 features", first.Result.ToJson()["summary"]!.GetValue<string>());
        Assert.Equal(2, first.Result.ToJson()["rows"]!.AsArray().Count);
        Assert.Equal(second.Id, _port.Sent.Last().JobId);
        var receipt = first.Receipt(SlotId.User, null, DateTimeOffset.UtcNow);
        Assert.True(receipt.WorkerDispatched);
        Assert.Equal("succeeded", receipt.Outcome);
        Assert.Equal(12, receipt.ExecutionMs);
        Assert.Equal(10, receipt.WorkerRunMs);
    }

    [Fact]
    public async Task A_call_that_cannot_reach_the_worker_in_time_is_sw_busy_naming_the_running_call()
    {
        using var scheduler = Scheduler(queueWait: TimeSpan.FromMilliseconds(200));
        var running = scheduler.Submit(Request(tool: "sw_query", kind: JobKind.Query));
        var waiting = scheduler.Submit(Request(session: "s2"));

        await FakeWorkers.Until(() => waiting.IsDone, TimeSpan.FromSeconds(5), "the queue wait to expire");
        var error = waiting.Result!.ToJson()["error"]!;
        Assert.Equal("sw_busy", error["code"]!.GetValue<string>());
        Assert.Contains(running.Id.Value, error["what"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.NotNull(error["since"]);
        Assert.False(running.IsDone);
        Assert.Single(_port.Sent);
        var receipt = waiting.Receipt(SlotId.User, null, DateTimeOffset.UtcNow);
        Assert.Equal(waiting.Id.Value, receipt.JobId);
        Assert.Equal("sw_busy", receipt.Outcome);
        Assert.False(receipt.WorkerDispatched);
        Assert.Null(receipt.ExecutionMs);
        Assert.True(receipt.QueueWaitMs > 0);
        var holder = receipt.BlockedBy!;
        Assert.Equal(("job", running.Id.Value, "sw_query", "running", AgentSession.SessionRef("s1")),
            (holder.Kind, holder.JobId, holder.Tool, holder.Stage, holder.Session));
        Assert.Null(holder.Caller); // no origin: the bridge does not know the owner's caller kind
        Assert.DoesNotContain("s1", receipt.ToJson().ToJsonString(), StringComparison.Ordinal);
        Assert.Null(holder.ChangeId);
        Assert.Equal(running.DispatchedAt, holder.Since);
        Assert.Equal(running.Id.Value, receipt.ToJson()["blockedBy"]!["jobId"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_refusal_behind_a_change_job_names_the_change_its_public_tool_and_owner()
    {
        using var scheduler = Scheduler(queueWait: TimeSpan.FromMilliseconds(200));
        var running = scheduler.Submit(Request() with
        {
            Durable = new("c_01TESTCHANGE0000000000000000", "sw_run_snippet"),
            Origin = new("Codex", CallerPlatform.Wsl),
        });
        var waiting = scheduler.Submit(Request(session: "s2"));

        await FakeWorkers.Until(() => waiting.IsDone, TimeSpan.FromSeconds(5), "the queue wait to expire");
        var holder = waiting.BlockedBy!;
        Assert.Equal(running.Id.Value, holder.JobId);
        Assert.Equal("c_01TESTCHANGE0000000000000000", holder.ChangeId);
        Assert.Equal("sw_run_snippet", holder.Tool);
        Assert.Equal("sw_feature_tree", holder.WorkerTool);
        Assert.Equal(("Codex", "wsl"), (holder.Agent, holder.Caller));
        var json = waiting.Receipt(SlotId.User, null, DateTimeOffset.UtcNow).ToJson()["blockedBy"]!;
        Assert.Equal("sw_feature_tree", json["workerTool"]!.GetValue<string>());
        Assert.Null(json["what"]);
    }

    [Fact]
    public async Task The_queue_view_lists_the_running_job_and_a_bounded_queue_in_dispatch_order()
    {
        using var scheduler = Scheduler();
        var first = scheduler.Submit(Request());
        var second = scheduler.Submit(Request(session: "s2"));
        var third = scheduler.Submit(Request(session: "s3"));
        await FakeWorkers.Until(() => _port.Sent.Count == 1, TimeSpan.FromSeconds(5), "first dispatch");

        var view = scheduler.Queue(1);
        Assert.Same(first, view.Running);
        Assert.Same(second, Assert.Single(view.Waiting));
        Assert.Equal(2, view.WaitingCount);
        Assert.Equal([second, third], scheduler.Queue(10).Waiting);
        Assert.Throws<ArgumentOutOfRangeException>(() => scheduler.Queue(-1));
    }

    [Fact]
    public async Task A_waitable_worker_that_becomes_ready_within_the_wait_takes_the_call()
    {
        _port.SetAvailability(new WorkerAvailability(false, true, "the SolidWorks worker is starting", DateTimeOffset.UtcNow));
        using var scheduler = Scheduler(queueWait: TimeSpan.FromSeconds(5));
        var job = scheduler.Submit(Request());
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Empty(_port.Sent);

        _port.SetAvailability(WorkerAvailability.ReadyNow(DateTimeOffset.UtcNow));
        await FakeWorkers.Until(() => _port.Sent.Count == 1, TimeSpan.FromSeconds(5), "dispatch once ready");
        Assert.Equal(job.Id, _port.Sent.Single().JobId);
    }

    [Fact]
    public void A_worker_that_cannot_come_back_by_itself_answers_sw_busy_at_once()
    {
        var since = DateTimeOffset.UtcNow.AddMinutes(-3);
        _port.SetAvailability(new WorkerAvailability(false, false, "worker failed to start", since));
        using var scheduler = Scheduler();
        var job = scheduler.Submit(Request());

        Assert.True(job.IsDone);
        var error = job.Result!.ToJson()["error"]!;
        Assert.Equal("sw_busy", error["code"]!.GetValue<string>());
        Assert.Equal("worker failed to start", error["what"]!.GetValue<string>());
        Assert.Equal(since, DateTimeOffset.Parse(error["since"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture));
        var receipt = job.Receipt(SlotId.User, null, DateTimeOffset.UtcNow);
        Assert.False(receipt.WorkerDispatched);
        Assert.Equal(0, receipt.QueueWaitMs);
        Assert.Null(receipt.ExecutionMs);
        Assert.Equal(("worker", "worker failed to start", since), (receipt.BlockedBy!.Kind, receipt.BlockedBy.What, receipt.BlockedBy.Since));
        Assert.True(receipt.BlockedBy.ElapsedMs >= 180_000);
        Assert.Null(receipt.BlockedBy.JobId);
    }

    [Fact]
    public async Task Cancel_is_for_the_owner_removes_a_queued_call_and_asks_the_worker_for_a_running_one()
    {
        using var scheduler = Scheduler();
        var running = scheduler.Submit(Request());
        var queued = scheduler.Submit(Request());
        await FakeWorkers.Until(() => _port.Sent.Count == 1, TimeSpan.FromSeconds(5), "dispatch");

        Assert.Equal(ErrorCode.NotOwner, scheduler.Cancel(running.Id, "s2").Error);
        Assert.Equal(ErrorCode.NotFound, scheduler.Cancel(SwAgent.Core.Jobs.JobId.New(), "s1").Error);

        Assert.True(scheduler.Cancel(queued.Id, "s1").Ok);
        Assert.True(queued.IsDone);
        Assert.Equal(ErrorCode.Cancelled, queued.Result!.Error);
        var cancelled = queued.Receipt(SlotId.User, null, DateTimeOffset.UtcNow);
        Assert.False(cancelled.WorkerDispatched);
        Assert.Null(cancelled.ExecutionMs);
        Assert.Equal("cancelled", cancelled.Outcome);

        Assert.True(scheduler.Cancel(running.Id, "s1").Ok);
        Assert.Equal(running.Id, _port.Cancelled.Single());
        _port.Result(ResultMessage.Failure(running.Id, new JobError(ErrorCode.Cancelled, "The job was cancelled."), JobTiming.Zero));
        await FakeWorkers.Until(() => running.IsDone, TimeSpan.FromSeconds(5), "the cancelled result");
        Assert.Equal(ErrorCode.Cancelled, running.Result!.Error);
        Assert.True(scheduler.Cancel(running.Id, "s1").Ok); // already finished: nothing to do
    }

    [Fact]
    public async Task A_deadline_is_reported_once_and_a_job_stopped_for_it_ends_timeout()
    {
        using var scheduler = Scheduler();
        var job = scheduler.Submit(Request(tool: "sw_query", kind: JobKind.Query, deadlines: new JobDeadlines(150, 600_000)));
        await FakeWorkers.Until(() => !_port.Deadlines.IsEmpty, TimeSpan.FromSeconds(5), "the deadline");
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Single(_port.Deadlines);
        Assert.Equal(job.Id, _port.Deadlines.Single().Id);
        Assert.Contains("deadline", _port.Deadlines.Single().What, StringComparison.Ordinal);

        // With the kill gated the port asks the job to cancel; the cancelled answer is a timeout.
        _port.Result(ResultMessage.Failure(job.Id, new JobError(ErrorCode.Cancelled, "The job was cancelled."), JobTiming.Zero));
        await FakeWorkers.Until(() => job.IsDone, TimeSpan.FromSeconds(5), "the result");
        Assert.Equal(ErrorCode.Timeout, job.Result!.Error);
    }

    [Fact]
    public async Task Time_opening_a_document_does_not_count_against_the_compute_deadline()
    {
        using var scheduler = Scheduler();
        var job = scheduler.Submit(Request(deadlines: new JobDeadlines(300, 5_000)));
        await FakeWorkers.Until(() => _port.Sent.Count == 1, TimeSpan.FromSeconds(5), "dispatch");
        _port.Phase(job.Id, JobPhase.OpeningDocument);
        await Task.Delay(700, TestContext.Current.CancellationToken);
        Assert.Empty(_port.Deadlines);
        Assert.Equal(JobStage.OpeningDocument, job.Stage);

        _port.Phase(job.Id, JobPhase.Running);
        await FakeWorkers.Until(() => !_port.Deadlines.IsEmpty, TimeSpan.FromSeconds(5), "the compute deadline");
    }

    [Fact]
    public async Task An_open_past_its_own_deadline_is_reported()
    {
        using var scheduler = Scheduler();
        var job = scheduler.Submit(Request(deadlines: new JobDeadlines(60_000, 200)));
        await FakeWorkers.Until(() => _port.Sent.Count == 1, TimeSpan.FromSeconds(5), "dispatch");
        _port.Phase(job.Id, JobPhase.OpeningDocument);
        await FakeWorkers.Until(() => !_port.Deadlines.IsEmpty, TimeSpan.FromSeconds(5), "the open deadline");
        Assert.Contains("opening a document", _port.Deadlines.Single().What, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_worker_that_ends_mid_query_with_a_stack_overflow_says_so()
    {
        using var scheduler = Scheduler();
        var job = scheduler.Submit(Request(tool: "sw_query", kind: JobKind.Query));
        await FakeWorkers.Until(() => _port.Sent.Count == 1, TimeSpan.FromSeconds(5), "dispatch");
        _port.End(new WorkerEnd(WorkerEndKind.Exited, WorkerEnd.StackOverflowExitCode, "it exited"));

        Assert.True(job.IsDone);
        Assert.Equal(ErrorCode.QueryFailed, job.Result!.Error);
        Assert.Contains("probably overflowed the stack", job.Result.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_deadline_kill_ends_the_job_timeout_and_a_crash_ends_it_with_the_exit_code()
    {
        using var scheduler = Scheduler();
        var killed = scheduler.Submit(Request());
        await FakeWorkers.Until(() => _port.Sent.Count == 1, TimeSpan.FromSeconds(5), "dispatch");
        _port.End(new WorkerEnd(WorkerEndKind.DeadlineKill, -1, "killed"));
        Assert.Equal(ErrorCode.Timeout, killed.Result!.Error);

        var crashed = scheduler.Submit(Request());
        await FakeWorkers.Until(() => _port.Sent.Count == 2, TimeSpan.FromSeconds(5), "dispatch");
        _port.End(new WorkerEnd(WorkerEndKind.Exited, 3, "it exited"));
        Assert.Equal(ErrorCode.QueryFailed, crashed.Result!.Error);
        Assert.Contains("0x00000003", crashed.Result.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_job_the_worker_could_not_take_goes_back_to_the_head_of_the_queue()
    {
        _port.RefuseSends = true;
        using var scheduler = Scheduler();
        var job = scheduler.Submit(Request());
        await FakeWorkers.Until(() => _log.Has("job.requeued"), TimeSpan.FromSeconds(5), "the requeue");
        Assert.Equal(JobStage.Queued, job.Stage);
        Assert.False(job.Receipt(SlotId.User, null, DateTimeOffset.UtcNow).WorkerDispatched);

        _port.RefuseSends = false;
        _port.SetAvailability(WorkerAvailability.ReadyNow(DateTimeOffset.UtcNow));
        await FakeWorkers.Until(() => _port.Sent.Count == 1, TimeSpan.FromSeconds(5), "dispatch");
    }

    [Fact]
    public void A_failed_durable_registration_never_exposes_the_job_to_the_worker()
    {
        using var scheduler = Scheduler();
        Assert.Throws<IOException>(() => scheduler.Submit(Request(), _ => throw new IOException("Cannot write change record.")));
        Assert.True(scheduler.IsIdle);
        Assert.Empty(_port.Sent);
    }

    [Fact]
    public void A_worker_refusal_carries_no_execution_even_after_successful_pipe_write()
    {
        _port.WriteRun = _ => Task.FromResult(true);
        using var scheduler = Scheduler();
        var job = scheduler.Submit(Request());
        _port.Phase(job.Id, JobPhase.Compiling);
        _port.Phase(job.Id, JobPhase.Running);
        var pending = job.Receipt(SlotId.User, null, DateTimeOffset.UtcNow);
        Assert.False(pending.WorkerDispatched);
        Assert.Null(pending.ExecutionMs);
        Assert.Equal("pending", pending.Outcome);

        _port.Result(ResultMessage.Failure(job.Id, new JobError(ErrorCode.SwBusy, "A recovery is running."), JobTiming.Zero)
            with { ExecutionSkipped = true });
        var receipt = job.Receipt(SlotId.User, null, DateTimeOffset.UtcNow);
        Assert.False(receipt.WorkerDispatched);
        Assert.Null(receipt.ExecutionMs);
        Assert.Equal("sw_busy", receipt.Outcome);
    }

    [Fact]
    public void A_compile_failure_without_execution_start_has_no_execution_time()
    {
        _port.WriteRun = _ => Task.FromResult(true);
        using var scheduler = Scheduler();
        var job = scheduler.Submit(Request());
        _port.Phase(job.Id, JobPhase.Compiling);
        _port.Result(ResultMessage.Failure(job.Id, new JobError(ErrorCode.CompileError, "The query did not compile."),
            new JobTiming(5, 0, 0, 6)));

        var receipt = job.Receipt(SlotId.User, null, DateTimeOffset.UtcNow);
        Assert.False(receipt.WorkerDispatched);
        Assert.Null(receipt.ExecutionMs);
        Assert.Equal("compile_error", receipt.Outcome);
    }

    [Fact]
    public void Compilation_does_not_extend_the_queue_wait_and_execution_start_confirms_dispatch()
    {
        var clock = new FakeTimeProvider();
        _port.WriteRun = _ => Task.FromResult(true);
        using var scheduler = Scheduler(time: clock);
        var blocker = scheduler.Submit(Request());
        _port.Start(blocker.Id);
        var job = scheduler.Submit(Request());
        clock.Advance(TimeSpan.FromMilliseconds(700));
        _port.Result(Rows(blocker.Id));

        _port.Phase(job.Id, JobPhase.Compiling);
        clock.Advance(TimeSpan.FromMilliseconds(2000));
        var compiling = job.Receipt(SlotId.User, null, clock.GetUtcNow());
        Assert.False(compiling.WorkerDispatched);
        Assert.Null(compiling.ExecutionMs);
        Assert.Equal(700L, compiling.QueueWaitMs);

        _port.Phase(job.Id, JobPhase.Running);
        _port.Start(job.Id);
        clock.Advance(TimeSpan.FromMilliseconds(1000));
        var pending = job.Receipt(SlotId.User, null, clock.GetUtcNow());
        Assert.True(pending.WorkerDispatched);
        Assert.Equal(3000L, pending.ExecutionMs);
        Assert.Equal(700L, pending.QueueWaitMs);
        Assert.Equal("pending", pending.Outcome);

        _port.Result(Rows(job.Id) with { Timing = new JobTiming(2000, 999, 1, 3000) });
        var receipt = job.Receipt(SlotId.User, null, clock.GetUtcNow());
        Assert.True(receipt.WorkerDispatched);
        Assert.Equal(700L, receipt.QueueWaitMs);
        Assert.Equal(3000L, receipt.ExecutionMs);
        Assert.Equal(999L, receipt.WorkerRunMs);
        Assert.Equal("succeeded", receipt.Outcome);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Worker_loss_before_the_pipe_write_completes_uses_worker_evidence(bool started)
    {
        var send = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _port.WriteRun = _ => send.Task;
        using var scheduler = Scheduler();
        var job = scheduler.Submit(Request());
        if (started)
            _port.Start(job.Id);
        _port.End(new WorkerEnd(WorkerEndKind.Exited, 1, "crashed"));
        var receipt = job.Receipt(SlotId.User, null, DateTimeOffset.UtcNow);
        Assert.Equal(started ? true : (bool?)null, receipt.WorkerDispatched);
        Assert.Equal(started, receipt.ExecutionMs.HasValue);
        Assert.Equal("query_failed", receipt.Outcome);
        send.SetResult(true);
        await send.Task;
    }

    [Fact]
    public void Failed_pipe_write_has_unknown_dispatch_and_is_not_retried()
    {
        _port.WriteRun = _ => Task.FromResult(false);
        using var scheduler = Scheduler();
        var job = scheduler.Submit(Request());
        var receipt = job.Receipt(SlotId.User, null, DateTimeOffset.UtcNow);
        Assert.True(scheduler.IsIdle);
        Assert.Equal("sw_lost", receipt.Outcome);
        Assert.Null(receipt.WorkerDispatched);
        Assert.Null(receipt.ExecutionMs);
    }

    [Fact]
    public async Task Finished_jobs_are_kept_for_the_retention_time_only()
    {
        using var scheduler = Scheduler(retention: TimeSpan.FromMilliseconds(200));
        var job = scheduler.Submit(Request());
        await FakeWorkers.Until(() => _port.Sent.Count == 1, TimeSpan.FromSeconds(5), "dispatch");
        _port.Result(Rows(job.Id));
        Assert.Same(job, scheduler.Find(job.Id));
        await Task.Delay(400, TestContext.Current.CancellationToken);
        Assert.Null(scheduler.Find(job.Id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Hidden_open_findings_survive_the_worker_wire_and_job_result(bool succeeds)
    {
        using var scheduler = Scheduler();
        var job = scheduler.Submit(Request() with { Caller = CallerInfo.Wsl("Ubuntu") });
        await FakeWorkers.Until(() => _port.Sent.Count == 1, TimeSpan.FromSeconds(5), "dispatch");
        var message = (succeeds ? Rows(job.Id) : ResultMessage.Failure(job.Id,
            new JobError(ErrorCode.Cancelled, "Cancelled."), JobTiming.Zero)) with
        {
            Findings = [new("madeWritable", @"C:\Work\part.SLDPRT", "Returned writable.")],
        };
        _port.Result(Assert.IsType<ResultMessage>(IpcSerializer.Deserialize(IpcSerializer.Serialize(message))));

        var json = job.Result!.ToJson();
        var findings = json["findings"]!.AsArray();
        var finding = Assert.Single(findings);
        Assert.Equal(succeeds, json["ok"]!.GetValue<bool>());
        Assert.Equal("madeWritable", finding!["kind"]!.GetValue<string>());
        Assert.Equal("/mnt/c/Work/part.SLDPRT", finding["path"]!.GetValue<string>());
        Assert.Equal("Returned writable.", finding["detail"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_truncated_worker_result_names_its_file_for_the_caller()
    {
        using var scheduler = Scheduler();
        var job = scheduler.Submit(Request() with { Caller = CallerInfo.Wsl("Ubuntu") });
        await FakeWorkers.Until(() => _port.Sent.Count == 1, TimeSpan.FromSeconds(5), "dispatch");
        _port.Result(ResultMessage.Success(job.Id, JsonDocument.Parse("""{"summary":"many","columns":["a"],"rows":[[1]],"total":900}""").RootElement.Clone(), JobTiming.Zero, @"C:\Users\me\AppData\Local\SwAgentData\results\x.json"));
        var json = job.Result!.ToJson();
        Assert.True(json["truncated"]!.GetValue<bool>());
        Assert.Equal("/mnt/c/Users/me/AppData/Local/SwAgentData/results/x.json", json["fullResultPath"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_query_list_cut_by_the_worker_says_it_shows_the_first_items()
    {
        using var scheduler = Scheduler();
        var job = scheduler.Submit(Request(tool: "sw_query", kind: JobKind.Query));
        await FakeWorkers.Until(() => _port.Sent.Count == 1, TimeSpan.FromSeconds(5), "dispatch");
        _port.Result(ResultMessage.Success(job.Id, JsonDocument.Parse("[1,2,3]").RootElement.Clone(), JobTiming.Zero, @"C:\Users\me\AppData\Local\SwAgentData\results\q.json"));

        var json = job.Result!.ToJson();

        Assert.Equal(
            "The query returned a list; its first 3 items are shown. Cut to the 20,000-character cap; the whole result is at fullResultPath.",
            json["summary"]!.GetValue<string>());
        Assert.Equal(3, json["value"]!.AsArray().Count);
        Assert.True(json["truncated"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_query_list_that_was_not_cut_gives_its_length()
    {
        using var scheduler = Scheduler();
        var job = scheduler.Submit(Request(tool: "sw_query", kind: JobKind.Query));
        await FakeWorkers.Until(() => _port.Sent.Count == 1, TimeSpan.FromSeconds(5), "dispatch");
        _port.Result(ResultMessage.Success(job.Id, JsonDocument.Parse("[1,2,3]").RootElement.Clone(), JobTiming.Zero));

        Assert.Equal("The query returned a list of 3 items.", job.Result!.ToJson()["summary"]!.GetValue<string>());
    }
}
