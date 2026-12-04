using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Watchdog;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Bridge.Tests.Jobs;

/// <summary>
/// Deadlines with a dialog (SPEC/02 §5.3) on a fake clock: suspended while held (the time held added to the current
/// phase), the re-decision at a due kill with a dialog seen (up to 3 s for heartbeats), the 30 s grace after a hold that
/// ends past a deadline, and no suspension for a dialog that holds no call.
/// </summary>
public sealed class DeadlineHoldTests : IDisposable
{
    private static readonly JsonElement NoArguments = JsonDocument.Parse("{}").RootElement.Clone();
    private static readonly SeenDialog Box = new(0x4321, "SOLIDWORKS", "Rebuild errors occurred.", new DateTimeOffset(2026, 11, 19, 10, 0, 0, TimeSpan.Zero));
    private readonly TempFolder _temp = new();
    private readonly FakePort _port = new();
    private readonly MemoryLog _log = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 19, 10, 0, 0, TimeSpan.Zero));
    private readonly JobScheduler _scheduler;

    public DeadlineHoldTests()
    {
        _scheduler = new JobScheduler(_port, _log, null, new ResultCut(Path.Combine(_temp.Path, "results"), null), _time,
            new SchedulerOptions(TimeSpan.FromSeconds(5), TimeSpan.FromHours(1), TimeSpan.FromMilliseconds(250)));
    }

    public void Dispose()
    {
        _scheduler.Dispose();
        _temp.Dispose();
    }

    private Job Submit(int computeMs = 10_000, int openMs = 600_000) =>
        _scheduler.Submit(new JobRequest("s1", "sw_query", JobKind.Query, NoArguments, CallerInfo.Windows, new JobDeadlines(computeMs, openMs), JobResultReader.Client));

    // The deadline check runs every 250 ms: the clock moves in those steps.
    private void Run(TimeSpan span)
    {
        for (var moved = TimeSpan.Zero; moved < span; moved += TimeSpan.FromMilliseconds(250))
            _time.Advance(TimeSpan.FromMilliseconds(250));
    }

    private static HoldState Held => new(Box, true);

    private static HoldState Seen => new(Box, false);

    [Fact]
    public void Snippet_act_and_verification_have_separate_deadlines_and_no_late_value_escapes()
    {
        var job = _scheduler.Submit(new JobRequest("s1", SnippetRequest.Tool, JobKind.Snippet,
            NoArguments, CallerInfo.Windows, new JobDeadlines(100, 600_000), JobResultReader.Client));
        _port.Phase(job.Id, JobPhase.Compiling);
        _time.Advance(TimeSpan.FromSeconds(5));
        _port.Phase(job.Id, JobPhase.Preflighting);
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Empty(_port.Deadlines);
        _port.Phase(job.Id, JobPhase.Acting);
        _time.Advance(TimeSpan.FromMilliseconds(150)); // the watchdog has not sampled this phase yet
        _port.Phase(job.Id, JobPhase.Verifying);
        Assert.True(job.IsVerifying);
        Assert.True(job.IsPastDeadline(_time.GetUtcNow(), out var expired));
        Assert.Contains("acting", expired!, StringComparison.Ordinal);

        _port.Phase(job.Id, JobPhase.Serialising);
        var result = JsonSerializer.SerializeToElement(new string('x', 25_000));
        _port.Result(ResultMessage.Success(job.Id, result, new JobTiming(0, 0, 0, 0)));
        var body = job.Result!.ToJson();
        Assert.Equal("timeout", body["error"]!["code"]!.GetValue<string>());
        Assert.False(body.ContainsKey("value"));
        Assert.False(body.ContainsKey("fullResultPath"));
        Assert.False(body.ContainsKey("contributable"));
    }

    [Theory]
    [InlineData(JobPhase.Preflighting, 600_001, "preflighting")]
    [InlineData(JobPhase.Acting, 101, "acting")]
    public void Watchdog_kill_while_verifying_reports_the_earlier_expired_phase(
        JobPhase phase, int durationMs, string stage)
    {
        var now = _time.GetUtcNow();
        var job = new Job(SwAgent.Core.Jobs.JobId.New(), new JobRequest("s1", SnippetRequest.Tool,
            JobKind.Snippet, NoArguments, CallerInfo.Windows, new JobDeadlines(100, 600_000), JobResultReader.Client), now);
        job.MarkDispatched(now);
        job.EnterPhase(phase, now);
        now = now.AddMilliseconds(durationMs);
        job.EnterPhase(JobPhase.Verifying, now);
        Assert.True(job.IsPastDeadline(now, out var expired));
        job.DeadlineWhat = expired;
        var reply = JobResults.FromWorkerEnd(job, new WorkerEnd(WorkerEndKind.DeadlineKill, -1, "watchdog"));
        var body = reply.ToJson();
        Assert.Equal("timeout", body["error"]!["code"]!.GetValue<string>());
        Assert.Contains(stage, body["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.False(body.ContainsKey("value"));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Extension_deadline_charges_use_the_dialog_evidence_at_the_kill_decision(bool dialog, bool charge)
    {
        var job = _scheduler.Submit(new JobRequest("s1", SnippetRequest.Tool, JobKind.Snippet,
            NoArguments, CallerInfo.Windows, new JobDeadlines(100, 600_000), JobResultReader.Client));
        _port.Phase(job.Id, JobPhase.Acting);
        _port.Hold = dialog ? Seen : HoldState.None;
        Run(TimeSpan.FromSeconds(5));
        Assert.Single(_port.Deadlines);
        _port.Hold = HoldState.None;
        bool? attributed = null;
        _scheduler.WorkerLost += (_, _, acting) => attributed = acting;
        _port.End(new WorkerEnd(WorkerEndKind.DeadlineKill, -1, "deadline"));
        Assert.Equal(charge, attributed);
    }

    [Fact]
    public void Approved_live_restore_has_independent_backup_act_verification_and_compensation_deadlines()
    {
        var now = _time.GetUtcNow();
        var job = new Job(SwAgent.Core.Jobs.JobId.New(), new JobRequest("s1", LivePartWriteRequest.Tool,
            JobKind.Tool, NoArguments, CallerInfo.Windows, new JobDeadlines(30_000, 600_000), JobResultReader.Client), now);
        job.MarkDispatched(now);
        job.EnterPhase(JobPhase.BackingUp, now);
        now += TimeSpan.FromSeconds(25);
        job.EnterPhase(JobPhase.Acting, now);
        now += TimeSpan.FromSeconds(20);
        Assert.False(job.IsPastDeadline(now, out _));
        job.EnterPhase(JobPhase.Verifying, now);
        now += TimeSpan.FromMinutes(9);
        Assert.False(job.IsPastDeadline(now, out _));
        job.EnterPhase(JobPhase.Compensating, now);
        now += TimeSpan.FromMinutes(9);
        Assert.True(job.IsVerifying);
        Assert.False(job.IsPastDeadline(now, out _));
        Assert.True(job.IsPastDeadline(now + TimeSpan.FromMinutes(2), out var expired));
        Assert.Contains("compensating", expired, StringComparison.Ordinal);
    }

    [Fact]
    public void Verification_time_does_not_consume_the_snippet_act_budget()
    {
        var job = _scheduler.Submit(new JobRequest("s1", SnippetRequest.Tool, JobKind.Snippet,
            NoArguments, CallerInfo.Windows, new JobDeadlines(100, 600_000), JobResultReader.Client));
        _port.Phase(job.Id, JobPhase.Preflighting);
        _time.Advance(TimeSpan.FromSeconds(5));
        _port.Phase(job.Id, JobPhase.Acting);
        _time.Advance(TimeSpan.FromMilliseconds(50));
        _port.Phase(job.Id, JobPhase.Verifying);
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Empty(_port.Deadlines);
        _port.Result(ResultMessage.Success(job.Id, JsonSerializer.SerializeToElement(42), new JobTiming(0, 0, 0, 0)));
        Assert.True(job.Result!.ToJson()["contributable"]!.GetValue<bool>());
    }

    [Fact]
    public void Without_a_dialog_the_job_is_killed_at_its_deadline()
    {
        var job = Submit();
        Run(TimeSpan.FromSeconds(9.75));
        Assert.Empty(_port.Deadlines);
        Run(TimeSpan.FromSeconds(0.5));
        Assert.Equal(job.Id, Assert.Single(_port.Deadlines).Id);
    }

    [Fact]
    public void A_held_call_is_not_killed_and_the_time_held_is_added_to_its_deadline()
    {
        var job = Submit();
        Run(TimeSpan.FromSeconds(5));
        _port.Hold = Held;
        Run(TimeSpan.FromSeconds(0.25));
        Assert.Equal(JobStage.WaitingForDialog, job.Stage);
        Assert.Equal(Box, job.HeldDialog);
        Assert.True(_log.Has("job.heldByDialog"));

        Run(TimeSpan.FromMinutes(2)); // far past the 10 s, but held all along
        Assert.Empty(_port.Deadlines);

        _port.Hold = HoldState.None; // answered
        Run(TimeSpan.FromSeconds(0.25));
        Assert.Equal(JobStage.Running, job.Stage);
        Assert.Null(job.HeldDialog);
        Assert.True(_log.Has("job.holdEnded"));
        Run(TimeSpan.FromSeconds(4));
        Assert.Empty(_port.Deadlines); // about 5.25 s of its 10 s used
        Run(TimeSpan.FromSeconds(1.5));
        Assert.Single(_port.Deadlines);
    }

    [Fact]
    public void The_owned_clock_publishes_a_frozen_budget_then_resumes_from_the_adjusted_deadline()
    {
        var job = _scheduler.Submit(new JobRequest("s1", AgentDocumentTools.CleanupAct, JobKind.Tool,
            NoArguments, CallerInfo.Windows, new JobDeadlines(10_000, 600_000) { FollowBridgeClock = true }, JobResultReader.Bridge));
        Run(TimeSpan.FromSeconds(5));
        Assert.False(_port.Clocks.Last().Paused);

        _port.Hold = Held;
        Run(TimeSpan.FromSeconds(0.25));
        var paused = _port.Clocks.Last();
        Assert.Equal(job.Id, paused.JobId);
        Assert.True(paused.Paused);
        var remaining = paused.EffectiveDeadline - paused.SampledAt;
        Assert.Equal(TimeSpan.FromSeconds(4.75), remaining);
        Run(TimeSpan.FromMinutes(2));
        var stillPaused = _port.Clocks.Last();
        Assert.Equal(remaining, stillPaused.EffectiveDeadline - stillPaused.SampledAt);

        _port.Hold = HoldState.None;
        Run(TimeSpan.FromSeconds(0.25));
        var resumed = _port.Clocks.Last();
        Assert.False(resumed.Paused);
        Assert.True(resumed.Revision > stillPaused.Revision);
        Assert.Equal(remaining, resumed.EffectiveDeadline - resumed.SampledAt);
        Assert.Empty(_port.Deadlines);
    }

    [Fact]
    public void The_owned_clock_publishes_grace_after_a_dialog_identified_past_the_deadline()
    {
        var job = _scheduler.Submit(new JobRequest("s1", AgentDocumentTools.CleanupAct, JobKind.Tool,
            NoArguments, CallerInfo.Windows, new JobDeadlines(10_000, 600_000) { FollowBridgeClock = true }, JobResultReader.Bridge));
        _port.Hold = Seen;
        Run(TimeSpan.FromSeconds(11));
        _port.Hold = Held;
        Run(TimeSpan.FromSeconds(5));

        _port.Hold = HoldState.None;
        Run(TimeSpan.FromSeconds(0.25));
        var resumed = _port.Clocks.Last();
        Assert.False(resumed.Paused);
        Assert.Equal(job.GraceUntil, resumed.EffectiveDeadline);
        Assert.Equal(Job.HoldGrace, resumed.EffectiveDeadline - resumed.SampledAt);
        Assert.Empty(_port.Deadlines);
    }

    [Fact]
    public void A_dialog_that_holds_no_call_suspends_nothing_after_the_three_second_wait_for_heartbeats()
    {
        var job = Submit();
        _port.Hold = Seen; // the user's Options box, or another client's: the job loops outside COM
        Run(TimeSpan.FromSeconds(10.25));
        Assert.Empty(_port.Deadlines); // due, but a dialog is up: heartbeats are waited for
        Assert.True(_log.Has("job.deadlineWaitsForHeartbeat"));
        Assert.Equal(JobStage.Running, job.Stage);
        Run(TimeSpan.FromSeconds(2.5));
        Assert.Empty(_port.Deadlines);
        Run(TimeSpan.FromSeconds(0.75));
        Assert.Equal(job.Id, Assert.Single(_port.Deadlines).Id);
        Assert.False(_log.Has("job.heldByDialog"));
    }

    [Fact]
    public void A_dialog_that_closes_during_the_wait_for_heartbeats_ends_the_wait()
    {
        Submit();
        _port.Hold = Seen;
        Run(TimeSpan.FromSeconds(10.5));
        Assert.Empty(_port.Deadlines);
        _port.Hold = HoldState.None;
        Run(TimeSpan.FromSeconds(0.25));
        Assert.Single(_port.Deadlines);
    }

    [Fact]
    public void A_call_that_entered_the_dialog_just_before_its_deadline_is_held_then_gets_thirty_seconds_of_grace()
    {
        var job = Submit();
        _port.Hold = Seen; // the box is up; the heartbeat carrying the call comes a moment later
        Run(TimeSpan.FromSeconds(11));
        Assert.Empty(_port.Deadlines);
        _port.Hold = Held;
        Run(TimeSpan.FromSeconds(0.25));
        Assert.Equal(JobStage.WaitingForDialog, job.Stage);
        Run(TimeSpan.FromMinutes(1));
        Assert.Empty(_port.Deadlines);

        _port.Hold = HoldState.None; // answered, already past the deadline
        Run(TimeSpan.FromSeconds(0.25));
        Assert.NotNull(job.GraceUntil);
        Assert.Contains(_log.Lines, l => l.StartsWith("job.holdEnded", StringComparison.Ordinal) && l.Contains("30 s of grace", StringComparison.Ordinal));
        Run(TimeSpan.FromSeconds(29.5));
        Assert.Empty(_port.Deadlines);
        Run(TimeSpan.FromSeconds(0.75));
        Assert.Single(_port.Deadlines);
    }

    [Fact]
    public void An_open_held_by_a_dialog_gets_the_time_held_on_its_own_deadline()
    {
        var job = Submit(computeMs: 60_000, openMs: 10_000);
        _port.Phase(job.Id, JobPhase.OpeningDocument);
        Run(TimeSpan.FromSeconds(8));
        _port.Hold = Held;
        Run(TimeSpan.FromSeconds(30));
        _port.Hold = HoldState.None;
        Run(TimeSpan.FromSeconds(0.25));
        Assert.Equal(JobStage.OpeningDocument, job.Stage); // its stage comes back
        Run(TimeSpan.FromSeconds(1.25));
        Assert.Empty(_port.Deadlines);
        Run(TimeSpan.FromSeconds(1.25));
        Assert.Contains("opening a document", Assert.Single(_port.Deadlines).What, StringComparison.Ordinal);
    }

    [Fact]
    public void A_new_call_while_one_is_held_gets_sw_modal_dialog_at_once_and_so_does_one_queued_before_the_hold()
    {
        _port.SetAvailability(WorkerAvailability.ReadyNow(_time.GetUtcNow()));
        var running = Submit();
        var queued = Submit();
        _port.SetAvailability(new WorkerAvailability(false, false, "a SolidWorks dialog is waiting: “SOLIDWORKS”", Box.Since) { Dialog = Box });
        Assert.True(queued.IsDone); // at once, not at its 5 s queue wait (SPEC/02 §5.1 row 10)
        Assert.Equal("sw_modal_dialog", queued.Result!.ToJson()["error"]!["code"]!.GetValue<string>());
        Assert.True(_log.Has("job.modalDialog"));
        var refused = Submit();
        Assert.True(refused.IsDone);
        Assert.Equal("sw_modal_dialog", refused.Result!.ToJson()["error"]!["code"]!.GetValue<string>());
        Assert.Equal("Rebuild errors occurred.", refused.Result.ToJson()["error"]!["text"]!.GetValue<string>());
        Assert.False(running.IsDone);
    }

    [Fact]
    public void Worker_progress_lines_and_stage_changes_reach_whoever_follows_the_job()
    {
        var job = Submit();
        var notes = new List<string>();
        using (job.Observe(notes.Add))
        {
            _port.Progress(job.Id, "opening part.SLDPRT");
            _port.Phase(job.Id, JobPhase.OpeningDocument);
            _port.Hold = Held;
            Run(TimeSpan.FromSeconds(0.25));
            _port.Progress(SwAgent.Core.Jobs.JobId.New(), "another job's line");
        }
        _port.Progress(job.Id, "after the follower left");
        Assert.Equal(["opening part.SLDPRT", "opening-document", "waiting-for-dialog: SolidWorks is showing “SOLIDWORKS”: Rebuild errors occurred."], notes);
    }
}
