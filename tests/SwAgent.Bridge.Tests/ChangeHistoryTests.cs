using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Safety;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Tools;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using Xunit;

namespace SwAgent.Bridge.Tests;

public sealed class ChangeHistoryTests
{
    [Fact]
    public void Early_force_uses_only_preflight_inventory_from_the_worker_that_actually_ended()
    {
        using var folder = new TempFolder();
        var preflight = JobId.New();
        CleanupTimingJournal.RecordOwnershipInventory(folder.Path, preflight,
            new("dispatched-worker", [new("artifact:" + Guid.NewGuid().ToString("N"), "fixture",
                new("document:" + Guid.NewGuid().ToString("N"), "", "Part", "Default", true, 1, 1, true))]));
        var snapshot = CleanupTimingJournal.ReadOwnershipInventory(folder.Path, preflight)!;

        var (foreign, foreignCurrent) = WriteAdmission.SelectOwnershipInventory("replacement-worker", null, snapshot);
        Assert.Null(foreign);
        Assert.False(foreignCurrent);
        var (fallback, fallbackCurrent) = WriteAdmission.SelectOwnershipInventory("dispatched-worker", null, snapshot);
        Assert.Equal(snapshot.Artifacts, fallback);
        Assert.False(fallbackCurrent);
        var (current, fromAct) = WriteAdmission.SelectOwnershipInventory("dispatched-worker", snapshot,
            snapshot with { WorkerGeneration = "replacement-worker" });
        Assert.Equal(snapshot.Artifacts, current);
        Assert.True(fromAct);
    }

    [Fact]
    public void Ownership_inventory_is_complete_beyond_the_budget_index_capacity()
    {
        using var folder = new TempFolder();
        var job = JobId.New();
        var inventory = Enumerable.Range(0, 2_500).Select(index =>
            new AgentDocumentArtifact("artifact:" + Guid.NewGuid().ToString("N"), "fixture",
                new("document:" + Guid.NewGuid().ToString("N"), "", $"Part {index}", "Default", true, 1, 1, true))).ToArray();
        CleanupTimingJournal.RecordOwnershipInventory(folder.Path, job, new("worker", inventory));
        var snapshot = CleanupTimingJournal.ReadOwnershipInventory(folder.Path, job)!;
        Assert.Equal("worker", snapshot.WorkerGeneration);
        Assert.Equal(inventory, snapshot.Artifacts);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void Lost_ownership_reports_both_origins_and_excludes_verified_close_and_save(bool actInventory, bool inputHeld)
    {
        using var folder = new TempFolder();
        var history = new ChangeHistory(Path.Combine(folder.Path, "changes"), TimeProvider.System,
            resultsDirectory: folder.Path);
        var firstOrigin = "c_" + JobId.New().Value[2..];
        var secondOrigin = "c_" + JobId.New().Value[2..];
        var first = Artifact(firstOrigin, "Part 1");
        var second = Artifact(secondOrigin, "Part 2");
        var saved = Artifact(secondOrigin, "Part 3");
        var closed = Artifact(firstOrigin, "Part 4");
        var job = JobId.New();
        using (var journal = new CleanupTimingJournal(folder.Path, job, 30_000))
        {
            CleanupTimingJournal.RecordOwnershipInventory(folder.Path, job, new("worker", [first, second, saved, closed]));
            journal.RecordOwnershipMutation(first.Document.DocumentRef);
            journal.RecordVerifiedClose(closed.ArtifactRef);
            journal.RecordOwnedSave(saved.Document.DocumentRef);
        }

        var evidence = history.ReadOwnedDocumentJournal(job, out var confirmedClosed)!;
        var inventory = history.ReadOwnershipInventory(job);
        var reconciliation = WriteAdmission.DescribeLostOwnership(inventory?.Artifacts, actInventory, confirmedClosed,
            Refs("savedOwnedDocuments"), Refs("mutatingOwnedDocuments"), solidWorksExited: false, openStateProtected: inputHeld);
        Assert.Equal(actInventory ? "act" : "preflight", reconciliation["inventorySource"]!.GetValue<string>());
        var missing = reconciliation["ownershipProofLost"]!.AsArray();
        Assert.Collection(missing,
            entry => Check(entry!, firstOrigin, "mutation-unconfirmed", "open-state-unconfirmed"),
            entry => Check(entry!, secondOrigin, "left-to-user", actInventory && inputHeld ? "left-open" : "open-state-unconfirmed"));

        HashSet<string> Refs(string key) => evidence[key]!.AsArray().Select(item => item!.GetValue<string>())
            .ToHashSet(StringComparer.Ordinal);

        static AgentDocumentArtifact Artifact(string origin, string title) =>
            new("artifact:" + Guid.NewGuid().ToString("N"), origin,
                new("document:" + Guid.NewGuid().ToString("N"), "", title, "Default", true, 1, 1, true));

        static void Check(JsonNode row, string changeId, string agentDisposition, string disposition)
        {
            Assert.Equal(changeId, row["changeId"]!.GetValue<string>());
            Assert.True(row["lastVerifiedOpen"]!.GetValue<bool>());
            Assert.Equal(agentDisposition, row["agentDisposition"]!.GetValue<string>());
            Assert.Equal(disposition, row["disposition"]!.GetValue<string>());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Released_cleanup_receipt_keeps_the_stop_stage_and_checkpoint_across_replay(bool replay)
    {
        using var folder = new TempFolder();
        var results = Path.Combine(folder.Path, "results");
        var directory = Path.Combine(folder.Path, "changes");
        var history = new ChangeHistory(directory, TimeProvider.System, resultsDirectory: results);
        var prior = "c_" + JobId.New().Value[2..];
        var artifact = new AgentDocumentArtifact("artifact:" + Guid.NewGuid().ToString("N"), prior,
            new("document:fixture", "", "Gear", "Default", true, 1, 1, true));
        var instance = new InstanceRef(42, DateTimeOffset.UnixEpoch);
        var plan = new AgentCleanupPlan(new(instance, prior, [artifact.ArtifactRef]), artifact);
        Assert.True(history.TryAdmit(new ChangeOwner("owner", "fixture"), new ChangeInstance(instance.Pid, instance.Start),
            AgentWriteArguments.CleanupTool, "Cleanup fixture", plan.Request.ToPayload(), out var admitted, ChangePolicy.Admitted(SafetyMode.Guarded), queueSlot: SlotId.User));
        var unsigned = new AgentCleanupActRequest(admitted.Id, "owner", Guid.NewGuid().ToString("N"), "", plan);
        var approval = (unsigned with { PlanHash = unsigned.ComputePlanHash() }).ToPayload();
        history.Advance(admitted.Id, ChangeStage.Queued, ChangeStage.Preflight);
        history.Advance(admitted.Id, ChangeStage.Preflight, ChangeStage.Confirming, approval: approval);
        history.Advance(admitted.Id, ChangeStage.Confirming, ChangeStage.Backup);
        var act = new Job(JobId.New(), new("owner", AgentDocumentTools.CleanupAct, JobKind.Tool, approval,
            CallerInfo.Windows, new(120_000, 120_000), JobResultReader.Bridge), DateTimeOffset.UtcNow);
        history.TrackQueueJob(admitted.Id, SlotId.User, "act", act);
        history.Advance(admitted.Id, ChangeStage.Backup, ChangeStage.Acting);
        var evidence = new JsonObject
        {
            ["artifactRef"] = artifact.ArtifactRef,
            ["documentRef"] = artifact.Document.DocumentRef,
            ["stage"] = "beforeClose.closeArtifact",
            ["reason"] = "input-released",
            ["disposition"] = "not-closed",
            ["liveOpenVerified"] = false,
            ["checkpoint"] = new JsonObject
            {
                ["copyPath"] = "fixture.sldprt",
                ["manifestPath"] = "checkpoint.json",
                ["sha256"] = new string('A', 64),
            },
        };
        var failure = ToolResult.Failure(ErrorCode.UserBusy, "SolidWorks input was released.");
        if (replay)
        {
            using (var journal = new CleanupTimingJournal(results, act.Id, 120_000))
                journal.RecordCleanupInterruption(evidence);
            history = new ChangeHistory(directory, TimeProvider.System, resultsDirectory: results);
        }
        else
        {
            failure = failure.WithField("findings", new JsonArray(new JsonObject
            {
                ["kind"] = "cleanupInterrupted",
                ["path"] = artifact.ArtifactRef,
                ["detail"] = evidence.ToJsonString(),
            }));
        }

        var completed = history.Finish(admitted.Id, ChangeStage.Acting, "partial", undoAvailable: false, failure);
        var receipt = completed.ToResult().ToJson();
        var interruption = Assert.Single(receipt["cleanupInterruptedArtifacts"]!.AsArray());
        Assert.True(JsonNode.DeepEquals(evidence, interruption));
        var reopened = new ChangeHistory(directory, TimeProvider.System, resultsDirectory: results)
            .Find(admitted.Id)!.ToResult().ToJson();
        Assert.True(JsonNode.DeepEquals(receipt["cleanupInterruptedArtifacts"], reopened["cleanupInterruptedArtifacts"]));
    }

    [Theory]
    [InlineData("Confirming", "failed", ErrorCode.NotConfirmed)]
    [InlineData("Acting", "partial", ErrorCode.BridgeRestarted)]
    [InlineData("Verifying", "success", null)]
    public void Cleanup_timings_follow_the_durable_receipt_outside_the_approval(
        string terminalStageName, string outcome, ErrorCode? error)
    {
        var terminalStage = Enum.Parse<ChangeStage>(terminalStageName);
        using var folder = new TempFolder();
        var results = Path.Combine(folder.Path, "results");
        var directory = Path.Combine(folder.Path, "changes");
        var history = new ChangeHistory(directory, TimeProvider.System, resultsDirectory: results);
        var prior = "c_" + JobId.New().Value[2..];
        var first = new AgentDocumentArtifact("artifact:" + Guid.NewGuid().ToString("N"), prior,
            new("doc:first", "", "Fixture 1", "Default", true, 1, 1, true));
        var second = new AgentDocumentArtifact("artifact:" + Guid.NewGuid().ToString("N"), prior,
            new("doc:second", "", "Fixture 2", "Default", true, 1, 1, true));
        var instance = new InstanceRef(42, DateTimeOffset.UnixEpoch);
        var plan = new AgentCleanupPlan(new(instance, prior, [first.ArtifactRef, second.ArtifactRef]), first, [second]);
        Assert.True(history.TryAdmit(new ChangeOwner("owner", "fixture"), new ChangeInstance(instance.Pid, instance.Start),
            AgentWriteArguments.CleanupTool, "Cleanup fixture", plan.Request.ToPayload(), out var admitted, ChangePolicy.Admitted(SafetyMode.Guarded), queueSlot: SlotId.User));
        var unsigned = new AgentCleanupActRequest(admitted.Id, "owner", Guid.NewGuid().ToString("N"), "", plan);
        var actRequest = unsigned with { PlanHash = unsigned.ComputePlanHash() };
        var approval = actRequest.ToPayload();
        var activeCallSite = second.ArtifactRef + ".beforeClose.closeAfterFinalChecks";
        history.Advance(admitted.Id, ChangeStage.Queued, ChangeStage.Preflight);
        var preflight = Track("preflight", AgentDocumentTools.CleanupPreflight, 30_000);
        using (var journal = new CleanupTimingJournal(results, preflight, 30_000))
            journal.Record("inspectCleanup", 31.5);
        history.Advance(admitted.Id, ChangeStage.Preflight, ChangeStage.Confirming, approval: approval);
        if (terminalStage != ChangeStage.Confirming)
        {
            history.Advance(admitted.Id, ChangeStage.Confirming, ChangeStage.Backup);
            var act = Track("act", AgentDocumentTools.CleanupAct, 120_000);
            history.Advance(admitted.Id, ChangeStage.Backup, ChangeStage.Acting);
            if (terminalStage == ChangeStage.Verifying)
                history.Advance(admitted.Id, ChangeStage.Acting, ChangeStage.Verifying);

            if (terminalStage == ChangeStage.Acting)
            {
                // A worker can die after publishing a complete row but while writing the next row.
                File.WriteAllLines(Path.Combine(results, act.Value + "-cleanup-timings.json"),
                [
                    "{\"computeDeadlineMs\":120000}",
                    "{\"sequence\":1,\"startedCallSite\":\"recheck.inspectCleanup\"}",
                    "{\"sequence\":1,\"callSite\":\"recheck.inspectCleanup\",\"milliseconds\":32.5}",
                    JsonSerializer.Serialize(new { verifiedClosedArtifactRef = first.ArtifactRef }),
                    JsonSerializer.Serialize(new { sequence = 2, startedCallSite = activeCallSite }),
                    "{",
                ]);
            }
            else
            {
                using var journal = new CleanupTimingJournal(results, act, 120_000);
                journal.Record("recheck.inspectCleanup", 32.5);
            }
        }

        // Finalization also runs after a bridge restart using only durable queue identities.
        if (terminalStage == ChangeStage.Acting)
            history.RecordOwnershipReconciliation(admitted.Id, terminalStage, new JsonObject { ["inventorySource"] = "act" });
        var restarted = new ChangeHistory(directory, TimeProvider.System, resultsDirectory: results);
        restarted.Finish(admitted.Id, terminalStage, outcome, undoAvailable: false, error is { } code
            ? ToolResult.Failure(code, "Fixture stopped.")
            : ToolResult.Success("Fixture closed."));
        var receipt = history.Find(admitted.Id)!;
        Assert.Equal(actRequest.PlanHash, receipt.Approval!.Value.GetProperty("planHash").GetString());
        Assert.Equal(error, receipt.ReportError);
        if (terminalStage == ChangeStage.Acting)
            Assert.Equal("act", receipt.Report!["ownedArtifactReconciliation"]!["inventorySource"]!.GetValue<string>());
        var timings = receipt.Report!["cleanupTimings"]!;
        Assert.Equal(31.5, timings["preflight"]!["entries"]![0]!["milliseconds"]!.GetValue<double>());
        Assert.True(timings["preflight"]!["complete"]!.GetValue<bool>());
        if (terminalStage == ChangeStage.Confirming)
            Assert.Null(timings["act"]);
        else
        {
            Assert.Equal(32.5, timings["act"]!["entries"]![0]!["milliseconds"]!.GetValue<double>());
            Assert.Equal(terminalStage == ChangeStage.Verifying, timings["act"]!["complete"]!.GetValue<bool>());
        }

        if (terminalStage == ChangeStage.Acting)
        {
            var closed = Assert.Single(receipt.Report["verifiedClosedArtifacts"]!.AsArray());
            Assert.Equal(first.ArtifactRef, closed!["artifactRef"]!.GetValue<string>());
            Assert.Equal(activeCallSite, Assert.Single(timings["act"]!["inProgress"]!.AsArray())!.GetValue<string>());
        }
        else
            Assert.Null(receipt.Report["verifiedClosedArtifacts"]);

        JobId Track(string stage, string tool, int deadline)
        {
            var id = JobId.New();
            history.TrackQueueJob(admitted.Id, SlotId.User, stage, new Job(id, new JobRequest("owner", tool,
                JobKind.Tool, approval, CallerInfo.Windows, new JobDeadlines(deadline, 600_000), JobResultReader.Bridge),
                DateTimeOffset.UnixEpoch));
            return id;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Oversized_cleanup_timings_get_their_own_spill_and_keep_any_original_worker_spill(bool workerAlreadySpilled)
    {
        using var folder = new TempFolder();
        var results = Path.Combine(folder.Path, "results");
        var history = new ChangeHistory(Path.Combine(folder.Path, "changes"), TimeProvider.System,
            new ResultCut(results, null, capCharacters: 3_000), results);
        var request = JsonSerializer.SerializeToElement(new { });
        Assert.True(history.TryAdmit(new ChangeOwner("owner", "fixture"), new ChangeInstance(42, DateTimeOffset.UnixEpoch),
            AgentWriteArguments.CleanupTool, "Cleanup fixture", request, out var admitted, ChangePolicy.Admitted(SafetyMode.Guarded), queueSlot: SlotId.User));
        history.Advance(admitted.Id, ChangeStage.Queued, ChangeStage.Preflight);
        var job = JobId.New();
        history.TrackQueueJob(admitted.Id, SlotId.User, "preflight", new Job(job, new JobRequest("owner",
            AgentDocumentTools.CleanupPreflight, JobKind.Tool, request, CallerInfo.Windows, new JobDeadlines(30_000, 600_000),
            JobResultReader.Bridge), DateTimeOffset.UnixEpoch));
        using (var journal = new CleanupTimingJournal(results, job, 30_000))
            for (var index = 0; index < 100; ++index)
                journal.Record(new string('x', 250), index);

        var report = ToolResult.Success("Fixture result.");
        var workerPath = Path.Combine(results, job.Value + ".json");
        if (workerAlreadySpilled)
        {
            File.WriteAllText(workerPath, "{\"workerOnly\":true}");
            report = report.WithField("fullResultPath", JsonValue.Create(workerPath)!).WithField("truncated", JsonValue.Create(true)!);
        }

        var finished = history.Finish(admitted.Id, ChangeStage.Preflight, "success", undoAvailable: false, report);
        var finalPath = finished.Report!["fullResultPath"]!.GetValue<string>();
        Assert.NotEqual(workerPath, finalPath);
        var spilled = JsonNode.Parse(File.ReadAllText(finalPath))!;
        Assert.Equal(100, spilled["cleanupTimings"]!["preflight"]!["entries"]!.AsArray().Count);
        if (workerAlreadySpilled)
        {
            Assert.Equal(workerPath, spilled["workerResult"]!["fullResultPath"]!.GetValue<string>());
            Assert.Equal("{\"workerOnly\":true}", File.ReadAllText(workerPath));
        }
        else
            Assert.Null(spilled["workerResult"]);
    }

    [Theory]
    [InlineData(false, true, true, "partial", ErrorCode.BridgeRestarted, true)]
    [InlineData(false, true, false, "partial", ErrorCode.BridgeRestarted, false)]
    [InlineData(true, true, true, "verify_incomplete", ErrorCode.VerifyIncomplete, false)]
    [InlineData(false, false, true, "sw_lost", ErrorCode.SwLost, false)]
    public void Restart_replays_standalone_write_boundary_and_qualified_recovery_route(
        bool verifying, bool running, bool validSeal, string outcome, ErrorCode error, bool undo)
    {
        using var folder = new TempFolder();
        var directory = Path.Combine(folder.Path, "changes");
        var backups = Path.Combine(folder.Path, "backups");
        var history = new ChangeHistory(directory, TimeProvider.System);
        var instance = new InstanceRef(42, DateTimeOffset.UnixEpoch);
        var scope = new LivePartWriteScope(instance, new(@"C:\fixture\part.SLDPRT", "D1@Boss-Extrude1", .022));
        var hash = new string('A', 64);
        var plan = new LivePartWritePlan(scope, hash, new(new(1, 2, 3), 4096, hash), .020, false);
        Assert.True(history.TryAdmit(new ChangeOwner("owner", "fixture"), new ChangeInstance(instance.Pid, instance.Start),
            "sw_run_snippet", "Edit fixture", JsonSerializer.SerializeToElement(new { }), out var admitted, ChangePolicy.Admitted(SafetyMode.Guarded)));
        var approved = new LivePartWriteRequest(admitted.Id, "owner", Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan);
        history.Advance(admitted.Id, ChangeStage.Queued, ChangeStage.Preflight);
        history.Advance(admitted.Id, ChangeStage.Preflight, ChangeStage.Backup, approval: approved.ToPayload());
        history.Advance(admitted.Id, ChangeStage.Backup, ChangeStage.Acting);
        if (verifying)
            history.Advance(admitted.Id, ChangeStage.Acting, ChangeStage.Verifying);
        var group = Directory.CreateDirectory(Path.Combine(backups, admitted.Id));
        File.WriteAllText(Path.Combine(group.FullName, "live-part-manifest.json"), JsonSerializer.Serialize(new
        {
            changeId = admitted.Id,
            planHash = validSeal ? approved.PlanHash : hash,
            target = scope.Edit.Target,
            expectedResultSha256 = hash,
            expectedResultDiskSha256 = plan.Disk.Sha256,
            expectedResultDirty = true,
        }));

        var restarted = new ChangeHistory(directory, TimeProvider.System);
        var admission = new WriteAdmission(restarted, null!, null!, TimeProvider.System, backups, null, (_, _) => running);
        admission.SettleInterruptedPreflight();
        var replayed = new ChangeHistory(directory, TimeProvider.System).Find(admitted.Id)!;
        Assert.Equal(outcome, replayed.Outcome);
        Assert.Equal(error, replayed.ReportError);
        Assert.Equal(undo, replayed.UndoAvailable);
        Assert.Equal(scope.Edit.Target, replayed.Report!["items"]![0]!["target"]!.GetValue<string>());
        Assert.Equal(undo, replayed.Report["manifestSha256"] is not null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Binding_a_qualified_plan_clears_the_provisional_route_warning(bool confirm)
    {
        using var folder = new TempFolder();
        var history = new ChangeHistory(folder.Path, TimeProvider.System);
        var plan = JsonSerializer.SerializeToElement(new { route = AgentWritePlan.LiveAssemblyEdit });
        Assert.True(history.TryAdmit(new ChangeOwner("owner", "fixture"), new ChangeInstance(42, DateTimeOffset.UnixEpoch),
            "sw_run_snippet", "Edit assembly", plan, out var change, ChangePolicy.Admitted(SafetyMode.Guarded)));
        var preliminary = StepRevisionQualification.Describe("32.5.0", AgentWritePlan.LiveEdit);
        Assert.Equal("unverified-revision", preliminary.State);
        history.Advance(change.Id, ChangeStage.Queued, ChangeStage.Preflight, qualification: preliminary);
        history.Advance(change.Id, ChangeStage.Preflight, confirm ? ChangeStage.Confirming : ChangeStage.Backup, approval: plan);
        Assert.Null(new ChangeHistory(folder.Path, TimeProvider.System).Find(change.Id)!.Qualification);
    }

    [Fact]
    public void External_reader_without_delete_sharing_does_not_wedge_an_approval()
    {
        using var folder = new TempFolder();
        var history = new ChangeHistory(folder.Path, TimeProvider.System);
        Assert.True(history.TryAdmit(new ChangeOwner("owner", "test agent"), new ChangeInstance(4242, DateTimeOffset.UtcNow),
            "sw_run_snippet", "Fixture write", JsonSerializer.SerializeToElement(new { }), out var admitted, ChangePolicy.Admitted(SafetyMode.Guarded)));
        history.Advance(admitted.Id, ChangeStage.Queued, ChangeStage.Preflight);
        var path = Path.Combine(folder.Path, admitted.Id + ".json");
        // The reader shares only reading, as a poller without delete sharing would. It is released when the history has been refused
        // and is about to retry, never on a timer: a timer can fire after the whole retry budget on a busy machine.
        using var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var retries = 0;
        history.ReplacementRetried = () =>
        {
            retries++;
            reader.Dispose();
        };
        var confirmed = history.Advance(admitted.Id, ChangeStage.Preflight, ChangeStage.Confirming,
            approval: JsonSerializer.SerializeToElement(new { planHash = "test" }));
        Assert.Equal(1, retries); // refused once while held, then written
        Assert.Equal(ChangeStage.Confirming, confirmed.Stage);
        Assert.Equal("confirming", history.SlotStatus?.Stage);
    }

    [Fact]
    public async Task Concurrent_polling_and_history_reads_do_not_block_durable_recovery_updates()
    {
        using var folder = new TempFolder();
        var history = new ChangeHistory(folder.Path, TimeProvider.System);
        var request = JsonSerializer.SerializeToElement(new { scope = new string('x', 64 * 1024) });
        Assert.True(history.TryAdmit(new ChangeOwner("owner", "test agent"), new ChangeInstance(4242, DateTimeOffset.UtcNow),
            "sw_run_snippet", "Export STEP", request, out var admitted, ChangePolicy.Admitted(SafetyMode.Guarded)));
        var id = admitted.Id;
        history.Advance(id, ChangeStage.Queued, ChangeStage.Preflight);
        history.Advance(id, ChangeStage.Preflight, ChangeStage.Backup);
        history.Advance(id, ChangeStage.Backup, ChangeStage.Acting);
        history.Advance(id, ChangeStage.Acting, ChangeStage.NeedsRecovery);
        history.Advance(id, ChangeStage.NeedsRecovery, ChangeStage.RestorePending);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var pollStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var polling = Task.Run(() => ReadUntilStopped(() => history.Find(id)!.Id, pollStarted), stop.Token);
        var listing = Task.Run(() => ReadUntilStopped(() => Assert.Single(history.Recent(10)).Id, listStarted), stop.Token);
        try
        {
            await Task.WhenAll(pollStarted.Task, listStarted.Task).WaitAsync(stop.Token);
            for (var attempt = 0; attempt < 16; attempt++)
                history.RecordRecoveryAttempt(id, ToolResult.Success("Reconciled interrupt evidence."));
            history.Finish(id, ChangeStage.RestorePending, "restored", undoAvailable: false,
                ToolResult.Failure(ErrorCode.BridgeRestarted, "The interrupted act was rolled back."));
            Assert.Equal("restored", history.Find(id)!.Outcome);
            Assert.Null(history.SlotStatus);
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(polling, listing);
        }

        void ReadUntilStopped(Func<string> read, TaskCompletionSource started)
        {
            started.SetResult();
            while (!stop.IsCancellationRequested)
                Assert.Equal(id, read());
        }
    }

    [Fact]
    public async Task Another_session_polls_and_lists_active_and_final_changes_across_bridge_restarts()
    {
        using var folder = new TempFolder();
        var setup = new BridgeSetup { ExistingDataRoot = new DataRoot(Path.Combine(folder.Path, "data")) };
        string id;
        JsonObject terminal;
        var owner = new ChangeOwner("owner", "test agent");
        var instance = new ChangeInstance(4242, DateTimeOffset.UtcNow);
        var request = JsonSerializer.SerializeToElement(new { effect = "writes-new-files" });
        await using (var first = await BridgeUnderTest.StartAsync(setup))
        {
            await using var other = await first.ConnectAsync();
            var (empty, emptyError) = await other.CallAsync("sw_changes_list");
            Assert.False(emptyError);
            Assert.Empty(empty["rows"]!.AsArray());

            Assert.True(first.Host.Changes.TryAdmit(owner, instance, "sw_run_snippet", "Export STEP", request, out var admitted, ChangePolicy.Admitted(SafetyMode.Guarded)));
            id = admitted.Id;
            Assert.StartsWith("c_", id);
            first.Host.Changes.Advance(id, ChangeStage.Queued, ChangeStage.Preflight);
            first.Host.Changes.Advance(id, ChangeStage.Preflight, ChangeStage.Backup);
            first.Host.Changes.Advance(id, ChangeStage.Backup, ChangeStage.Acting);
            var (pending, pendingError) = await other.CallAsync("sw_change", new { id, waitSeconds = 0 });
            Assert.False(pendingError);
            Assert.True(pending["pending"]!.GetValue<bool>());
            Assert.Equal("acting", pending["stage"]!.GetValue<string>());
        }

        await using (var second = await BridgeUnderTest.StartAsync(setup))
        {
            await using var other = await second.ConnectAsync();
            Assert.False(second.Host.Changes.TryAdmit(new ChangeOwner("different", "different agent"),
                instance, "sw_run_script", "Other export", request, out var incumbent, ChangePolicy.Admitted(SafetyMode.Guarded)));
            Assert.Equal(id, incumbent.Id);
            Assert.Equal(owner, incumbent.Owner);
            Assert.Equal("writes-new-files", incumbent.Request.GetProperty("effect").GetString());
            Assert.Equal(new[] { ChangeStage.Queued, ChangeStage.Preflight, ChangeStage.Backup, ChangeStage.Acting, ChangeStage.NeedsRecovery },
                incumbent.Stages.Select(step => step.Stage));

            var (afterRestart, _) = await other.CallAsync("sw_change", new { id, waitSeconds = 0 });
            Assert.Equal("needs_recovery", afterRestart["stage"]!.GetValue<string>());
            var final = second.Host.Changes.Finish(id, ChangeStage.NeedsRecovery, "verify_failed", undoAvailable: true,
                ToolResult.Failure(ErrorCode.VerifyFailed, "The output differed.").WithField("backupDir", "C:/test-backup"));
            terminal = final.Report!;
            Assert.True(second.Host.Changes.TryAdmit(owner, instance, "sw_run_script", "Second export", request, out _, ChangePolicy.Admitted(SafetyMode.Guarded)));
        }

        await using (var third = await BridgeUnderTest.StartAsync(setup))
        {
            await using var other = await third.ConnectAsync();
            var (replayed, replayError) = await other.CallAsync("sw_change", new { id });
            Assert.True(replayError);
            Assert.True(JsonNode.DeepEquals(terminal, replayed));
            Assert.Equal(id, replayed["changeId"]!.GetValue<string>());
            var (history, historyError) = await other.CallAsync("sw_changes_list", new { limit = 2 });
            Assert.False(historyError);
            var rows = history["rows"]!.AsArray();
            Assert.Equal(2, rows.Count);
            Assert.Equal("Second export", rows[0]![3]!.GetValue<string>());
            Assert.Equal(id, rows[1]![0]!.GetValue<string>());
            Assert.Equal(AgentSession.SessionRef("owner"), rows[1]![1]!["session"]!.GetValue<string>());
            Assert.Null(rows[1]![1]!["sessionId"]);
            Assert.Equal("done", rows[1]![5]!.GetValue<string>());
            Assert.Equal("verify_failed", rows[1]![6]!.GetValue<string>());
            Assert.True(rows[1]![7]!.GetValue<bool>());

            var (unknown, unknownError) = await other.CallAsync("sw_change", new { id = "c_01JD0000000000000000000000" });
            Assert.True(unknownError);
            Assert.Equal("not_found", unknown["error"]!["code"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task History_does_not_admit_write_snippets()
    {
        await using var bridge = await BridgeUnderTest.StartAsync();
        await using var client = await bridge.ConnectAsync();
        var (refused, isError) = await client.CallAsync("sw_run_snippet", new
        {
            code = "ctx.SetResult(1);",
            purpose = "Attempt a write before the write gate is enabled",
            effects = "writes-new-files",
            targets = Array.Empty<string>(),
        });
        Assert.True(isError);
        Assert.NotNull(refused["error"]);
        var (history, _) = await client.CallAsync("sw_changes_list");
        Assert.Empty(history["rows"]!.AsArray());
    }

    [Theory]
    [InlineData((int)ChangeStage.Preflight, "preflight_failed")]
    [InlineData((int)ChangeStage.Backup, "preflight_failed")]
    [InlineData((int)ChangeStage.RestorePending, "partial")]
    public void Final_write_failure_keeps_the_durable_slot(int stageValue, string outcome)
    {
        var stage = (ChangeStage)stageValue;
        using var folder = new TempFolder();
        var history = new ChangeHistory(folder.Path, TimeProvider.System);
        var request = JsonSerializer.SerializeToElement(new { effect = "writes-new-files" });
        var owner = new ChangeOwner("test", "test agent");
        var instance = new ChangeInstance(4242, DateTimeOffset.UtcNow);
        Assert.True(history.TryAdmit(owner, instance, "sw_run_script", "Export", request, out var record, ChangePolicy.Admitted(SafetyMode.Guarded)));
        history.Advance(record.Id, ChangeStage.Queued, ChangeStage.Preflight);
        if (stage is ChangeStage.Backup or ChangeStage.RestorePending)
        {
            var confirming = history.Advance(record.Id, ChangeStage.Preflight, ChangeStage.Confirming);
            Assert.Equal("confirming", ChangeHistory.StageName(confirming.Stage));
            history.Advance(record.Id, ChangeStage.Confirming, ChangeStage.Backup);
        }
        if (stage == ChangeStage.RestorePending)
        {
            history.Advance(record.Id, ChangeStage.Backup, ChangeStage.Acting);
            history.Advance(record.Id, ChangeStage.Acting, ChangeStage.NeedsRecovery);
            history.Advance(record.Id, ChangeStage.NeedsRecovery, ChangeStage.RestorePending);
        }

        // A reference to the existing record that disallows deletion forces atomic publication to fail.
        var report = ToolResult.Failure(ErrorCode.PreflightFailed, "The attempt ended.");
        var path = Path.Combine(folder.Path, record.Id + ".json");
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var error = Record.Exception(() => history.Finish(record.Id, stage, outcome, undoAvailable: false, report));
            Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
        }
        Assert.Equal(stage, history.Active()!.Stage);
        Assert.False(history.TryAdmit(owner, instance, "sw_run_script", "Competing export", request, out _, ChangePolicy.Admitted(SafetyMode.Guarded)));

        // Reconstruct the store to verify restart preserves the held slot and its recovery boundary.
        var restarted = new ChangeHistory(folder.Path, TimeProvider.System);
        Assert.Equal(stage, restarted.Active()!.Stage);
        Assert.Equal(outcome, restarted.Finish(record.Id, stage, outcome, undoAvailable: false, report).Outcome);
        Assert.Null(restarted.Active());
        Assert.True(restarted.TryAdmit(owner, instance, "sw_run_script", "Independent export", request, out _, ChangePolicy.Admitted(SafetyMode.Guarded)));
    }
    [Fact]
    public void Restart_refuses_admissions_when_two_records_claim_the_slot()
    {
        using var folder = new TempFolder();
        using var otherFolder = new TempFolder();
        var history = new ChangeHistory(folder.Path, TimeProvider.System);
        var otherHistory = new ChangeHistory(otherFolder.Path, TimeProvider.System);
        var request = JsonSerializer.SerializeToElement(new { effect = "writes-new-files" });
        var owner = new ChangeOwner("test", "test agent");
        var instance = new ChangeInstance(4242, DateTimeOffset.UtcNow);
        Assert.True(history.TryAdmit(owner, instance, "sw_run_script", "First export", request, out _, ChangePolicy.Admitted(SafetyMode.Guarded)));
        Assert.True(otherHistory.TryAdmit(owner, instance, "sw_run_script", "Second export", request, out var second, ChangePolicy.Admitted(SafetyMode.Guarded)));
        var name = second.Id + ".json";
        File.Copy(Path.Combine(otherFolder.Path, name), Path.Combine(folder.Path, name));

        var restarted = new ChangeHistory(folder.Path, TimeProvider.System);
        Assert.Throws<JsonException>(() => restarted.TryAdmit(owner, instance, "sw_run_script", "Third export", request, out _, ChangePolicy.Admitted(SafetyMode.Guarded)));
        Assert.Equal(2, restarted.Recent(10).Count);
    }
    [Fact]
    public async Task Pollers_wake_for_durable_transitions_finish_timeout_and_cancellation()
    {
        using var folder = new TempFolder();
        var history = new ChangeHistory(folder.Path, TimeProvider.System);
        var request = JsonSerializer.SerializeToElement(new { effect = "writes-new-files" });
        var owner = new ChangeOwner("test", "test agent");
        var instance = new ChangeInstance(4242, DateTimeOffset.UtcNow);
        Assert.True(history.TryAdmit(owner, instance, "sw_run_script", "Export", request, out var record, ChangePolicy.Admitted(SafetyMode.Guarded)));
        var testToken = TestContext.Current.CancellationToken;
        var longPoll = TimeSpan.FromSeconds(2);
        var first = history.WaitAsync(record.Id, longPoll, testToken);
        var second = history.WaitAsync(record.Id, longPoll, testToken);
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        history.Advance(record.Id, ChangeStage.Queued, ChangeStage.Preflight);
        Assert.Equal(ChangeStage.Preflight, (await first)!.Stage);
        Assert.Equal(ChangeStage.Preflight, (await second)!.Stage);

        var timed = await history.WaitAsync(record.Id, TimeSpan.FromMilliseconds(10), testToken);
        Assert.Equal(ChangeStage.Preflight, timed!.Stage);
        var immediate = history.WaitAsync(record.Id, TimeSpan.Zero, testToken);
        Assert.True(immediate.IsCompletedSuccessfully);
        Assert.Equal(ChangeStage.Preflight, (await immediate)!.Stage);

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(testToken);
        var cancelled = history.WaitAsync(record.Id, longPoll, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        var final = history.WaitAsync(record.Id, longPoll, testToken);
        var report = ToolResult.Failure(ErrorCode.PreflightFailed, "The attempt ended.");
        history.Finish(record.Id, ChangeStage.Preflight, "preflight_failed", undoAvailable: false, report);
        Assert.Equal("preflight_failed", (await final)!.Outcome);
        Assert.True(history.WaitAsync(record.Id, longPoll, testToken).IsCompletedSuccessfully);
    }
    [Fact]
    public async Task Concurrent_admissions_share_one_durable_slot()
    {
        using var folder = new TempFolder();
        var history = new ChangeHistory(folder.Path, TimeProvider.System);
        var request = JsonSerializer.SerializeToElement(new { effect = "writes-new-files" });
        var instance = new ChangeInstance(4242, DateTimeOffset.UtcNow);
        var admissions = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => Task.Run(() =>
        {
            var admitted = history.TryAdmit(new ChangeOwner(i.ToString(CultureInfo.InvariantCulture), "test agent"), instance,
                "sw_run_script", "Export", request, out var record, ChangePolicy.Admitted(SafetyMode.Guarded));
            return (admitted, record.Id);
        }, TestContext.Current.CancellationToken)));

        Assert.Single(admissions, admission => admission.admitted);
        Assert.Single(admissions.Select(admission => admission.Id).Distinct());
        Assert.Single(history.Recent(10));
    }

    // Review item A(2): a client reads a change's report with its queue receipt attached, so the kept report is bounded together
    // with that receipt. Bounded alone, a report a little under the cap went over it once the receipt was attached.
    [Fact]
    public void A_kept_report_leaves_room_for_the_queue_receipt_read_with_it()
    {
        using var folder = new TempFolder();
        var results = Path.Combine(folder.Path, "results");
        var history = new ChangeHistory(Path.Combine(folder.Path, "changes"), TimeProvider.System, new ResultCut(results, null));
        Assert.True(history.TryAdmit(new ChangeOwner("owner", "fixture"), new ChangeInstance(42, DateTimeOffset.UnixEpoch),
            "sw_run_snippet", "Create a part", JsonSerializer.SerializeToElement(new { }), out var admitted, ChangePolicy.Admitted(SafetyMode.Guarded)));
        history.Advance(admitted.Id, ChangeStage.Queued, ChangeStage.Preflight);
        foreach (var stage in new[] { "preflight", "act", "verify" })
            history.TrackQueueJob(admitted.Id, SlotId.User, stage, new Job(JobId.New(), new JobRequest("owner", AgentWriteActRequest.Tool,
                JobKind.Tool, JsonSerializer.SerializeToElement(new { }), CallerInfo.Windows, new JobDeadlines(1_000, 1_000),
                JobResultReader.Bridge), DateTimeOffset.UtcNow));
        // Small receipt fields of about 17,700 characters, a 1,500-character log and a 40,000-character returned value: without
        // room for the receipt, leaving out the value alone gave a report just under the cap.
        string[] names = [.. Enumerable.Range(0, 22).Select(i => $"field{i:D2}")];
        (string, JsonNode?)[] Fields() => [.. names.Select(name => (name, (JsonNode?)new string('f', 800)))];
        var report = ToolResult.Success("Created the part.", [.. Fields(), ("log", new string('l', 1_500)), ("result", new string('r', 40_000))]);
        var withoutValue = ToolResult.Success("Created the part.", [.. Fields(), ("log", new string('l', 1_500))]);
        Assert.InRange(withoutValue.ToJsonString().Length, 19_000, ResultText.MaxResultChars - 400);

        var finished = history.Finish(admitted.Id, ChangeStage.Preflight, "success", undoAvailable: false, report);
        var answer = finished.ToResult();
        Assert.True(answer.Has(QueueJobReceipt.Field));
        // Bounded alone, the report would have kept the log, and with the receipt attached it was over the cap.
        var receipt = answer.ToJsonString().Length - ToolResult.FromPersisted(finished.Report!, null).ToJsonString().Length;
        Assert.True(withoutValue.ToJsonString().Length + receipt > ResultText.MaxResultChars, $"{receipt}-character receipt");
        Assert.True(answer.ToJsonString().Length <= ResultText.MaxResultChars, $"{answer.ToJsonString().Length} characters");
        Assert.False(finished.Report!.ContainsKey("result"));
        Assert.False(finished.Report.ContainsKey("log"));
        Assert.All(names, name => Assert.True(finished.Report.ContainsKey(name)));
        var whole = JsonNode.Parse(File.ReadAllText(Path.Combine(results, admitted.Id + ".json")))!;
        Assert.Equal(40_000, whole["result"]!.GetValue<string>().Length);
        Assert.Equal(answer.ToJsonString(), new ChangeHistory(Path.Combine(folder.Path, "changes"), TimeProvider.System).Find(admitted.Id)!.ToResult().ToJsonString());
    }

    [Theory]
    [InlineData(SafetyMode.Auto, SafetyRefusals.VerifiedOnlyRelaxed)]
    [InlineData(SafetyMode.Guarded, SafetyRefusals.VerifiedOnlyGuarded)]
    public void A_finished_refusal_is_worded_for_the_mode_frozen_at_admission(SafetyMode frozen, string nextStep)
    {
        using var folder = new TempFolder();
        var history = new ChangeHistory(folder.Path, TimeProvider.System);
        Assert.True(history.TryAdmit(new ChangeOwner("owner", "agent"), new ChangeInstance(4242, DateTimeOffset.UtcNow), "sw_run_snippet", "Edit",
            JsonSerializer.SerializeToElement(new { }), out var record, ChangePolicy.Admitted(frozen)));
        history.Advance(record.Id, ChangeStage.Queued, ChangeStage.Preflight);
        var refusal = SafetyRefusals.WithRule(ToolResult.Failure(ErrorCode.PreflightFailed, "No verified reversal."), SafetyRules.ContractVerifiedOnly);
        var finished = history.Finish(record.Id, ChangeStage.Preflight, "preflight_failed", undoAvailable: false, refusal);
        var error = finished.ToResult().ToJson()["error"]!;
        Assert.Equal(nextStep, error["nextStep"]!.GetValue<string>());
        Assert.Equal(SafetyModeText.ToWire(frozen), finished.ToResult().ToJson()["policy"]!["mode"]!.GetValue<string>());
    }

    [Fact]
    public void Binding_the_plan_records_its_recovery_level_and_consent()
    {
        using var folder = new TempFolder();
        var history = new ChangeHistory(folder.Path, TimeProvider.System);
        Assert.True(history.TryAdmit(new ChangeOwner("owner", "agent"), new ChangeInstance(4242, DateTimeOffset.UtcNow), "sw_run_snippet", "Edit",
            JsonSerializer.SerializeToElement(new { }), out var record, ChangePolicy.Admitted(SafetyMode.Ask)));
        history.Advance(record.Id, ChangeStage.Queued, ChangeStage.Preflight);
        var bound = history.Advance(record.Id, ChangeStage.Preflight, ChangeStage.Backup,
            approval: JsonSerializer.SerializeToElement(new { plan = new { recoveryGuarantee = "manual-checked-copy" } }));
        // A route's checked-copy guarantee is recorded in the SPEC/11 §6.5 vocabulary: verified-checkpoint.
        Assert.Equal(new ChangePolicy("ask", ChangePolicy.ConsentNotRequired, bound.Policy!.Waivers, RecoveryLevels.VerifiedCheckpoint, ChangePolicy.VerificationFull), bound.Policy);
        Assert.Empty(bound.Policy.Waivers);
    }

    [Theory]
    [InlineData("""{"mode":"unrestricted","consent":null,"waivers":[],"recoveryLevel":null,"verificationLevel":null}""")]
    [InlineData("""{"mode":"auto","consent":null,"waivers":null,"recoveryLevel":null,"verificationLevel":null}""")]
    public void A_record_with_an_invalid_policy_is_refused(string policy)
    {
        using var folder = new TempFolder();
        var history = new ChangeHistory(folder.Path, TimeProvider.System);
        Assert.True(history.TryAdmit(new ChangeOwner("owner", "agent"), new ChangeInstance(4242, DateTimeOffset.UtcNow), "sw_run_snippet", "Edit",
            JsonSerializer.SerializeToElement(new { }), out var record, ChangePolicy.Admitted(SafetyMode.Auto)));
        var path = Path.Combine(folder.Path, record.Id + ".json");
        var node = JsonNode.Parse(File.ReadAllText(path))!;
        node["policy"] = JsonNode.Parse(policy);
        File.WriteAllText(path, node.ToJsonString());
        Assert.Throws<JsonException>(() => new ChangeHistory(folder.Path, TimeProvider.System).Find(record.Id));
    }

    [Fact]
    public void A_waiver_is_recorded_from_the_workers_waiver_with_its_class_from_the_registry()
    {
        var waiver = ChangeWaiver.From(new SafetyWaiver(SafetyRules.FloorAskDiscardUnsaved, [@"C:\Work\a.sldprt"], "Unsaved changes."), RuleDiscovery.Act, ChangeWaiver.DecisionAsked);
        Assert.Equal(("floor-ask", "act", "asked"), (waiver.Class, waiver.FoundAt, waiver.Decision));
        Assert.Throws<ArgumentOutOfRangeException>(() => ChangeWaiver.From(new SafetyWaiver("proof.x", [], "m"), RuleDiscovery.Preflight, "maybe"));
    }
}
