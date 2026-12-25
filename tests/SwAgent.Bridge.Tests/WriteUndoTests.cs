using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Worker;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using Xunit;

namespace SwAgent.Bridge.Tests;

public sealed class WriteUndoTests
{
    private const string Source = @"C:\Work\sample.SLDPRT";
    private const string Output = @"C:\Work\export";
    private const string Leaf = "sample.step";
    private static readonly string[] Targets = [Source];
    private static readonly string[] UntitledTargets = ["doc:Part2"];

    [Fact]
    public async Task Vacant_first_save_capability_cannot_admit_an_occupied_destination_request()
    {
        await using var bridge = await Ready(new BridgeSetup
        {
            WorkerArgs = ["--fake-attached", "4242", "--fake-first-save-write"],
            WriteApprovalPresenter = new Presenter(),
        });
        await using var client = await bridge.ConnectAsync();
        var (report, error) = await client.CallAsync("sw_run_snippet", new
        {
            code = UntitledPartFirstSave.Code, purpose = "Save this exact untitled part over an existing destination",
            effects = "writes-new-files", targets = UntitledTargets, outputFolder = Output,
            @params = new { fileName = "new.SLDPRT", overwrite = true },
        });
        Assert.True(error);
        Assert.Equal("preflight_failed", (string?)report["error"]?["code"]);
        Assert.Null(report["pending"]);
        Assert.Null(bridge.Host.Changes.SlotStatus);
    }

    [Fact]
    public async Task First_save_and_both_inverses_require_visible_confirmations_and_durable_receipt_binding()
    {
        var presenter = new Presenter();
        await using var bridge = await Ready(new BridgeSetup
        {
            WorkerArgs = ["--fake-attached", "4242", "--fake-first-save-write"],
            InlineWindow = TimeSpan.FromMilliseconds(100),
            WriteApprovalPresenter = presenter,
        });
        await using var client = await bridge.ConnectAsync();
        const string leaf = "new.SLDPRT";
        var (pending, error) = await client.CallAsync("sw_run_snippet", new
        {
            code = UntitledPartFirstSave.Code, purpose = "Save this exact untitled part",
            effects = "writes-new-files", targets = UntitledTargets, outputFolder = Output,
            @params = new { fileName = leaf },
        });
        Assert.False(error, pending.ToJsonString());
        var saved = await Approve(pending, "First save", FirstSaveDirection.Save, prior: null);
        Assert.True(saved["sameWindow"]!.GetValue<bool>());
        Assert.Equal("backup", saved["undo"]!.GetValue<string>());

        var (firstUndo, firstError) = await client.CallAsync("sw_undo_change", new { changeId = saved["changeId"]!.GetValue<string>() });
        Assert.False(firstError, firstUndo.ToJsonString());
        var untitled = await Approve(firstUndo, "Restore untitled", FirstSaveDirection.RestoreUntitled, saved);
        Assert.Equal("", untitled["path"]!.GetValue<string>());
        Assert.Equal("backup", untitled["undo"]!.GetValue<string>());

        var (secondUndo, secondError) = await client.CallAsync("sw_undo_change", new { changeId = untitled["changeId"]!.GetValue<string>() });
        Assert.False(secondError, secondUndo.ToJsonString());
        var recovered = await Approve(secondUndo, "Restore saved", FirstSaveDirection.RestoreSaved, untitled);
        Assert.Equal(Path.Combine(Output, leaf), recovered["path"]!.GetValue<string>());
        Assert.False(recovered["sameWindow"]!.GetValue<bool>());
        Assert.Null(recovered["undo"]);

        async Task<JsonObject> Approve(JsonObject request, string action, FirstSaveDirection direction, JsonObject? prior)
        {
            var (review, accept) = await presenter.Next();
            var id = request["id"]!.GetValue<string>();
            Assert.Equal(action, review.Action);
            Assert.Equal(Path.Combine(Output, leaf), review.Destination);
            Assert.Equal(direction == FirstSaveDirection.Save ? UntitledPartFirstSave.Code : null, review.Code);
            var approved = FirstSaveWriteRequest.Parse(bridge.Host.Changes.Find(id)!.Approval!.Value);
            Assert.Equal(direction, approved.Plan.Scope.Direction);
            if (prior is not null)
            {
                Assert.Equal(prior["changeId"]!.GetValue<string>(), approved.Plan.Scope.PriorChangeId);
                Assert.Equal(Guid.Parse(prior["lease"]!.GetValue<string>()), approved.Plan.Scope.PriorLease);
                Assert.Equal(prior["manifestSha256"]!.GetValue<string>(), approved.Plan.Scope.PriorManifestHash);
            }
            accept.SetResult(true);
            return await Final(client, id);
        }
    }

    [Theory]
    [InlineData("part", "--fake-created-part-write", "displaced.SLDPRT")]
    [InlineData("assembly", "--fake-created-document-types-write", "displaced.SLDASM")]
    [InlineData("drawing", "--fake-created-document-types-write", "displaced.SLDDRW")]
    public async Task Untitled_creation_then_close_and_recovery_use_durable_exact_receipts(string kind, string workerFlag, string archiveLeaf)
    {
        var presenter = new Presenter();
        await using var bridge = await Ready(new BridgeSetup
        {
            WorkerArgs = ["--fake-attached", "4242", workerFlag],
            InlineWindow = TimeSpan.FromMilliseconds(100),
            WriteApprovalPresenter = presenter,
        });
        await using var client = await bridge.ConnectAsync();
        var (reply, _) = await client.CallAsync("sw_run_snippet", new
        {
            code = CreatedPartWriteScope.Code,
            purpose = $"Create the visible {kind}",
            effects = "edits-open-document",
            newDocument = kind,
        });
        var created = reply["pending"] is null ? reply : await Final(client, reply["id"]!.GetValue<string>());
        Assert.True(created["outcome"]!.GetValue<string>() == "ok", created.ToJsonString());
        Assert.Equal("backup", created["undo"]!.GetValue<string>());
        Assert.Equal(kind, created["documentKind"]!.GetValue<string>());
        var originalLease = Guid.Parse(created["lease"]!.GetValue<string>());
        var closed = await Undo(created["changeId"]!.GetValue<string>(), "Close", originalLease, null);
        Assert.Equal(new string('E', 64), closed["manifestSha256"]!.GetValue<string>());
        var recovered = await Undo(closed["changeId"]!.GetValue<string>(), "Recover", null, new string('E', 64));
        Assert.NotEqual(originalLease, Guid.Parse(recovered["lease"]!.GetValue<string>()));

        async Task<JsonObject> Undo(string prior, string action, Guid? lease, string? seal)
        {
            var (pending, error) = await client.CallAsync("sw_undo_change", new { changeId = prior });
            Assert.False(error, pending.ToJsonString());
            var (review, accept) = await presenter.Next();
            var id = pending["id"]!.GetValue<string>();
            Assert.Equal(action, review.Action);
            Assert.Equal("Part-renamed", review.Destination);
            Assert.Contains(review.Paths, evidence => Path.GetFileName(evidence.Path) == archiveLeaf);
            var approval = CreatedPartWriteRequest.Parse(bridge.Host.Changes.Find(id)!.Approval!.Value);
            Assert.Equal(prior, approval.Plan.Scope.PriorChangeId);
            Assert.Equal(lease, approval.Plan.Scope.PriorLease);
            Assert.Equal(seal, approval.Plan.Scope.PriorManifestHash);
            Assert.Equal(kind, approval.Plan.Scope.DocumentKind);
            accept.SetResult(true);
            var result = await Final(client, id);
            Assert.Equal("restored", result["outcome"]!.GetValue<string>());
            Assert.Equal("backup", result["undo"]!.GetValue<string>());
            return result;
        }
    }

    [Fact]
    public async Task Explicit_open_save_body_requires_confirmation_before_dispatch()
    {
        var presenter = new Presenter();
        await using var bridge = await Ready(new BridgeSetup
        {
            WorkerArgs = ["--fake-attached", "4242", "--fake-explicit-open-save"],
            InlineWindow = TimeSpan.FromMilliseconds(100),
            WriteApprovalPresenter = presenter,
        });
        await using var client = await bridge.ConnectAsync();
        var (reply, error) = await client.CallAsync("sw_run_snippet", new
        {
            code = LivePartDimensionEdit.SaveCode,
            purpose = "Save the present open geometry",
            effects = "modifies-models",
            targets = Targets,
            @params = new { dimension = "D1@Boss-Extrude1", metres = 0.022 },
        });
        Assert.False(error, reply.ToJsonString());
        var (review, accept) = await presenter.Next();
        Assert.Equal("Save", review.Action);
        Assert.Equal(Source, review.Destination);
        Assert.Equal("modifies-models", review.Effect);
        var id = reply["id"]!.GetValue<string>();
        var change = bridge.Host.Changes.Find(id)!;
        Assert.Equal(ChangeStage.Confirming, change.Stage);
        Assert.True(LivePartWriteRequest.Parse(change.Approval!.Value).Plan.Scope.Edit.SaveToCurrentPath);
        accept.SetResult(true);
        var saved = await Final(client, id);
        Assert.Equal("ok", saved["outcome"]!.GetValue<string>());
        Assert.Equal("backup", saved["undo"]!.GetValue<string>());

        var (pending, restoreError) = await client.CallAsync("sw_undo_change", new { changeId = id });
        Assert.False(restoreError, pending.ToJsonString());
        var (restore, restoreDecision) = await presenter.Next();
        Assert.Contains("replace its saved file with the archived version", restore.Purpose, StringComparison.Ordinal);
        Assert.Contains("22 mm with unsaved changes", restore.Purpose, StringComparison.Ordinal);
        restoreDecision.SetResult(true);
        Assert.Equal("restored", (await Final(client, pending["id"]!.GetValue<string>()))["outcome"]!.GetValue<string>());
    }

    [Fact]
    public async Task Auto_edits_without_a_confirmation_but_asks_before_a_restore_discards_unsaved_changes()
    {
        var presenter = new Presenter();
        await using var bridge = await Ready(AutoSetup("--fake-live-part-edit", presenter));
        await using var client = await bridge.ConnectAsync();
        var edited = await Settle(client, await client.CallAsync("sw_run_snippet", LiveEdit()));
        Assert.Equal("ok", edited["outcome"]!.GetValue<string>());
        Assert.Equal(0, presenter.Shown);

        // The live edit left the part dirty, so its restore discards unsaved changes: a floor-ask, which Auto still asks (SPEC/11 §3).
        var pending = await client.CallAsync("sw_undo_change", new { changeId = edited["changeId"]!.GetValue<string>() });
        var (restore, decision) = await presenter.Next();
        Assert.Equal("Restore", restore.Action);
        decision.SetResult(true);
        var restored = await Settle(client, pending);
        Assert.Equal("restored", restored["outcome"]!.GetValue<string>());
        Assert.Equal(ChangePolicy.ConsentUser, restored["policy"]!["consent"]!.GetValue<string>());
    }

    [Fact]
    public async Task Auto_without_a_tray_refuses_a_restore_that_would_discard_unsaved_changes()
    {
        await using var bridge = await Ready(AutoSetup("--fake-live-part-edit", null));
        await using var client = await bridge.ConnectAsync();
        var edited = await Settle(client, await client.CallAsync("sw_run_snippet", LiveEdit()));
        Assert.Equal("ok", edited["outcome"]!.GetValue<string>());

        var refused = await Settle(client, await client.CallAsync("sw_undo_change", new { changeId = edited["changeId"]!.GetValue<string>() }));
        Assert.Equal("preflight_failed", refused["error"]!["code"]!.GetValue<string>());
        Assert.Equal(SafetyRules.FloorAskDiscardUnsaved, refused["error"]!["ruleId"]!.GetValue<string>());
    }

    [Fact]
    public async Task Auto_without_a_tray_saves_and_restores_a_part_with_nothing_unsaved_to_lose()
    {
        await using var bridge = await Ready(AutoSetup("--fake-explicit-open-save", null));
        await using var client = await bridge.ConnectAsync();
        var saved = await Settle(client, await client.CallAsync("sw_run_snippet", new
        {
            code = LivePartDimensionEdit.SaveCode,
            purpose = "Save the present open geometry",
            effects = "modifies-models",
            targets = Targets,
            @params = new { dimension = "D1@Boss-Extrude1", metres = 0.022 },
        }));
        Assert.Equal("ok", saved["outcome"]!.GetValue<string>());
        Assert.Equal(ChangePolicy.ConsentModeSkipped, saved["policy"]!["consent"]!.GetValue<string>());

        // The save left the part clean: its restore discards nothing, so headless Auto runs it (WriteAdmission.CanConfirm).
        var restored = await Settle(client, await client.CallAsync("sw_undo_change", new { changeId = saved["changeId"]!.GetValue<string>() }));
        Assert.Equal("restored", restored["outcome"]!.GetValue<string>());
        Assert.Equal(ChangePolicy.ConsentModeSkipped, restored["policy"]!["consent"]!.GetValue<string>());
    }

    private static BridgeSetup AutoSetup(string route, Presenter? presenter) => new()
    {
        WorkerArgs = ["--fake-attached", "4242", route],
        InlineWindow = TimeSpan.FromMilliseconds(100),
        WriteApprovalPresenter = presenter,
        SafetyModes = new FixedMode(SafetyMode.Auto),
    };

    private static object LiveEdit() => new
    {
        code = LivePartDimensionEdit.Code,
        purpose = "Change the live extrusion length",
        effects = "edits-open-document",
        targets = Targets,
        @params = new { dimension = "D1@Boss-Extrude1", metres = 0.022 },
    };

    private static async Task<JsonObject> Settle(BridgeUnderTest.Client client, (JsonObject Result, bool IsError) reply) =>
        reply.Result["pending"] is null ? reply.Result : await Final(client, reply.Result["id"]!.GetValue<string>());

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Live_edit_and_two_explicit_restores_use_the_same_durable_gate(bool loadedChild)
    {
        var presenter = new Presenter();
        await using var bridge = await Ready(new BridgeSetup
        {
            WorkerArgs = ["--fake-attached", "4242", loadedChild ? "--fake-loaded-child-edit" : "--fake-live-part-edit"],
            InlineWindow = TimeSpan.FromMilliseconds(100),
            WriteApprovalPresenter = presenter,
        });
        await using var client = await bridge.ConnectAsync();
        var (reply, _) = await client.CallAsync("sw_run_snippet", new
        {
            code = LivePartDimensionEdit.Code,
            purpose = "Change the live extrusion length",
            effects = "edits-open-document",
            targets = Targets,
            @params = new { dimension = "D1@Boss-Extrude1", metres = 0.022 },
        });
        var edited = await Finish(reply);
        var editId = edited["changeId"]!.GetValue<string>();
        Assert.True(edited["outcome"]!.GetValue<string>() == "ok", edited.ToJsonString());
        Assert.Equal("backup", edited["undo"]!.GetValue<string>());
        Assert.DoesNotContain(bridge.Host.Changes.Find(editId)!.Stages, step => step.Stage == ChangeStage.Confirming);

        var undoId = await Undo(editId, shouldReplay: false);
        _ = await Undo(undoId, shouldReplay: true);

        async Task<string> Undo(string previous, bool shouldReplay)
        {
            var (pending, error) = await client.CallAsync("sw_undo_change", new { changeId = previous });
            Assert.False(error, pending.ToJsonString());
            var (review, accept) = await presenter.Next();
            var id = pending["id"]!.GetValue<string>();
            Assert.Equal("Restore", review.Action);
            Assert.Equal(Source, review.Destination);
            Assert.Contains(shouldReplay ? "from 20 mm to 22 mm" : "from 22 mm to 20 mm", review.Purpose, StringComparison.Ordinal);
            Assert.Contains(review.Paths, path => path.Path.EndsWith("live-baseline.SLDPRT", StringComparison.Ordinal));
            var approval = LivePartWriteRequest.Parse(bridge.Host.Changes.Find(id)!.Approval!.Value);
            if (loadedChild)
            {
                var parent = Assert.IsType<LivePartLoadedParent>(approval.Plan.LoadedParent);
                Assert.Equal(parent.Path, approval.Plan.Scope.PriorLoadedParent);
                Assert.Contains(review.Paths, path => path.Path == parent.Path && path.Role == "Keep referencing assembly open");
                Assert.Contains("The three saved files remain unchanged.", review.Purpose, StringComparison.Ordinal);
                Assert.DoesNotContain("Close and reopen", review.Purpose, StringComparison.Ordinal);
            }
            Assert.Equal(previous, approval.Plan.Scope.PriorChangeId);
            Assert.Equal(new string('D', 64), approval.Plan.Scope.PriorManifestHash);
            Assert.Equal(shouldReplay, approval.Plan.RestoreDirty);
            accept.SetResult(true);
            var restored = await Final(client, id);
            Assert.Equal("restored", restored["outcome"]!.GetValue<string>());
            Assert.Equal("backup", restored["undo"]!.GetValue<string>());
            return id;
        }

        Task<JsonObject> Finish(JsonObject payload) => payload["pending"] is null
            ? Task.FromResult(payload) : Final(client, payload["id"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(0.020123, "20.123 mm")]
    [InlineData(1e-30, "1E-30 m")]
    public void Restore_length_display_preserves_the_approved_value(double metres, string expected) =>
        Assert.Equal(expected, WriteAdmission.DescribeRestoreLength(metres));

    [Theory]
    [InlineData("dirty", true)]
    [InlineData("clear", true)]
    [InlineData("zero", true)]
    [InlineData("negative", false)]
    [InlineData("overflow", false)]
    [InlineData("wrong-delta", false)]
    [InlineData("stale-before", false)]
    [InlineData("outside-solve", false)]
    [InlineData("false-before", false)]
    [InlineData("false-after", false)]
    [InlineData("false-dirtied", false)]
    [InlineData("missing-dirtied", false)]
    [InlineData("wrong-dirtied", false)]
    [InlineData("wrong-proof", false)]
    public async Task Loaded_parent_receipt_requires_the_approved_stamp_and_exact_solve_evidence(string receipt, bool accepted)
    {
        await using var bridge = await Ready(new BridgeSetup
        {
            WorkerArgs = ["--fake-attached", "4242", "--fake-loaded-child-edit", "--fake-loaded-receipt", receipt],
        });
        await using var client = await bridge.ConnectAsync();
        var (reply, _) = await client.CallAsync("sw_run_snippet", new
        {
            code = LivePartDimensionEdit.Code,
            purpose = "Change the loaded extrusion length",
            effects = "edits-open-document",
            targets = Targets,
            @params = new { dimension = LivePartLoadedParent.Dimension, metres = .022 },
        });
        var result = reply["pending"] is null ? reply : await Final(client, reply["id"]!.GetValue<string>());
        var change = bridge.Host.Changes.Find(result["changeId"]!.GetValue<string>())!;
        Assert.Equal(accepted, change.UndoAvailable);
        Assert.Equal(accepted, result["ok"]!.GetValue<bool>());
        if (accepted)
            Assert.Equal("backup", result["undo"]!.GetValue<string>());
        else
        {
            Assert.Null(result["undo"]);
            var error = result["error"]!;
            Assert.Equal(receipt == "outside-solve" ? "verify_failed" : "verify_incomplete", error["code"]!.GetValue<string>());
            if (receipt == "outside-solve")
                Assert.Contains(@"C:\models\parent.SLDASM", error["message"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.Contains(change.Stages, stage => stage.Stage == ChangeStage.Verifying);
        }
    }

    [Fact]
    public async Task Verified_live_edit_preserves_the_receipt_when_automatic_undo_is_unavailable()
    {
        await using var bridge = await Ready(new BridgeSetup
        {
            WorkerArgs = ["--fake-attached", "4242", "--fake-live-part-edit", "--fake-live-part-undo-unavailable"],
        });
        await using var client = await bridge.ConnectAsync();
        var (reply, _) = await client.CallAsync("sw_run_snippet", new
        {
            code = LivePartDimensionEdit.Code,
            purpose = "Change the live extrusion length",
            effects = "edits-open-document",
            targets = Targets,
            @params = new { dimension = "D1@Boss-Extrude1", metres = 0.022 },
        });
        var edited = reply["pending"] is null ? reply : await Final(client, reply["id"]!.GetValue<string>());
        var id = edited["changeId"]!.GetValue<string>();
        Assert.Equal("ok", edited["outcome"]!.GetValue<string>());
        Assert.Equal(new string('D', 64), edited["manifestSha256"]!.GetValue<string>());
        Assert.NotNull(edited["backupDir"]);
        Assert.Null(edited["undo"]);
        Assert.False(bridge.Host.Changes.Find(id)!.UndoAvailable);
    }

    [Fact]
    public async Task Interrupted_live_edit_keeps_both_archives_and_releases_the_write_slot()
    {
        await using var bridge = await Ready(new BridgeSetup
        {
            WorkerArgs = ["--fake-attached", "4242", "--fake-live-part-edit", "--fake-stop-after-acting"],
            InlineWindow = TimeSpan.FromMilliseconds(100),
        });
        await using var client = await bridge.ConnectAsync();
        var (reply, _) = await client.CallAsync("sw_run_snippet", new
        {
            code = LivePartDimensionEdit.Code,
            purpose = "Change the live extrusion length",
            effects = "edits-open-document",
            targets = Targets,
            @params = new { dimension = "D1@Boss-Extrude1", metres = 0.022 },
        });
        var result = reply["pending"] is null ? reply : await Final(client, reply["id"]!.GetValue<string>());
        Assert.Equal("partial", result["outcome"]!.GetValue<string>());
        Assert.EndsWith("live-baseline.SLDPRT", result["liveBackup"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.EndsWith("backup.SLDPRT", result["diskBackup"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Null(result["undo"]);
        var change = bridge.Host.Changes.Find(result["changeId"]!.GetValue<string>())!;
        Assert.DoesNotContain(change.Stages, step => step.Stage is ChangeStage.NeedsRecovery or ChangeStage.RestorePending);
        Assert.Null(bridge.Host.Changes.SlotStatus);
    }

    [Fact]
    public async Task Explicit_undo_reviews_and_backs_up_known_later_contents_as_a_new_change()
    {
        var presenter = new Presenter();
        await using var bridge = await Ready(new BridgeSetup
        {
            WorkerArgs = ["--fake-attached", "4242", "--fake-closed-step", "--fake-step-restore"],
            InlineWindow = TimeSpan.FromMilliseconds(100),
            WriteApprovalPresenter = presenter,
        });
        await using var client = await bridge.ConnectAsync();
        var (export, _) = await client.CallAsync("sw_run_snippet", new
        {
            code = ClosedStepPlan.SupportedCode,
            purpose = "Export the reviewed fixture",
            effects = "writes-new-files",
            targets = Targets,
            outputFolder = Output,
            @params = new { fileName = Leaf },
        });
        var exportId = export["id"]!.GetValue<string>();
        var (exportReview, exportDecision) = await presenter.Next();
        Assert.Contains(exportReview.Paths, path => path.Path == Path.Combine(Output, "sibling.txt") &&
            path.BeforeSha256 == new string('f', 64));
        exportDecision.SetResult(true);
        var exported = await Final(client, exportId);
        Assert.Equal(Leaf, exported["fileName"]!.GetValue<string>());
        Assert.Equal("backup", exported["undo"]!.GetValue<string>());

        var (invalid, invalidError) = await client.CallAsync("sw_undo_change", new { changeId = exportId, route = "undo" });
        Assert.True(invalidError);
        Assert.Equal("invalid_argument", invalid["error"]!["code"]!.GetValue<string>());
        var (pending, pendingError) = await client.CallAsync("sw_undo_change", new { changeId = exportId });
        Assert.False(pendingError, pending.ToJsonString());
        var undoId = pending["id"]!.GetValue<string>();
        Assert.NotEqual(exportId, undoId);
        var (review, confirm) = await presenter.Next();
        Assert.Equal("Restore", review.Action);
        Assert.Equal(Path.Combine(Output, Leaf), review.Destination);
        Assert.Contains("differs from the published receipt", review.Purpose, StringComparison.Ordinal);
        Assert.Contains("separate backup", review.Purpose, StringComparison.Ordinal);
        Assert.Null(review.Code);
        Assert.Collection(review.Paths, current => Assert.Equal(new string('d', 64), current.BeforeSha256),
            archive => Assert.Equal(new string('e', 64), archive.BeforeSha256),
            sibling => Assert.Equal(Path.Combine(Output, "sibling.txt"), sibling.Path));
        var record = bridge.Host.Changes.Find(undoId)!;
        var approved = WriteRestoreRequest.Parse(record.Approval!.Value);
        Assert.Equal(exportId, approved.Plan.PriorChangeId);
        Assert.Contains(approved.Plan.OutputTree!, entry => entry.RelativePath == "sibling.txt");
        Assert.Equal(review.PlanSha256, approved.PlanHash);
        confirm.SetResult(true);
        var restored = await Final(client, undoId);
        Assert.True(restored["ok"]!.GetValue<bool>(), restored.ToJsonString());
        Assert.Equal("restored", restored["outcome"]!.GetValue<string>());
        Assert.Equal(Leaf, restored["fileName"]!.GetValue<string>());
        Assert.Equal("backup", restored["undo"]!.GetValue<string>());
        Assert.True(bridge.Host.Changes.Find(undoId)!.UndoAvailable);
    }

    [Theory]
    [InlineData(false, "restored", "restored")]
    [InlineData(false, "conflict", "partial")]
    [InlineData(false, "verified", "verify_incomplete")]
    [InlineData(true, "restored", "verify_incomplete")]
    public async Task Restart_reconciles_an_interrupted_act_but_never_rolls_back_verifying(bool verifying, string receipt, string outcome)
    {
        var interrupted = string.Empty;
        await using var bridge = await Ready(new BridgeSetup
        {
            WorkerArgs = ["--fake-attached", "4242", "--fake-step-recover", receipt],
            BeforeStart = data => interrupted = SeedInterrupted(data, verifying, recordFailure: receipt == "restored" && !verifying),
        });
        await using var client = await bridge.ConnectAsync();
        var report = await Final(client, interrupted);
        Assert.Equal(outcome, report["outcome"]!.GetValue<string>());
        var durable = bridge.Host.Changes.Find(interrupted)!;
        Assert.Equal(!verifying, durable.Stages.Any(step => step.Stage == ChangeStage.RestorePending));
        Assert.Equal(verifying, durable.UndoAvailable);
        if (verifying)
        {
            Assert.Equal("verify_incomplete", report["error"]!["code"]!.GetValue<string>());
            Assert.Equal("backup", report["undo"]!.GetValue<string>());
        }
        else
        {
            Assert.Equal(receipt, report["recovery"]!["stage"]!.GetValue<string>());
            Assert.Equal(receipt == "restored" ? "query_failed" : "bridge_restarted", report["error"]!["code"]!.GetValue<string>());
            Assert.Null(bridge.Host.Changes.SlotStatus);
            if (receipt == "restored")
                Assert.Equal("Act failed.", report["interruption"]!["error"]!["message"]!.GetValue<string>());
            if (receipt == "conflict")
                Assert.Equal("The destination is open in SolidWorks.", report["recovery"]!["detail"]!.GetValue<string>());
        }
    }

    // The headline the agent reads (error.message) and the user sees (summary): why the change failed comes first, and recovery
    // is mentioned only where there was something to recover.
    [Theory]
    [InlineData("restored-unpublished", false, "Act failed. Nothing was published.")]
    [InlineData("restored-unpublished", true, "Act failed. Nothing was published. Other watched state remains unresolved: inspect the changed document first.")]
    [InlineData("restored", false, "Act failed. The requested file change did not complete. Recovery restored and verified its original baseline.")]
    [InlineData("conflict", false, "Act failed. Recovery preserved paths whose ownership or expected content could not be established. See the affected files in the recovery report.")]
    public async Task An_interrupted_change_leads_with_why_it_failed(string receipt, bool unreconciled, string headline)
    {
        var interrupted = string.Empty;
        var finding = unreconciled ? new JobFinding("writeScopeUnreconciled", Source, "An open model changed during export.") : null;
        await using var bridge = await Ready(new BridgeSetup
        {
            WorkerArgs = ["--fake-attached", "4242", "--fake-step-recover", receipt],
            BeforeStart = data => interrupted = SeedInterrupted(data, verifying: false, recordFailure: true, finding: finding),
        });
        await using var client = await bridge.ConnectAsync();

        var report = await Final(client, interrupted);

        Assert.Equal(headline, (string?)report["error"]?["message"]);
        Assert.Equal("query_failed: " + headline, (string?)report["summary"]);
    }

    [Fact]
    public async Task A_restored_destination_with_lost_publication_evidence_reports_partial_recovery()
    {
        var interrupted = string.Empty;
        var finding = new JobFinding("writeScopeUnreconciled", Source, "Continuous observation of the approved source was lost.");
        await using var bridge = await Ready(new BridgeSetup
        {
            WorkerArgs = ["--fake-attached", "4242", "--fake-step-recover", "restored"],
            BeforeStart = data => interrupted = SeedInterrupted(data, verifying: false, recordFailure: true, finding: finding),
        });
        await using var client = await bridge.ConnectAsync();

        var report = await Final(client, interrupted);

        Assert.Equal("partial", (string?)report["outcome"]);
        Assert.Equal("restored", (string?)report["recovery"]?["stage"]);
        Assert.Equal("approved destinations", (string?)report["restoreScope"]);
        Assert.Equal("Act failed.", (string?)report["interruption"]?["error"]?["message"]);
        var unresolved = Assert.Single(Assert.IsType<JsonArray>(report["unreconciledFindings"]));
        Assert.Equal(finding.Kind, (string?)unresolved?["kind"]);
        Assert.Equal(finding.Path, (string?)unresolved?["path"]);
        Assert.Equal(finding.Detail, (string?)unresolved?["detail"]);
        Assert.Null(bridge.Host.Changes.SlotStatus);
    }

    [Fact]
    public async Task A_retryable_recovery_receipt_is_recorded_before_recovery_finishes()
    {
        var interrupted = string.Empty;
        await using var bridge = await Ready(new BridgeSetup
        {
            WorkerArgs = ["--fake-attached", "4242", "--fake-step-recover", "retryable-then-restored"],
            BeforeStart = data => interrupted = SeedInterrupted(data, verifying: false, recordFailure: true),
        });
        await using var client = await bridge.ConnectAsync();
        var report = await Final(client, interrupted);
        Assert.Equal("restored", report["outcome"]!.GetValue<string>());
        Assert.Equal("restored", report["recovery"]!["stage"]!.GetValue<string>());
        Assert.Equal("query_failed", report["error"]!["code"]!.GetValue<string>());
        var durable = bridge.Host.Changes.Find(interrupted)!;
        Assert.Equal("retryable", durable.Recovery!["stage"]!.GetValue<string>());
        Assert.Null(bridge.Host.Changes.SlotStatus);
    }

    [Fact]
    public async Task Restart_releases_the_slot_with_a_named_conflict_when_the_original_process_has_exited()
    {
        var clock = new EarlyRecoveryClock();
        var interrupted = string.Empty;
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            Time = clock,
            IsRunning = (_, _) => false,
            BeforeStart = data => interrupted = SeedInterrupted(data, verifying: false),
        });
        await using var client = await bridge.ConnectAsync();
        var cancel = TestContext.Current.CancellationToken;
        await clock.GraceArmed.Task.WaitAsync(TimeSpan.FromSeconds(10), cancel);
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(TimeSpan.FromSeconds(1), await clock.RemainingArmed.Task.WaitAsync(TimeSpan.FromSeconds(3), cancel));
        Assert.Equal(ChangeStage.NeedsRecovery, bridge.Host.Changes.Find(interrupted)!.Stage);
        clock.Advance(TimeSpan.FromSeconds(1));
        var report = await Final(client, interrupted);
        Assert.Equal("partial", report["outcome"]!.GetValue<string>());
        Assert.Equal("sw_lost", report["error"]!["code"]!.GetValue<string>());
        Assert.Equal(Path.Combine(Output, Leaf), report["recovery"]!["destination"]!.GetValue<string>());
        Assert.Null(bridge.Host.Changes.SlotStatus);
        Assert.True(clock.Disposed.Task.IsCompletedSuccessfully);
        Assert.DoesNotContain(bridge.Host.Changes.Find(interrupted)!.Stages, step => step.Stage == ChangeStage.RestorePending);
    }

    private sealed class EarlyRecoveryClock : TimeProvider
    {
        private long _ticks;
        public TaskCompletionSource<RecoveryTimer> GraceArmed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<TimeSpan> RemainingArmed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void Advance(TimeSpan by)
        {
            Interlocked.Add(ref _ticks, by.Ticks);
            GraceArmed.Task.GetAwaiter().GetResult().Fire();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (period == Timeout.InfiniteTimeSpan && dueTime == TimeSpan.FromSeconds(5) && !GraceArmed.Task.IsCompleted)
            {
                var timer = new RecoveryTimer(callback, state, RemainingArmed, Disposed);
                GraceArmed.TrySetResult(timer);
                return timer;
            }
            return TimeProvider.System.CreateTimer(callback, state, dueTime, period);
        }

        public sealed class RecoveryTimer(TimerCallback callback, object? state, TaskCompletionSource<TimeSpan> rearmed,
            TaskCompletionSource disposed) : ITimer
        {
            public void Fire()
            {
                if (!disposed.Task.IsCompleted)
                    callback(state);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (disposed.Task.IsCompleted || period != Timeout.InfiniteTimeSpan)
                    return false;
                if (dueTime < TimeSpan.FromSeconds(5))
                    rearmed.TrySetResult(dueTime);
                return true;
            }

            public void Dispose() => disposed.TrySetResult();

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    [Fact]
    public async Task Recovery_waits_for_the_next_eligible_attachment_after_solidworks_exits()
    {
        var clock = new EarlyRecoveryClock();
        var interrupted = string.Empty;
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            Time = clock,
            WorkerArgs = ["--fake-attach-later", "4343", "800", "--fake-step-recover", "restored"],
            IsRunning = (pid, _) => pid == 4343,
            BeforeStart = data => interrupted = SeedInterrupted(data, verifying: false, recordFailure: true, fault: ErrorCode.SwLost),
        });
        await clock.GraceArmed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await using var client = await bridge.ConnectAsync();
        var report = await Final(client, interrupted);
        Assert.Equal("restored", report["outcome"]!.GetValue<string>());
        Assert.Equal("restored", report["recovery"]!["stage"]!.GetValue<string>());
        Assert.Equal("sw_lost", report["error"]!["code"]!.GetValue<string>());
        Assert.Null(bridge.Host.Changes.SlotStatus);
        Assert.True(clock.Disposed.Task.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Stopping_disposes_the_attachment_grace_timer_without_finishing_recovery()
    {
        var clock = new EarlyRecoveryClock();
        var interrupted = string.Empty;
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            Time = clock,
            IsRunning = (_, _) => false,
            BeforeStart = data => interrupted = SeedInterrupted(data, verifying: false),
        });
        await clock.GraceArmed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await bridge.Host.StopAsync();
        Assert.True(clock.Disposed.Task.IsCompletedSuccessfully);
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(ChangeStage.NeedsRecovery, bridge.Host.Changes.Find(interrupted)!.Stage);
    }

    private static string SeedInterrupted(SwAgent.Core.DataRoot data, bool verifying, bool recordFailure = false,
        ErrorCode fault = ErrorCode.QueryFailed, JobFinding? finding = null)
    {
        var store = new ChangeHistory(data.ChangesDir, TimeProvider.System);
        var pinned = new InstanceRef(4242, new DateTimeOffset(2026, 11, 18, 8, 0, 0, TimeSpan.Zero));
        var owner = new ChangeOwner("test", "original agent");
        var raw = JsonSerializer.SerializeToElement(new { effects = "writes-new-files" });
        Assert.True(store.TryAdmit(owner, new ChangeInstance(pinned.Pid, pinned.Start), SnippetRequest.Tool,
            "Interrupted export", raw, out var change, ChangePolicy.Admitted(SafetyMode.Guarded)));
        var plan = new ClosedStepPlan(pinned, ClosedStepPlan.SupportedCode, Source,
            new WriteFileState(new WriteFileIdentity(1, 2, 3), 1, new string('a', 64)),
            Output, new WriteFileIdentity(1, 4, 5), Leaf, null, "Default");
        var intent = new WriteActRequest(change.Id, owner.SessionId, Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan);
        store.Advance(change.Id, ChangeStage.Queued, ChangeStage.Preflight);
        store.Advance(change.Id, ChangeStage.Preflight, ChangeStage.Confirming, intent.ToPayload());
        store.Advance(change.Id, ChangeStage.Confirming, ChangeStage.Backup);
        store.Advance(change.Id, ChangeStage.Backup, ChangeStage.Acting);
        if (verifying)
            store.Advance(change.Id, ChangeStage.Acting, ChangeStage.Verifying);
        else if (recordFailure)
        {
            var interruption = ToolResult.Failure(fault, "Act failed.");
            if (finding is not null)
                interruption = JobResults.WithFindings(interruption, [finding], CallerInfo.Windows, drives: null);
            store.Advance(change.Id, ChangeStage.Acting, ChangeStage.NeedsRecovery, interruption: interruption);
        }
        return change.Id;
    }

    private static async Task<BridgeUnderTest> Ready(BridgeSetup setup)
    {
        var bridge = await BridgeUnderTest.StartAsync(setup);
        await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot() is { Attached.Pid: 4242, State: BridgeState.Ready },
            TimeSpan.FromSeconds(10), "the bound fake instance");
        return bridge;
    }

    private static async Task<JsonObject> Final(BridgeUnderTest.Client client, string id)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var (reply, _) = await client.CallAsync("sw_change", new { id, waitSeconds = 1 });
            if (reply["pending"] is null)
                return reply;
        }
        throw new TimeoutException("The coordinated change did not finish.");
    }

    private sealed class FixedMode(SafetyMode mode) : ISafetyModeSource
    {
        public SafetyMode Current => mode;
    }

    private sealed class Presenter : IWriteApprovalPresenter
    {
        private readonly Channel<(WriteApproval Review, TaskCompletionSource<bool> Decision)> _prompts = Channel.CreateUnbounded<(WriteApproval, TaskCompletionSource<bool>)>();
        private int _shown;

        public int Shown => Volatile.Read(ref _shown);

        public async Task<bool> PresentAsync(WriteApproval approval, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _shown);
            var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await _prompts.Writer.WriteAsync((approval, decision), cancellationToken).ConfigureAwait(false);
            return await decision.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        public async Task<(WriteApproval Review, TaskCompletionSource<bool> Decision)> Next() =>
            await _prompts.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }
}
