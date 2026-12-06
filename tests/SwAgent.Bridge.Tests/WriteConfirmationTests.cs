using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Tests.Pipes;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Worker;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Tests.Shared;
using Xunit;

namespace SwAgent.Bridge.Tests;

public sealed class WriteConfirmationTests
{
    private static readonly string[] ExportTargets = [@"C:\Work\sample.SLDPRT"];

    [Theory]
    [InlineData(null, null)]
    [InlineData(" \r\n\u202E ", null)]
    [InlineData("Claude\r\n Code\u2028\u2029\u202E", "Claude Code")]
    public void Approval_labels_use_initialized_client_names_and_keep_the_hello_session_owner(string? name, string? expected)
    {
        var session = new AgentSession("owner", CallerInfo.Windows, "0.1.0", name);
        // Without a client name the label names the session by its digest, never by the id that authenticates it.
        Assert.Equal(expected ?? "SW-Agent shim 0.1.0 · session " + AgentSession.SessionRef("owner"), session.DisplayClient);
        Assert.Matches("^s-[0-9a-f]{12}$", AgentSession.SessionRef("owner"));
        Assert.Equal("owner", session.SessionId);
    }

    [Fact]
    public async Task Reads_keep_running_and_report_the_declared_overlap_at_admission()
    {
        var presenter = new FakePresenter();
        await using var bridge = await Ready(presenter, []);
        await using var owner = await bridge.ConnectAsync();
        await using var reader = await bridge.ConnectAsync();
        var id = await Start(owner);
        await presenter.Shown.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        var (same, sameError) = await reader.CallAsync("sw_feature_tree", new { file = ExportTargets[0] });
        var other = Path.Combine(@"C:\Elsewhere", Path.GetFileName(ExportTargets[0]));
        var (different, differentError) = await reader.CallAsync("sw_feature_tree", new { file = other });
        Assert.False(sameError, same.ToJsonString());
        Assert.False(differentError, different.ToJsonString());
        Assert.Equal(id, same["writeOverlap"]?["changeId"]?.GetValue<string>());
        Assert.Equal("confirming", same["writeOverlap"]?["stage"]?.GetValue<string>());
        Assert.Equal("declared", same["writeOverlap"]?["scope"]?.GetValue<string>());
        Assert.Null(different["writeOverlap"]);
        Assert.Equal(ChangeStage.Confirming, bridge.Host.Changes.Find(id)!.Stage);
        var (confirming, _) = await owner.CallAsync("sw_change", new { id, waitSeconds = 0 });
        var changeQueue = confirming["queueReceipt"]!.AsObject();
        Assert.Equal(id, changeQueue["changeId"]!.GetValue<string>());
        Assert.Equal("pending", changeQueue["outcome"]!.GetValue<string>());
        var preflight = Assert.Single(changeQueue["jobs"]!.AsArray())!;
        Assert.Equal("preflight", preflight["changeStage"]!.GetValue<string>());
        Assert.Equal("succeeded", preflight["outcome"]!.GetValue<string>());
        Assert.Equal(preflight["executionMs"]!.GetValue<long>(), changeQueue["executionMs"]!.GetValue<long>());

        var (blocked, blockedError) = await reader.CallAsync("sw_undo_change", new { changeId = id });
        Assert.True(blockedError, blocked.ToJsonString());
        Assert.Equal("write_busy", blocked["queueReceipt"]?["outcome"]?.GetValue<string>());
        Assert.False(blocked["queueReceipt"]!["workerDispatched"]!.GetValue<bool>());
        Assert.Null(blocked["queueReceipt"]!["executionMs"]);

        var (opaque, opaqueError) = await reader.CallAsync("sw_query", new { code = "sleep:650" });
        Assert.False(opaqueError, opaque.ToJsonString());
        Assert.True(opaque["pending"]!.GetValue<bool>());
        Assert.Equal("unknown", opaque["writeOverlap"]?["scope"]?.GetValue<string>());
        Assert.Equal(id, opaque["writeOverlap"]?["changeId"]?.GetValue<string>());
        Assert.Equal("pending", opaque["queueReceipt"]?["outcome"]?.GetValue<string>());
        Assert.Equal(opaque["id"]!.GetValue<string>(), opaque["queueReceipt"]?["jobId"]?.GetValue<string>());

        presenter.Response.SetResult(false);
        _ = await Poll(owner, id, terminal: true);
        var completed = await Poll(reader, opaque["id"]!.GetValue<string>(), terminal: true);
        Assert.True(JsonNode.DeepEquals(opaque["writeOverlap"], completed["writeOverlap"]));
        Assert.Equal("succeeded", completed["queueReceipt"]?["outcome"]?.GetValue<string>());
        Assert.Equal(opaque["queueReceipt"]?["jobId"]?.GetValue<string>(), completed["queueReceipt"]?["jobId"]?.GetValue<string>());
        var (after, afterError) = await reader.CallAsync("sw_feature_tree", new { file = ExportTargets[0] });
        Assert.False(afterError, after.ToJsonString());
        Assert.Null(after["writeOverlap"]);
    }

    [Fact]
    public async Task The_monitor_and_status_file_show_an_approval_alongside_an_attributed_study_write()
    {
        var presenter = new FakePresenter();
        await using var bridge = await Ready(presenter, []);
        await using var owner = await bridge.ConnectAsync("owner", clientName: "Claude Code");
        var id = await Start(owner);
        var ct = TestContext.Current.CancellationToken;
        await presenter.Shown.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var pendingStage = bridge.Host.Changes.Find(id)!.Stages[^1];
        var jobId = JobId.New();
        var study = bridge.Host.StudyChanges;
        var service = new ServiceJobAttribution("Study App", "owner", "study-001", jobId.Value);
        Assert.True(study.TryAdmit(new ChangeOwner("service:" + jobId.Value, "Study App", service, jobId),
            new ChangeInstance(5555, DateTimeOffset.UtcNow), ServiceProtocol.RebuildStudyVariant,
            "Study write", JsonSerializer.SerializeToElement(new { }), out var record, ChangePolicy.Admitted(SafetyMode.Guarded), "c_" + jobId.Value[2..]));
        study.Advance(record.Id, ChangeStage.Queued, ChangeStage.Preflight);
        study.Advance(record.Id, ChangeStage.Preflight, ChangeStage.Backup);
        study.Advance(record.Id, ChangeStage.Backup, ChangeStage.Acting);

        await using var monitor = await MonitorPipeTests.ConnectAsync(bridge);
        using var reader = new StreamReader(monitor, leaveOpen: true);
        var snapshot = await MonitorPipeTests.ReadAsync(reader);
        while (snapshot.State?.Slots[1].CurrentWrite?.Stage != "acting")
            snapshot = await MonitorPipeTests.ReadAsync(reader);
        var current = Assert.IsType<MonitorWrite>(snapshot.State.Slots[0].CurrentWrite);
        Assert.Equal(current, Assert.Single(snapshot.State.PendingConfirmations));
        Assert.Equal((id, "owner", "confirming", pendingStage.At), (current.ChangeId, current.SessionId, current.Stage, current.Since));
        var studyWrite = Assert.IsType<MonitorWrite>(snapshot.State.Slots[1].CurrentWrite);
        Assert.Equal(new MonitorService("Study App", "study-001", "owner", jobId.Value), studyWrite.Service);

        await FakeWorkers.Until(() =>
        {
            var status = StatusJsonFile.Read(bridge.DataRoot.StatusJsonPath);
            return status?["pendingConfirmation"]?["changeId"]?.GetValue<string>() == id &&
                status["currentWrite"]?["changeId"]?.GetValue<string>() == id &&
                status["writeChange"]?["changeId"]?.GetValue<string>() == id &&
                status["studyWriteChange"]?["changeId"]?.GetValue<string>() == record.Id;
        }, TimeSpan.FromSeconds(5), "the matching status file write");

        await monitor.DisposeAsync();
        presenter.Response.SetResult(false);
        _ = await Poll(owner, id, terminal: true);
        await FakeWorkers.Until(() =>
        {
            var status = StatusJsonFile.Read(bridge.DataRoot.StatusJsonPath);
            return status is not null && status["pendingConfirmation"] is null &&
                status["currentWrite"]?["changeId"]?.GetValue<string>() == record.Id;
        }, TimeSpan.FromSeconds(5), "the study-only status after resolving the user approval");
    }

    // #57: the worker gave up waiting for a boundary reply the bridge had already made durable, so the job failed while the record
    // said Acting (a recovery restored files the worker never touched) or Verifying (verify_incomplete). The worker now waits for
    // the decision, however late its reply.
    [Theory]
    [InlineData(WriteBoundaryStage.Acting)]
    [InlineData(WriteBoundaryStage.Verifying)]
    public async Task A_boundary_reply_that_arrives_after_its_deadline_leaves_the_record_and_the_result_in_agreement(WriteBoundaryStage slow)
    {
        var presenter = new FakePresenter();
        await using var bridge = await Ready(presenter, ["--fake-boundary-deadline-ms", "1000"]);
        HoldBoundary(bridge, slow, before: TimeSpan.Zero, after: TimeSpan.FromSeconds(3));
        var (final, durable) = await ApproveAndFinish(bridge, presenter);
        Assert.True(final["ok"]!.GetValue<bool>(), $"record stages: {Stages(durable)}; result: {final.ToJsonString()}");
        Assert.Equal(1, durable.Stages.Count(step => step.Stage == ChangeStage.Acting));
        Assert.Equal(1, durable.Stages.Count(step => step.Stage == ChangeStage.Verifying));
        Assert.Equal(ChangeStage.Done, durable.Stage);
    }

    [Fact]
    public async Task An_acting_boundary_not_decided_by_its_deadline_is_refused_and_neither_side_crosses_it()
    {
        var presenter = new FakePresenter();
        await using var bridge = await Ready(presenter, ["--fake-boundary-deadline-ms", "500"]);
        HoldBoundary(bridge, WriteBoundaryStage.Acting, before: TimeSpan.FromMilliseconds(1500), after: TimeSpan.Zero);
        var (final, durable) = await ApproveAndFinish(bridge, presenter);
        Assert.False(final["ok"]!.GetValue<bool>(), final.ToJsonString());
        Assert.DoesNotContain(durable.Stages, step => step.Stage == ChangeStage.Acting);
        Assert.Equal(ChangeStage.Done, durable.Stage);
        Assert.Contains("did not decide the acting boundary within 0.5 s", final.ToJsonString(), StringComparison.Ordinal);
        Assert.Contains(bridge.Log.Lines, line => line.StartsWith($"write.boundary {durable.Id} Acting refused", StringComparison.Ordinal));
        // Nothing was touched, so nothing is recovered.
        Assert.Equal("preflight_failed", final["error"]!["code"]!.GetValue<string>());
        Assert.DoesNotContain(durable.Stages, step => step.Stage is ChangeStage.NeedsRecovery or ChangeStage.RestorePending);
        Assert.Equal(2, final["queueReceipt"]!["jobs"]!.AsArray().Count);
    }

    // The act has already happened: refusing a late verifying boundary would roll back a correct, approved write.
    [Fact]
    public async Task A_late_verifying_boundary_is_committed_and_the_act_is_not_rolled_back()
    {
        var presenter = new FakePresenter();
        await using var bridge = await Ready(presenter, ["--fake-boundary-deadline-ms", "500"]);
        HoldBoundary(bridge, WriteBoundaryStage.Verifying, before: TimeSpan.FromMilliseconds(1500), after: TimeSpan.Zero);
        var (final, durable) = await ApproveAndFinish(bridge, presenter);
        Assert.True(final["ok"]!.GetValue<bool>(), $"record stages: {Stages(durable)}; result: {final.ToJsonString()}");
        Assert.Equal(1, durable.Stages.Count(step => step.Stage == ChangeStage.Verifying));
        Assert.DoesNotContain(durable.Stages, step => step.Stage is ChangeStage.NeedsRecovery or ChangeStage.RestorePending);
        Assert.Equal(ChangeStage.Done, durable.Stage);
        Assert.Contains(bridge.Log.Lines, line => line.StartsWith($"write.boundary {durable.Id} Verifying committed", StringComparison.Ordinal));
    }

    // A failure after the durable write (here a status listener) must not turn the commit into a refusal: the record says
    // Acting, so the worker must act.
    [Fact]
    public async Task A_failure_after_the_durable_boundary_write_still_replies_committed()
    {
        var presenter = new FakePresenter();
        await using var bridge = await Ready(presenter, []);
        var thrown = 0;
        bridge.Host.Changes.StatusChanged += () =>
        {
            if (bridge.Host.Changes.Active()?.Stage == ChangeStage.Acting && Interlocked.Exchange(ref thrown, 1) == 0)
                throw new InvalidOperationException("A status listener failed after the write.");
        };
        var (final, durable) = await ApproveAndFinish(bridge, presenter);
        Assert.Equal(1, thrown);
        Assert.True(final["ok"]!.GetValue<bool>(), $"record stages: {Stages(durable)}; result: {final.ToJsonString()}");
        Assert.Equal(1, durable.Stages.Count(step => step.Stage == ChangeStage.Acting));
        Assert.Equal(1, durable.Stages.Count(step => step.Stage == ChangeStage.Verifying));
        Assert.Contains(bridge.Log.Lines, line => line.StartsWith($"write.boundaryAfterCommit {durable.Id} Acting", StringComparison.Ordinal));
        Assert.Contains(bridge.Log.Lines, line => line.StartsWith($"write.boundary {durable.Id} Acting committed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_boundary_decided_just_before_its_deadline_commits_and_its_late_reply_is_awaited()
    {
        var presenter = new FakePresenter();
        await using var bridge = await Ready(presenter, ["--fake-boundary-deadline-ms", "2000"]);
        HoldBoundary(bridge, WriteBoundaryStage.Acting, before: TimeSpan.FromMilliseconds(1500), after: TimeSpan.FromSeconds(2));
        var (final, durable) = await ApproveAndFinish(bridge, presenter);
        Assert.True(final["ok"]!.GetValue<bool>(), $"record stages: {Stages(durable)}; result: {final.ToJsonString()}");
        Assert.Equal(1, durable.Stages.Count(step => step.Stage == ChangeStage.Acting));
        Assert.Equal(1, durable.Stages.Count(step => step.Stage == ChangeStage.Verifying));
        Assert.Contains(bridge.Log.Lines, line => line.StartsWith($"write.boundary {durable.Id} Acting committed", StringComparison.Ordinal));
    }

    // The worker exits with its acting request out. Decided after the bridge saw it go, the request is refused and the change ends
    // untouched; decided before, the durable Acting record recovers the change as possibly acted.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_worker_that_stops_mid_boundary_is_reconciled_from_the_durable_record(bool committedFirst)
    {
        var presenter = new FakePresenter();
        await using var bridge = await Ready(presenter, ["--fake-exit-in-boundary", "500"]);
        var commit = bridge.Host.Supervisor.CommitWriteBoundary!;
        string? lateDecision = "not decided";
        bridge.Host.Supervisor.CommitWriteBoundary = (transition, deadline) =>
        {
            if (!committedFirst)
                Assert.True(SpinWait.SpinUntil(() => bridge.Host.Changes.Find(transition.Identity.ChangeId)?.Stage == ChangeStage.Done,
                    TimeSpan.FromSeconds(10)), "the bridge did not finish the change of the stopped worker");
            return lateDecision = commit(transition, deadline);
        };
        var (final, durable) = await ApproveAndFinish(bridge, presenter);
        Assert.False(final["ok"]!.GetValue<bool>(), final.ToJsonString());
        Assert.Equal(ChangeStage.Done, durable.Stage);
        Assert.DoesNotContain(durable.Stages, step => step.Stage == ChangeStage.Verifying);
        if (committedFirst)
        {
            Assert.Null(lateDecision);
            Assert.Contains(durable.Stages, step => step.Stage == ChangeStage.Acting);
            Assert.Contains(durable.Stages, step => step.Stage == ChangeStage.NeedsRecovery);
        }
        else
        {
            await FakeWorkers.Until(() => lateDecision != "not decided", TimeSpan.FromSeconds(5), "the late decision");
            Assert.NotNull(lateDecision);
            Assert.DoesNotContain(durable.Stages, step => step.Stage is ChangeStage.Acting or ChangeStage.NeedsRecovery);
            Assert.Equal(ChangeStage.Done, bridge.Host.Changes.Find(durable.Id)!.Stage);
        }
    }

    // The bridge stops with an acting request deciding: its worker dies with it (job object), and the next bridge decides the
    // change from what was durable at that moment.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_bridge_restart_mid_boundary_is_reconciled_from_the_durable_record(bool committed)
    {
        using var crashed = new TempFolder();
        string id;
        {
            var presenter = new FakePresenter();
            await using var bridge = await Ready(presenter, []);
            var commit = bridge.Host.Supervisor.CommitWriteBoundary!;
            bridge.Host.Supervisor.CommitWriteBoundary = (transition, deadline) =>
            {
                if (transition.Next != WriteBoundaryStage.Acting)
                    return commit(transition, deadline);
                if (!committed)
                    CopyDurableState(bridge.DataRoot, crashed.Path);
                var decision = commit(transition, deadline);
                if (committed)
                    CopyDurableState(bridge.DataRoot, crashed.Path);
                return decision;
            };
            (_, var first) = await ApproveAndFinish(bridge, presenter);
            id = first.Id;
        }
        await using var restarted = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            WorkerArgs = ["--fake-attached", "4242", "--fake-closed-step"],
            InlineWindow = TimeSpan.FromMilliseconds(100),
            WriteApprovalPresenter = new FakePresenter(),
            BeforeStart = data => CopyDurableState(new DataRoot(crashed.Path), data.Root),
        });
        await FakeWorkers.Until(() => restarted.Host.Changes.Find(id)?.Stage == ChangeStage.Done, TimeSpan.FromSeconds(15),
            "the restarted bridge to reconcile the change");
        var record = restarted.Host.Changes.Find(id)!;
        Assert.DoesNotContain(record.Stages, step => step.Stage == ChangeStage.Verifying);
        Assert.Equal(committed, record.Stages.Any(step => step.Stage == ChangeStage.Acting));
        Assert.Equal(committed, record.Stages.Any(step => step.Stage == ChangeStage.NeedsRecovery));
        Assert.Null(restarted.Host.Changes.Active());
    }

    // The bridge's decision as a busy write lock or thread pool delays it (before) and as a slow durable write delays its reply (after).
    private static void HoldBoundary(BridgeUnderTest bridge, WriteBoundaryStage next, TimeSpan before, TimeSpan after)
    {
        var commit = bridge.Host.Supervisor.CommitWriteBoundary!;
        bridge.Host.Supervisor.CommitWriteBoundary = (transition, deadline) =>
        {
            if (transition.Next != next)
                return commit(transition, deadline);
            Thread.Sleep(before);
            var decision = commit(transition, deadline);
            Thread.Sleep(after);
            return decision;
        };
    }

    private static async Task<(JsonObject Final, ChangeRecord Durable)> ApproveAndFinish(BridgeUnderTest bridge, FakePresenter presenter)
    {
        await using var owner = await bridge.ConnectAsync("boundary-owner");
        var id = await Start(owner);
        await presenter.Shown.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        presenter.Response.SetResult(true);
        var final = await Poll(owner, id, terminal: true);
        return (final, bridge.Host.Changes.Find(id)!);
    }

    private static string Stages(ChangeRecord record) => string.Join(" ", record.Stages.Select(step => step.Stage));

    // What a process exit leaves: the change records and the backups. A copy taken while the bridge runs is a consistent crash
    // image only because ChangeHistory writes each record by atomic rename (AtomicFile.Write), so a file is old or new, never torn.
    private static void CopyDurableState(DataRoot from, string toRoot)
    {
        var to = new DataRoot(toRoot);
        foreach (var (source, target) in new[] { (from.ChangesDir, to.ChangesDir), (from.BackupsDir, to.BackupsDir) })
        {
            if (!Directory.Exists(source))
                continue;
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var copy = Path.Combine(target, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(file, copy, overwrite: true);
            }
        }
    }

    [Fact]
    public async Task One_approval_carries_exact_code_paths_and_one_durable_ack_per_stage()
    {
        var presenter = new FakePresenter();
        await using var bridge = await Ready(presenter, ["--fake-duplicate-boundary"]);
        await using var owner = await bridge.ConnectAsync("durable-write-owner");
        var id = await Start(owner);
        var approval = await presenter.Shown.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(id, approval.ChangeId);
        Assert.Equal(ClosedStepPlan.SupportedCode, approval.Code);
        Assert.Collection(approval.Paths, source =>
        {
            Assert.Equal("Closed source", source.Role);
            Assert.Equal(new string('a', 64), source.BeforeSha256);
        }, output =>
        {
            Assert.Equal(@"C:\Work\export\sample.step", output.Path);
            Assert.Equal("Replace STEP", output.Role);
            Assert.Equal(new string('b', 64), output.BeforeSha256);
        });
        var waiting = bridge.Host.Changes.Find(id)!;
        Assert.Equal(ChangeStage.Confirming, waiting.Stage);
        var intent = WriteActRequest.Parse(waiting.Approval!.Value);
        Assert.Equal(approval.PlanSha256, intent.PlanHash);
        Assert.Equal(approval.Code, intent.Plan.Code);
        Assert.Null(bridge.Host.UserSlot.Scheduler.Running);

        presenter.Response.SetResult(true);
        var final = await Poll(owner, id, terminal: true);
        Assert.True(final["ok"]!.GetValue<bool>(), final.ToJsonString());
        Assert.Equal(approval.PlanSha256, final["planHash"]!.GetValue<string>());
        var durable = bridge.Host.Changes.Find(id)!;
        Assert.Equal(1, durable.Stages.Count(step => step.Stage == ChangeStage.Acting));
        Assert.Equal(1, durable.Stages.Count(step => step.Stage == ChangeStage.Verifying));
        Assert.Equal(ChangeStage.Done, durable.Stage);
        await FakeWorkers.Until(() => bridge.Host.Observations.Snapshot("test").Calls!.Count(
            call => call.JobId == id && call.IsWorkerObservation) == 2, TimeSpan.FromSeconds(5), "both durable worker spans");
        var calls = bridge.Host.Observations.Snapshot("test").Calls!.Where(call => call.JobId == id).ToArray();
        var stages = calls.Where(call => call.IsWorkerObservation).ToArray();
        Assert.Equal(2, stages.Select(stage => stage.WorkerJobId).Distinct().Count());
        Assert.Contains(stages, stage => stage.WorkerTool == WritePreflightRequest.Tool);
        Assert.Contains(stages, stage => stage.WorkerTool == WriteActRequest.Tool);
        Assert.All(stages, stage =>
        {
            Assert.Equal(("user", "durable-write-owner"), (stage.Slot, stage.JobSessionId));
            Assert.True(stage.WorkerMs > 0);
        });
        Assert.All(calls.Where(call => !call.IsWorkerObservation), call => Assert.Null(call.WorkerMs));
        Assert.Collection(final["queueReceipt"]!["jobs"]!.AsArray(),
            job => Assert.Equal("preflight", job!["changeStage"]!.GetValue<string>()),
            job => Assert.Equal("act", job!["changeStage"]!.GetValue<string>()));
        var reopened = new ChangeHistory(bridge.DataRoot.ChangesDir, TimeProvider.System);
        Assert.True(JsonNode.DeepEquals(final["queueReceipt"], reopened.Find(id)!.ToResult().ToJson()["queueReceipt"]));
        // SPEC/11 §9: confirmed in the tray, under the mode frozen at admission.
        Assert.Equal(("guarded", ChangePolicy.ConsentUser, ChangePolicy.VerificationFull),
            (durable.Policy!.Mode, durable.Policy.Consent, durable.Policy.VerificationLevel));
        Assert.Empty(durable.Policy.Waivers);
        Assert.Equal("""{"mode":"guarded","consent":"user","waivers":[],"recoveryLevel":null,"verificationLevel":"full"}""", final["policy"]!.ToJsonString());
        Assert.Null(final["waived"]);
    }

    [Fact]
    public async Task A_change_keeps_the_mode_it_was_admitted_with_when_the_tray_changes_it_mid_change()
    {
        var presenter = new FakePresenter();
        await using var bridge = await Ready(presenter, []);
        await using var owner = await bridge.ConnectAsync();
        var id = await Start(owner);
        await presenter.Shown.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var waiting = bridge.Host.Changes.Find(id)!;
        Assert.Equal("guarded", waiting.Request.GetProperty("safetyMode").GetString());
        var (pending, _) = await owner.CallAsync("sw_change", new { id, waitSeconds = 0 });
        Assert.Equal("""{"mode":"guarded","consent":null,"waivers":[],"recoveryLevel":null,"verificationLevel":null}""", pending["policy"]!.ToJsonString());

        // Auto set while the change waits does not skip a confirmation already on screen: the change runs under Guarded.
        Assert.Null(bridge.Host.SetSafetyMode(SafetyMode.Auto));
        presenter.Response.SetResult(true);
        var final = await Poll(owner, id, terminal: true);
        Assert.True(final["ok"]!.GetValue<bool>(), final.ToJsonString());
        Assert.Equal("guarded", final["policy"]!["mode"]!.GetValue<string>());
        Assert.Equal("user", final["policy"]!["consent"]!.GetValue<string>());

        var (history, _) = await owner.CallAsync("sw_changes_list", new { limit = 1 });
        var columns = history["columns"]!.AsArray().Select(column => column!.GetValue<string>()).ToList();
        var row = history["rows"]![0]!.AsArray();
        Assert.Equal("guarded", row[columns.IndexOf("mode")]!.GetValue<string>());
        Assert.Equal(0, row[columns.IndexOf("waivers")]!.GetValue<int>());

        // The next change is admitted under the mode the tray holds now, and Auto skips its confirmation (SPEC/11 §6.2): this
        // presenter shows one confirmation only, so the change could not finish if it asked.
        var next = await Start(owner);
        var skipped = await Poll(owner, next, terminal: true);
        Assert.True(skipped["ok"]!.GetValue<bool>(), skipped.ToJsonString());
        Assert.Equal("auto", skipped["policy"]!["mode"]!.GetValue<string>());
        Assert.Equal("mode-skipped", skipped["policy"]!["consent"]!.GetValue<string>());
        Assert.Equal("mode-skipped", bridge.Host.Changes.Find(next)!.Policy!.Consent);
    }

    [Theory]
    [InlineData(false, "ok")]
    [InlineData(true, "verify_failed")]
    public async Task Unverified_closed_step_discloses_revision_in_status_review_and_durable_report(
        bool verifyFailure, string outcome)
    {
        var presenter = new FakePresenter();
        string[] flags = verifyFailure ? ["--fake-revision", "33.3.0", "--fake-verify-failed"] : ["--fake-revision", "33.3.0"];
        await using var bridge = await Ready(presenter, flags);
        await using var owner = await bridge.ConnectAsync();
        var (status, _) = await owner.CallAsync("sw_status");
        var export = status["writeCapabilities"]!["export"]!;
        Assert.Equal("conditional", export["state"]!.GetValue<string>());
        var expected = export["capabilities"]![WriteCapabilities.ClosedStep]!["qualification"];
        Assert.Equal("unverified-revision", expected!["state"]!.GetValue<string>());
        Assert.Equal("2025 SP3", expected["release"]!.GetValue<string>());

        var id = await Start(owner);
        var approval = await presenter.Shown.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal("This export route has been verified on SolidWorks 2026 and 2024. You are on 2025 SP3.",
            approval.QualificationNotice);
        var (confirming, _) = await owner.CallAsync("sw_change", new { id, waitSeconds = 0 });
        Assert.True(JsonNode.DeepEquals(expected, confirming["qualification"]));
        presenter.Response.SetResult(true);
        var final = await Poll(owner, id, terminal: true);
        Assert.Equal(outcome, final["outcome"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(expected, final["qualification"]));
        var reopened = new ChangeHistory(bridge.DataRoot.ChangesDir, TimeProvider.System);
        Assert.True(JsonNode.DeepEquals(expected, reopened.Find(id)!.Report!["qualification"]));
        Assert.True(JsonNode.DeepEquals(expected, reopened.Find(id)!.ToResult().ToJson()["qualification"]));
    }

    [Fact]
    public async Task A_legacy_closed_step_on_sp11_reaches_confirmation_under_the_2026_evidence()
    {
        var presenter = new FakePresenter();
        await using var bridge = await Ready(presenter, ["--fake-revision", "34.1.1"]);
        await using var owner = await bridge.ConnectAsync();
        var (status, _) = await owner.CallAsync("sw_status");
        var export = status["writeCapabilities"]!["export"]!;
        Assert.Equal("conditional", export["state"]!.GetValue<string>());
        Assert.Null(export["knownLimit"]);
        Assert.Equal("verified", export["qualification"]!["state"]!.GetValue<string>());

        var (submitted, isError) = await owner.CallAsync("sw_run_snippet", new
        {
            code = ClosedStepPlan.SupportedCode,
            purpose = "Export the reviewed fixture",
            effects = "writes-new-files",
            targets = ExportTargets,
            outputFolder = @"C:\Work\export",
            @params = new { fileName = "sample.step" },
        });

        Assert.False(isError);
        Assert.NotNull(submitted["pending"]);
        await presenter.Shown.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        presenter.Response.SetResult(false);
        var id = submitted["id"]!.GetValue<string>();
        var final = await Poll(owner, id, terminal: true);
        Assert.False(final["ok"]!.GetValue<bool>());
        Assert.DoesNotContain(bridge.Host.Changes.Find(id)!.Stages, step => step.Stage is ChangeStage.Backup or ChangeStage.Acting);
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("closed")]
    public async Task A_capable_worker_binds_the_observed_step_source_mode_to_public_approval(string mode)
    {
        var presenter = new FakePresenter();
        await using var bridge = await Ready(presenter, ["--fake-open-step-source", mode, "--fake-step-restore"]);
        await using var owner = await bridge.ConnectAsync();
        var id = await Start(owner);
        var approval = await presenter.Shown.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var intent = WriteActRequest.Parse(bridge.Host.Changes.Find(id)!.Approval!.Value);
        Assert.Equal(approval.PlanSha256, intent.PlanHash);
        Assert.Equal(approval.LiveSourceToken, intent.Plan.LiveSourceToken);
        Assert.Equal(new string('a', 64), intent.Plan.SourceState.Sha256);
        if (mode == "valid")
        {
            Assert.Equal(new string('c', 64), approval.LiveSourceToken);
            Assert.Contains(approval.Paths, path => path.Role == "Open source (current geometry, including unsaved changes)" &&
                path.Path == ExportTargets[0] && path.BeforeSha256 is null);
            Assert.Contains(approval.Paths, path => path.Role == "Saved source file to back up and preserve" &&
                path.Path == ExportTargets[0] && path.BeforeSha256 == intent.Plan.SourceState.Sha256);
        }
        else
        {
            Assert.Null(approval.LiveSourceToken);
            Assert.Contains(approval.Paths, path => path.Role == "Closed source" && path.Path == ExportTargets[0]);
        }
        presenter.Response.SetResult(true);
        var final = await Poll(owner, id, terminal: true);
        Assert.True(final["ok"]!.GetValue<bool>(), final.ToJsonString());
        Assert.Equal(approval.PlanSha256, final["planHash"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("legacy", ClosedStepPlan.SupportedCode, "already open")]
    [InlineData("valid", ClosedStepPlan.PreferenceCode, "already open")]
    [InlineData("unexpected-token", ClosedStepPlan.SupportedCode + "\n// Custom C#.", "do not match")]
    [InlineData("missing-token", ClosedStepPlan.SupportedCode, "do not match")]
    [InlineData("missing-mode-and-token", ClosedStepPlan.SupportedCode, "do not match")]
    [InlineData("token-on-closed", ClosedStepPlan.SupportedCode, "do not match")]
    [InlineData("invalid-token", ClosedStepPlan.SupportedCode, "guarded built-in")]
    public async Task An_unnegotiated_or_inconsistent_open_source_is_denied_before_approval(string mode, string code, string message)
    {
        var presenter = new FakePresenter();
        await using var bridge = await Ready(presenter, ["--fake-open-step-source", mode, "--fake-step-restore",
            "--fake-closed-step-preferences", "--fake-packaged-step-export"]);
        await using var owner = await bridge.ConnectAsync();
        var id = await Start(owner, code, allowEarlyFailure: true);
        var result = await Poll(owner, id, terminal: true);
        Assert.Equal("preflight_failed", result["error"]!["code"]!.GetValue<string>());
        Assert.Contains(message, result["error"]!["message"]!.GetValue<string>());
        var durable = bridge.Host.Changes.Find(id)!;
        Assert.Null(durable.Approval);
        Assert.DoesNotContain(durable.Stages, stage => stage.Stage == ChangeStage.Acting);
        Assert.False(presenter.Shown.Task.IsCompleted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_explicit_preference_export_requires_the_capability_and_approval(bool supported)
    {
        var presenter = new FakePresenter();
        await using var bridge = await Ready(presenter, supported ? ["--fake-closed-step-preferences"] : []);
        await using var owner = await bridge.ConnectAsync();
        if (!supported)
        {
            var (refusal, isError) = await owner.CallAsync("sw_run_snippet", new
            {
                code = ClosedStepPlan.PreferenceCode,
                purpose = "Export the reviewed fixture",
                effects = "writes-new-files",
                targets = ExportTargets,
                outputFolder = @"C:\Work\export",
                @params = new { fileName = "sample.step" },
            });
            Assert.True(isError);
            Assert.False(refusal["actDispatched"]!.GetValue<bool>());
            Assert.Equal("preflight_failed", refusal["error"]!["code"]!.GetValue<string>());
            Assert.False(presenter.Shown.Task.IsCompleted);
            return;
        }

        var id = await Start(owner, ClosedStepPlan.PreferenceCode);
        var approval = await presenter.Shown.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(ClosedStepPlan.PreferenceCode, approval.Code);
        Assert.Equal(ClosedStepPlan.PreferenceCode, WriteActRequest.Parse(bridge.Host.Changes.Find(id)!.Approval!.Value).Plan.Code);
        presenter.Response.SetResult(true);
        Assert.True((await Poll(owner, id, terminal: true))["ok"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_closed_native_edit_binds_the_dimension_and_requires_deliberate_approval()
    {
        var presenter = new FakePresenter();
        await using var bridge = await Ready(presenter, ["--fake-native-closed-part"]);
        await using var owner = await bridge.ConnectAsync();
        var (pending, isError) = await owner.CallAsync("sw_run_snippet", new
        {
            code = ClosedPartEdit.Code,
            purpose = "Edit the disposable part's extrusion depth",
            effects = "modifies-models",
            targets = ExportTargets,
            @params = new { dimension = "D1@Boss-Extrude1", metres = 0.025 },
        });
        Assert.False(isError, pending.ToJsonString());
        var id = pending["id"]!.GetValue<string>();
        var approval = await presenter.Shown.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal("Edit", approval.Action);
        Assert.Equal("modifies-models", approval.Effect);
        Assert.Equal(ExportTargets[0], approval.Destination);
        Assert.Equal(ClosedPartEdit.Code, approval.Code);
        var intent = WriteActRequest.Parse(bridge.Host.Changes.Find(id)!.Approval!.Value);
        Assert.Equal(new ClosedPartEdit("D1@Boss-Extrude1", 0.025), intent.Plan.NativeEdit);
        Assert.Equal(intent.Plan.SourceState, intent.Plan.ExistingOutput);
        Assert.Null(bridge.Host.UserSlot.Scheduler.Running);
        presenter.Response.SetResult(true);
        var final = await Poll(owner, id, terminal: true);
        Assert.True(final["ok"]!.GetValue<bool>(), final.ToJsonString());
        Assert.Equal("backup", final["undo"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("owner", "cancelled")]
    [InlineData("expiry", "not_confirmed")]
    [InlineData("pipe", "cancelled")]
    [InlineData("decline", "not_confirmed")]
    public async Task Dismissal_closes_the_prompt_and_finishes_before_dispatch(string dismissal, string reason)
    {
        var presenter = new FakePresenter();
        var timeout = dismissal == "expiry" ? TimeSpan.FromMilliseconds(750) : TimeSpan.FromSeconds(20);
        await using var bridge = await Ready(presenter, [], timeout);
        await using var owner = await bridge.ConnectAsync();
        await using var observer = await bridge.ConnectAsync();
        var id = await Start(owner);
        await presenter.Shown.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        if (dismissal == "owner")
        {
            var (denied, isError) = await observer.CallAsync("sw_cancel", new { id });
            Assert.True(isError);
            Assert.Equal("not_owner", denied["error"]!["code"]!.GetValue<string>());
            var (_, ownerError) = await owner.CallAsync("sw_cancel", new { id });
            Assert.False(ownerError);
        }
        else if (dismissal == "pipe")
            await owner.DisposeAsync();
        else if (dismissal == "decline")
            presenter.Response.SetResult(false);

        var final = await Poll(observer, id, terminal: true);
        Assert.Equal(reason, final["error"]!["code"]!.GetValue<string>());
        Assert.True(presenter.Closed.Task.IsCompletedSuccessfully);
        var durable = bridge.Host.Changes.Find(id)!;
        Assert.DoesNotContain(durable.Stages, step => step.Stage is ChangeStage.Backup or ChangeStage.Acting);
        Assert.Null(bridge.Host.Changes.Active());
        // No consent was given: the plan was never bound for backup.
        Assert.Null(final["policy"]!["consent"]);
        Assert.Equal("guarded", final["policy"]!["mode"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("--fake-wrong-approval", false)]
    [InlineData("--fake-stop-after-acting", true)]
    public async Task Rejected_credentials_or_interruption_cannot_report_a_verified_write(string workerFlag, bool recovery)
    {
        var presenter = new FakePresenter();
        await using var bridge = await Ready(presenter, [workerFlag]);
        await using var owner = await bridge.ConnectAsync();
        var id = await Start(owner);
        await presenter.Shown.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        presenter.Response.SetResult(true);
        var result = await Poll(owner, id, terminal: true);
        var recorded = bridge.Host.Changes.Find(id)!;
        if (recovery)
        {
            Assert.Equal("restored", result["outcome"]!.GetValue<string>());
            Assert.Contains(recorded.Stages, step => step.Stage == ChangeStage.NeedsRecovery);
            Assert.Contains(recorded.Stages, step => step.Stage == ChangeStage.RestorePending);
            Assert.DoesNotContain(recorded.Stages, step => step.Stage == ChangeStage.Verifying);
        }
        else
        {
            Assert.Equal("preflight_failed", result["error"]!["code"]!.GetValue<string>());
            Assert.DoesNotContain(recorded.Stages, step => step.Stage == ChangeStage.Acting);
        }
    }

    [Theory]
    [InlineData("--fake-verify-failed", "verify_failed", false)]
    [InlineData("--fake-verify-crash", "verify_incomplete", true)]
    public async Task The_verification_boundary_retains_outputs_and_differentiates_findings_from_interruption(
        string workerFlag, string code, bool interrupted)
    {
        var presenter = new FakePresenter();
        await using var bridge = await Ready(presenter, [workerFlag]);
        await using var owner = await bridge.ConnectAsync();
        var id = await Start(owner);
        await presenter.Shown.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        presenter.Response.SetResult(true);
        var report = await Poll(owner, id, terminal: true);
        Assert.Equal(code, report["error"]!["code"]!.GetValue<string>());
        Assert.Equal(interrupted, report["interruption"] is not null);
        Assert.NotNull(report["backupDir"]);
        var durable = bridge.Host.Changes.Find(id)!;
        Assert.DoesNotContain(durable.Stages, step => step.Stage is ChangeStage.NeedsRecovery or ChangeStage.RestorePending);
        Assert.Null(bridge.Host.Changes.Active());
    }

    private static async Task<BridgeUnderTest> Ready(FakePresenter presenter, string[] flags, TimeSpan? timeout = null)
    {
        var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            WorkerArgs = ["--fake-attached", "4242", "--fake-closed-step", .. flags],
            InlineWindow = TimeSpan.FromMilliseconds(100),
            SessionGrace = TimeSpan.FromMilliseconds(500),
            WriteApprovalPresenter = presenter,
            WriteApprovalTimeout = timeout,
        });
        await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot() is { Attached.Pid: 4242, State: BridgeState.Ready },
            TimeSpan.FromSeconds(10), "the write-capable fake instance");
        return bridge;
    }

    private static async Task<string> Start(BridgeUnderTest.Client client, string code = ClosedStepPlan.SupportedCode,
        bool allowEarlyFailure = false)
    {
        var (pending, isError) = await client.CallAsync("sw_run_snippet", new
        {
            code,
            purpose = "Export the reviewed fixture",
            effects = "writes-new-files",
            targets = ExportTargets,
            outputFolder = @"C:\Work\export",
            @params = new { fileName = "sample.step" },
        });
        if (!allowEarlyFailure)
            Assert.False(isError, pending.ToJsonString());
        return (pending["id"] ?? pending["changeId"])!.GetValue<string>();
    }

    private static async Task<JsonObject> Poll(BridgeUnderTest.Client client, string id, bool terminal)
    {
        // Generous: a worker that stops mid-boundary is restarted and its change recovered first, which takes longer on a loaded machine.
        for (var attempt = 0; attempt < 30; attempt++)
        {
            var (reply, _) = await client.CallAsync("sw_change", new { id, waitSeconds = 1 });
            if (reply["pending"] is null || !terminal && reply["stage"]?.GetValue<string>() == "needs_recovery")
                return reply;
        }
        throw new TimeoutException("The coordinated write did not reach its expected stage.");
    }

    private sealed class FakePresenter : IWriteApprovalPresenter
    {
        public TaskCompletionSource<WriteApproval> Shown { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Response { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<bool> PresentAsync(WriteApproval approval, CancellationToken cancellationToken)
        {
            Shown.SetResult(approval);
            try { return await Response.Task.WaitAsync(cancellationToken).ConfigureAwait(false); }
            finally { Closed.SetResult(); }
        }
    }
}
