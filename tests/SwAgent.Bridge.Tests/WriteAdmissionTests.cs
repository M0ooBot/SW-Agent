using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Slots;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Worker;
using SwAgent.Core.Ipc;
using SwAgent.Core;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Win32.Files;
using Xunit;

namespace SwAgent.Bridge.Tests;

public sealed class WriteAdmissionTests
{
    private static readonly string[] VerifiedAssemblyRevisions = ["32.5.0", "34.1.1", "34.0.0"];

    private static BridgeSetup Setup() => new()
    {
        WorkerArgs = ["--fake-attached", "4242"],
        InlineWindow = TimeSpan.FromMilliseconds(200),
        SessionGrace = TimeSpan.FromSeconds(1),
    };

    [Fact]
    public async Task Held_export_preflight_is_visible_refuses_competitors_and_only_owner_can_cancel()
    {
        await using var bridge = await Ready(Setup());
        await using var owner = await bridge.ConnectAsync();
        await using var other = await bridge.ConnectAsync();
        var (admitted, isError) = await owner.CallAsync("sw_run_snippet", Export(slow: true));
        Assert.False(isError);
        Assert.True(admitted["pending"]!.GetValue<bool>());
        var id = admitted["id"]!.GetValue<string>();
        Assert.StartsWith("c_", id);

        var (busy, busyError) = await other.CallAsync("sw_run_snippet", Export(slow: false));
        Assert.True(busyError);
        Assert.Equal("write_busy", Code(busy));
        Assert.Equal(id, busy["busy"]!["changeId"]!.GetValue<string>());
        Assert.NotNull(busy["busy"]!["session"]);
        Assert.NotNull(busy["busy"]!["agent"]);
        Assert.NotNull(busy["busy"]!["since"]);
        var holder = busy["queueReceipt"]!["blockedBy"]!;
        Assert.Equal("write-slot", busy["queueReceipt"]!["resource"]!.GetValue<string>());
        Assert.Equal("change", holder["kind"]!.GetValue<string>());
        Assert.Equal(id, holder["changeId"]!.GetValue<string>());
        Assert.Equal("sw_run_snippet", holder["tool"]!.GetValue<string>());
        Assert.Equal(busy["busy"]!["stage"]!.GetValue<string>(), holder["stage"]!.GetValue<string>());
        Assert.Equal(busy["busy"]!["agent"]!.GetValue<string>(), holder["agent"]!.GetValue<string>());
        Assert.Equal(busy["busy"]!["session"]!.GetValue<string>(), holder["session"]!.GetValue<string>());
        Assert.StartsWith("s-", holder["session"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.False(holder["yours"]!.GetValue<bool>());
        Assert.False(busy["busy"]!["yours"]!.GetValue<bool>());
        Assert.True(holder["elapsedMs"]!.GetValue<long>() >= 0);
        var (liveBusy, liveBusyError) = await other.CallAsync("sw_run_snippet", LiveEdit());
        Assert.True(liveBusyError);
        Assert.Equal("write_busy", Code(liveBusy));
        Assert.Equal(id, liveBusy["busy"]!["changeId"]!.GetValue<string>());
        var (status, _) = await other.CallAsync("sw_status");
        Assert.Equal(id, status["writeChange"]!["changeId"]!.GetValue<string>());
        var reason = await bridge.Host.PinAsync(null);
        Assert.Contains(id, reason, StringComparison.Ordinal);

        var (denied, deniedError) = await other.CallAsync("sw_cancel", new { id });
        Assert.True(deniedError);
        Assert.Equal("not_owner", Code(denied));
        var (_, cancelError) = await owner.CallAsync("sw_cancel", new { id });
        Assert.False(cancelError);

        var final = await PollFinal(other, id);
        Assert.Equal("cancelled", Code(final));
        Assert.Equal(id, final["changeId"]!.GetValue<string>());
        Assert.Equal(ChangeStage.Done, bridge.Host.Changes.Find(id)!.Stage);
        Assert.Null(bridge.Host.Changes.Active());
    }

    [Fact]
    public async Task Owner_dropping_the_pipe_cancels_its_preflight_after_grace()
    {
        await using var bridge = await Ready(Setup());
        string id;
        await using (var owner = await bridge.ConnectAsync())
        {
            var (pending, _) = await owner.CallAsync("sw_run_snippet", Export(slow: true));
            id = pending["id"]!.GetValue<string>();
        }

        Assert.NotNull(bridge.Host.Changes.Active());
        await using var other = await bridge.ConnectAsync();
        var final = await PollFinal(other, id);
        Assert.Equal("cancelled", Code(final));
        Assert.Equal(ChangeStage.Done, bridge.Host.Changes.Find(id)!.Stage);
    }

    [Fact]
    public async Task Declared_live_edit_reaches_only_the_worker_ownership_inspection()
    {
        await using var bridge = await Ready(Setup());
        await using var client = await bridge.ConnectAsync();
        var (answer, _) = await client.CallAsync("sw_run_snippet", LiveEdit());
        if (answer["pending"] is not null)
            answer = await PollFinal(client, answer["id"]!.GetValue<string>());

        Assert.Equal("preflight_failed", Code(answer));
        Assert.Contains("Inspected edits-open-document targets: doc:Part1.", answer.ToJsonString(), StringComparison.Ordinal);
        var change = bridge.Host.Changes.Find(answer["changeId"]!.GetValue<string>())!;
        Assert.DoesNotContain(change.Stages, step => step.Stage == ChangeStage.Acting);
        Assert.False(change.UndoAvailable);
        Assert.Null(bridge.Host.Changes.Active());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Raw_Save3_does_not_get_an_act_grant_from_the_live_edit_effect(bool appendToApprovedBody)
    {
        const string target = @"C:\models\active.sldprt";
        const string rawSave = "var other = (ModelDoc2)ctx.Sw.ActiveDoc; int errors = 0, warnings = 0; other.Save3(0, ref errors, ref warnings);";
        var setup = Setup();
        await using var bridge = await Ready(setup with { WorkerArgs = [.. setup.WorkerArgs, "--fake-live-part-edit"] });
        await using var client = await bridge.ConnectAsync();
        var (answer, _) = await client.CallAsync("sw_run_snippet", new
        {
            code = appendToApprovedBody ? LivePartDimensionEdit.Code + " " + rawSave : rawSave,
            purpose = "Refuse an undeclared raw save in an in-memory edit",
            effects = "edits-open-document",
            targets = new[] { target },
            @params = new { dimension = "D1@Boss-Extrude1", metres = 0.022 },
        });
        if (answer["pending"] is not null)
            answer = await PollFinal(client, answer["id"]!.GetValue<string>());

        Assert.Equal("preflight_failed", Code(answer));
        Assert.Contains("Inspected edits-open-document targets", answer.ToJsonString(), StringComparison.Ordinal);
        var change = bridge.Host.Changes.Find(answer["changeId"]!.GetValue<string>())!;
        Assert.Equal([ChangeStage.Queued, ChangeStage.Preflight, ChangeStage.Done], change.Stages.Select(step => step.Stage));
        Assert.Null(change.Approval);
        Assert.False(change.UndoAvailable);
    }

    [Fact]
    public async Task Public_change_replays_the_document_refusal_with_referencing_parent_details()
    {
        const string child = @"C:\models\child.sldprt";
        const string parent = @"C:\models\parent.sldasm";
        const string reason = $"Live write to '{child}' (visible open document) needs a verified backup route that preserves the document's identity, references, save flag, and live edits, plus a restore round trip for distinct live and disk states. Referencing documents outside the declared targets: '{parent}' (save flag set). Their live and disk states must be preserved if a restore would close or reload them.";
        var setup = Setup();
        await using var bridge = await Ready(setup with { WorkerArgs = [.. setup.WorkerArgs, "--fake-document-refusal", reason] });
        await using var client = await bridge.ConnectAsync();
        var (answer, _) = await client.CallAsync("sw_run_snippet", new
        {
            code = "throw new InvalidOperationException();",
            purpose = "Inspect a live document referenced by an open assembly",
            effects = "edits-open-document",
            targets = new[] { child },
        });
        if (answer["pending"] is not null)
            answer = await PollFinal(client, answer["id"]!.GetValue<string>());

        Assert.Equal("preflight_failed", Code(answer));
        Assert.Equal(reason, answer["error"]!["message"]!.GetValue<string>());
        var changeId = answer["changeId"]!.GetValue<string>();
        await using var reader = await bridge.ConnectAsync();
        var replay = await PollFinal(reader, changeId);
        Assert.Equal("preflight_failed", Code(replay));
        Assert.Equal(reason, replay["error"]!["message"]!.GetValue<string>());
        var change = bridge.Host.Changes.Find(changeId)!;
        Assert.DoesNotContain(change.Stages, step => step.Stage == ChangeStage.Acting);
        Assert.False(change.UndoAvailable);
        Assert.Null(bridge.Host.Changes.Active());
    }

    [Fact]
    public async Task Completed_checks_produce_durable_capability_refusal_without_running_snippet()
    {
        await using var bridge = await Ready(Setup());
        await using var client = await bridge.ConnectAsync();
        var (answer, _) = await client.CallAsync("sw_run_snippet", Export(slow: false));
        if (answer["pending"] is not null)
            answer = await PollFinal(client, answer["id"]!.GetValue<string>());
        Assert.Equal("preflight_failed", Code(answer));
        Assert.Equal("capability", answer["diagnostic"]!["kind"]!.GetValue<string>());
        Assert.NotNull(answer["preflight"]);
        var saved = bridge.Host.Changes.Find(answer["changeId"]!.GetValue<string>())!;
        Assert.Equal("throw new InvalidOperationException();", saved.Request.GetProperty("original").GetProperty("code").GetString());
        Assert.Equal(4242, saved.Instance.Pid);
        Assert.DoesNotContain(saved.Stages, step => step.Stage == ChangeStage.Acting);
        Assert.False(saved.UndoAvailable);
    }

    [Fact]
    public async Task Query_observation_is_additive_and_its_token_binds_the_durable_write_request()
    {
        await using var bridge = await Ready(AgentSetup("observed-write"));
        await using var client = await bridge.ConnectAsync();
        const string target = "doc:Part1";
        var (plain, plainError) = await client.CallAsync("sw_query", new { code = "echo" });
        Assert.False(plainError);
        Assert.Null(plain["observation"]);

        var (read, _) = await client.CallAsync("sw_query", new { code = "sleep:350", observeDocument = "DOC:Part1" });
        while (read["pending"] is not null)
            (read, _) = await client.CallAsync("sw_change", new { id = read["id"]!.GetValue<string>(), waitSeconds = 5 });
        Assert.True(read["ok"]!.GetValue<bool>());
        Assert.Equal(target, read["value"]!.GetValue<string>());
        var token = read["observation"]!["stateToken"]!.GetValue<string>();

        var (write, _) = await client.CallAsync("sw_run_snippet", AgentEdit("state-key", expectedState: token));
        if (write["pending"] is not null)
            write = await PollFinal(client, write["id"]!.GetValue<string>());
        Assert.Equal("success", write["outcome"]!.GetValue<string>());
        var record = bridge.Host.Changes.Find(write["changeId"]!.GetValue<string>())!;
        Assert.Equal(token, record.Request.GetProperty("original").GetProperty("expectedState").GetString());
        // An edit that needed no tray confirmation (SPEC/11 §9).
        Assert.Equal("guarded", record.Request.GetProperty("safetyMode").GetString());
        Assert.Equal(ChangePolicy.ConsentNotRequired, record.Policy!.Consent);
        Assert.Equal(ChangePolicy.ConsentNotRequired, write["policy"]!["consent"]!.GetValue<string>());
        Assert.Equal(token, AgentWriteActRequest.Parse(record.Approval!.Value).Plan.Request.ExpectedState);

        var (replayed, replayError) = await client.CallAsync("sw_run_snippet", AgentEdit("state-key", expectedState: token));
        Assert.False(replayError);
        Assert.Equal(record.Id, replayed["changeId"]!.GetValue<string>());
        var (conflict, conflictError) = await client.CallAsync("sw_run_snippet", AgentEdit("state-key", expectedState: token + "changed"));
        Assert.True(conflictError);
        Assert.Equal("invalid_argument", Code(conflict));
        Assert.Single(bridge.Host.Changes.Recent(10));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stale_state_is_durable_and_refused_before_act_even_after_approval(bool afterApproval)
    {
        var approval = new FixedApproval(true);
        await using var bridge = await Ready(AgentSetup(afterApproval ? "observed-drift" : "observed-write") with
        {
            WriteApprovalPresenter = approval,
        });
        await using var client = await bridge.ConnectAsync();
        var (read, _) = await client.CallAsync("sw_query", new { code = "echo", observeDocument = "doc:Part1" });
        while (read["pending"] is not null)
            (read, _) = await client.CallAsync("sw_change", new { id = read["id"]!.GetValue<string>(), waitSeconds = 5 });
        var token = read["observation"]!["stateToken"]!.GetValue<string>();

        var expected = afterApproval ? token : token + "changed";
        var (write, _) = await client.CallAsync("sw_run_snippet", AgentEdit("stale-key",
            discardUnsaved: afterApproval, expectedState: expected));
        if (write["pending"] is not null)
            write = await PollFinal(client, write["id"]!.GetValue<string>());
        Assert.Equal("preflight_failed", Code(write));
        Assert.False(write["actDispatched"]!.GetValue<bool>());
        Assert.Equal("stale-state", write["diagnostic"]!["kind"]!.GetValue<string>());
        Assert.Contains("observeDocument", write["diagnostic"]!["nextStep"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(expected, write["expectedState"]!.GetValue<string>());
        Assert.Equal(5, write["observation"]!["stamp"]!.GetValue<int>());
        Assert.Equal(afterApproval, approval.Review is not null);
        var id = write["changeId"]!.GetValue<string>();
        var record = bridge.Host.Changes.Find(id)!;
        Assert.DoesNotContain(record.Stages, step => step.Stage == ChangeStage.Acting);
        var replayed = await PollFinal(client, id);
        Assert.True(JsonNode.DeepEquals(write["observation"], replayed["observation"]));
    }

    [Fact]
    public async Task Expected_state_requires_negotiation_and_an_advertised_worker_capability()
    {
        await using var bridge = await Ready(AgentSetup("ok"));
        await using var client = await bridge.ConnectAsync();
        var (legacy, legacyError) = await client.CallAsync("sw_run_snippet", new
        {
            code = "ctx.SetResult(1);", purpose = "Read a value", effects = "read-only", expectedState = "token",
        });
        Assert.True(legacyError);
        Assert.Equal("invalid_argument", Code(legacy));

        var (guard, guardError) = await client.CallAsync("sw_run_snippet", AgentEdit("old-worker", expectedState: "token"));
        Assert.True(guardError);
        Assert.Equal("capability", guard["diagnostic"]!["kind"]!.GetValue<string>());
        Assert.False(guard["actDispatched"]!.GetValue<bool>());
        Assert.Empty(bridge.Host.Changes.Recent(10));
    }

    [Fact]
    public async Task Bridge_start_clears_interrupted_save_set_content_without_removing_other_data()
    {
        using var folder = new TempFolder();
        const string id = "c_00000000000000000000000001";
        var data = new DataRoot(folder.Path);
        var preflight = AgentFirstSaveSetScope.PreflightDirectory(data.Root, id);
        var content = Path.Combine(preflight, AgentFirstSaveSetScope.PreflightContentName);
        var retainedCheckpoint = Path.Combine(data.BackupsDir, id, "checkpoint.json");
        AtomicFile.Write(content, "{}"u8);
        AtomicFile.Write(content + ".dead-worker.tmp", "{}"u8);
        AtomicFile.Write(retainedCheckpoint, "{}"u8);

        await using var bridge = await Ready(Setup() with { ExistingDataRoot = data });

        Assert.False(Directory.Exists(preflight));
        Assert.True(File.Exists(retainedCheckpoint));
    }

    [Fact]
    public async Task Negotiated_request_key_recovers_the_original_change_after_acknowledgement_loss()
    {
        using var folder = new TempFolder();
        var setup = AgentSetup("ack-loss") with
        {
            ExistingDataRoot = new DataRoot(folder.Path),
            InlineWindow = TimeSpan.FromSeconds(8),
        };
        var request = AgentEdit("loss-1");
        string id;
        await using (var bridge = await Ready(setup))
        {
            await using (var owner = await bridge.ConnectAsync())
            {
                var (status, _) = await owner.CallAsync("sw_status");
                Assert.Contains("agent-v1", status["writeCapabilities"]!["acceptedContracts"]!
                    .AsArray().Select(contract => contract!.GetValue<string>()));
                var arguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(request))!;
                using var lostAcknowledgement = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
                var awaitingResponse = owner.Mcp.CallToolAsync("sw_run_snippet", arguments, cancellationToken: lostAcknowledgement.Token);
                await FakeWorkers.Until(() => bridge.Host.Changes.SlotStatus is { Stage: "acting" },
                    TimeSpan.FromSeconds(5), "the negotiated act boundary");
                id = bridge.Host.Changes.SlotStatus!.ChangeId;
                await lostAcknowledgement.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { _ = await awaitingResponse; });
            }

            await using var other = await bridge.ConnectAsync();
            var (replayed, isError) = await other.CallAsync("sw_run_snippet", request);
            Assert.False(isError);
            Assert.Equal(id, (replayed["id"] ?? replayed["changeId"])!.GetValue<string>());
            var (mismatch, mismatchError) = await other.CallAsync("sw_run_snippet", AgentEdit("loss-1", "verified-only"));
            Assert.True(mismatchError);
            Assert.Equal("invalid_argument", Code(mismatch));

            var final = await PollFinal(other, id);
            Assert.Equal("success", final["outcome"]!.GetValue<string>());
            Assert.Equal("agent-managed", final["recoveryPolicy"]!.GetValue<string>());
            Assert.Equal("manual-checked-copy", final["recoveryGuarantee"]!.GetValue<string>());
            Assert.True(final["actDispatched"]!.GetValue<bool>());
            var saved = Assert.Single(bridge.Host.Changes.Recent(10));
            Assert.Single(saved.Stages, step => step.Stage == ChangeStage.Acting);
        }

        await using var restarted = await Ready(setup);
        await using var reader = await restarted.ConnectAsync();
        var (durable, durableError) = await reader.CallAsync("sw_run_snippet", request);
        Assert.False(durableError);
        Assert.Equal(id, durable["changeId"]!.GetValue<string>());
        Assert.Single(restarted.Host.Changes.Recent(10));
    }

    [Theory]
    [InlineData("missing-baseline", "agent-managed", "failed", false, "Required live baseline")]
    [InlineData("ok", "verified-only", "failed", false, "Verified automatic reversal")]
    [InlineData("partial", "agent-managed", "partial", true, "stopped after act")]
    [InlineData("live-edit-wrong", "agent-managed", "partial", true, "did not prove the live checkpoint")]
    public async Task Negotiated_write_reports_required_protections_and_releases_the_slot(
        string mode, string policy, string outcome, bool actDispatched, string reason)
    {
        await using var bridge = await Ready(AgentSetup(mode));
        await using var client = await bridge.ConnectAsync();
        var (result, _) = await client.CallAsync("sw_run_snippet", AgentEdit("case", policy));
        if (result["pending"] is not null)
            result = await PollFinal(client, result["id"]!.GetValue<string>());
        Assert.Equal(outcome, result["outcome"]!.GetValue<string>());
        Assert.Equal(actDispatched, result["actDispatched"]!.GetValue<bool>());
        Assert.Contains(reason, result["diagnostic"]!["failingPrerequisite"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(actDispatched, Assert.Single(bridge.Host.Changes.Recent(10)).Stages.Any(step => step.Stage == ChangeStage.Acting));
        Assert.Null(bridge.Host.Changes.Active());
    }

    [Theory]
    [InlineData(false, "not_confirmed")]
    [InlineData(true, "preflight_failed")]
    public async Task Negotiated_write_stops_before_act_on_decline_or_scope_drift(bool approve, string expectedError)
    {
        var presenter = new FixedApproval(approve);
        await using var bridge = await Ready(AgentSetup("scope-drift") with { WriteApprovalPresenter = presenter });
        await using var client = await bridge.ConnectAsync();
        var (result, _) = await client.CallAsync("sw_run_snippet", AgentEdit("scope", discardUnsaved: true));
        if (result["pending"] is not null)
            result = await PollFinal(client, result["id"]!.GetValue<string>());
        Assert.Equal(expectedError, Code(result));
        Assert.False(result["actDispatched"]!.GetValue<bool>());
        Assert.NotNull(presenter.Review);
        Assert.Equal("edits-open-document", presenter.Review!.Effect);
        var saved = Assert.Single(bridge.Host.Changes.Recent(10));
        Assert.Contains(saved.Stages, step => step.Stage == ChangeStage.Confirming);
        Assert.DoesNotContain(saved.Stages, step => step.Stage == ChangeStage.Acting);
        Assert.Equal(approve, saved.Stages.Any(step => step.Stage == ChangeStage.Backup));
        Assert.Null(bridge.Host.Changes.Active());
        // Only an attempt that stopped at the confirmation itself could have proceeded with approval.
        var diagnostic = result["diagnostic"]!;
        Assert.Equal(approve ? "scope-drift" : "approval", diagnostic["kind"]!.GetValue<string>());
        Assert.Equal(!approve, diagnostic["approvalCouldProceed"]!.GetValue<bool>());
        if (!approve)
            Assert.Contains("The user declined this change", diagnostic["nextStep"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("expire", "confirmation expired", "expired before the user answered")]
    [InlineData("fail", "could not be displayed", "check that the SW-Agent tray is running")]
    public async Task A_confirmation_that_ends_unanswered_says_why_approval_could_still_proceed(string mode, string error, string nextStep)
    {
        var presenter = new UnansweredApproval(mode == "fail");
        await using var bridge = await Ready(AgentSetup("scope-drift") with
        {
            WriteApprovalPresenter = presenter,
            WriteApprovalTimeout = TimeSpan.FromMilliseconds(300),
        });
        await using var client = await bridge.ConnectAsync();
        var (result, _) = await client.CallAsync("sw_run_snippet", AgentEdit("unanswered-" + mode, discardUnsaved: true));
        if (result["pending"] is not null)
            result = await PollFinal(client, result["id"]!.GetValue<string>());

        Assert.Equal("not_confirmed", Code(result));
        Assert.Contains(error, result["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
        var diagnostic = result["diagnostic"]!;
        Assert.Equal("approval", diagnostic["kind"]!.GetValue<string>());
        Assert.True(diagnostic["approvalCouldProceed"]!.GetValue<bool>());
        Assert.Contains(nextStep, diagnostic["nextStep"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.DoesNotContain("declined", diagnostic["nextStep"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("closed-ok", "34.1.1", "verified")]
    [InlineData("closed-ok", "33.3.0", "unverified-revision")]
    public async Task An_agent_closed_edit_runs_on_a_2026_service_pack_and_on_an_unverified_major(string mode, string revision, string state)
    {
        // SolidWorks 2026 evidence covers every 2026 service pack, and no failure is recorded for 2026 SP1.1. The closed
        // edit row is open, so a major without evidence runs too and discloses it.
        var presenter = new FixedApproval(true);
        var setup = AgentSetup(mode);
        await using var bridge = await Ready(setup with
        {
            WorkerArgs = [.. setup.WorkerArgs, "--fake-revision", revision, "--fake-step-restore", "--fake-step-recover", "restored"],
            WriteApprovalPresenter = presenter,
        });
        await using var client = await bridge.ConnectAsync();
        var (result, _) = await client.CallAsync("sw_run_snippet", new
        {
            code = "ctx.SetResult(42);", purpose = "Edit an independent closed part.", effects = "modifies-models",
            targets = SavedTargets, writeContract = "agent-v1", recoveryPolicy = "agent-managed", activeConfiguration = "Default",
        });
        if (result["pending"] is not null)
            result = await PollFinal(client, result["id"]!.GetValue<string>());

        Assert.NotNull(presenter.Review);
        Assert.Equal("success", result["outcome"]!.GetValue<string>());
        Assert.True(result["actDispatched"]!.GetValue<bool>());
        // Only use outside the verified majors is disclosed.
        if (state == "verified")
            Assert.Null(result["qualification"]);
        else
            Assert.Equal(state, result["qualification"]!["state"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("34.1.1", "verified")]
    [InlineData("32.5.0", "verified")]
    [InlineData("34.0.0", "verified")]
    [InlineData("33.3.0", "unverified-revision")]
    public async Task Status_offers_the_closed_routes_on_every_attached_revision_and_discloses_the_evidence(
        string revision, string exportQualification)
    {
        var setup = AgentSetup("closed-ok");
        await using var bridge = await Ready(setup with
        {
            WorkerArgs = [.. setup.WorkerArgs, "--fake-revision", revision, "--fake-step-restore", "--fake-step-recover", "restored"],
        });
        await using var client = await bridge.ConnectAsync();
        var (status, _) = await client.CallAsync("sw_status");
        var capabilities = status["writeCapabilities"]!;
        foreach (var boundary in new[] { capabilities["export"]!, capabilities["closedNativeEdit"]!,
            capabilities["nativeSave"]!["saveClosedToCurrentPath"]! })
        {
            Assert.Equal("conditional", boundary["state"]!.GetValue<string>());
            Assert.Null(boundary["knownLimit"]);
            Assert.Null(boundary["unmetPrerequisite"]);
        }
        Assert.Equal(exportQualification, capabilities["export"]!["qualification"]!["state"]!.GetValue<string>());
    }

    private static readonly string[] LimitedClosedRows =
    [
        WriteCapabilities.ClosedStep, WriteCapabilities.ClosedStepRestore, WriteCapabilities.ClosedStepRecovery,
        AgentWritePlan.Export, AgentWritePlan.ClosedEdit, StepRevisionQualification.AgentFileRestore,
        StepRevisionQualification.AgentFileRecovery,
    ];

    private static readonly RevisionLimit TestRestoreLimit = new("34.1.1", "Test limit: the backup restore fails on this revision.",
        "https://github.com/M0ooBot/SW-Agent/blob/main/docs/spikes/sp11-standard-routes.md");

    // A recorded failure on 34.1.1 for the closed routes and their restore, in this test's bridge and in its fake worker.
    private static IDisposable UseClosedRestoreLimit() => StepRevisionQualification.UseTableForTests(
        StepRevisionQualification.WithKnownLimitsForTests(LimitedClosedRows.Select(row => (row, TestRestoreLimit))));

    private static string[] ClosedRestoreLimitArgs() =>
        [.. LimitedClosedRows.SelectMany(row => new[] { "--fake-known-limit", row + "@" + TestRestoreLimit.Revision })];

    [Theory]
    [InlineData("34.1.1", true)]
    [InlineData("34.01.1", true)] // the same revision, written differently
    [InlineData("34.1.2", false)] // a limit refuses only its exact revision
    public async Task Status_names_a_recorded_closed_route_limit_only_on_its_exact_revision(string revision, bool limited)
    {
        using var table = UseClosedRestoreLimit();
        var setup = AgentSetup("closed-ok");
        await using var bridge = await Ready(setup with
        {
            WorkerArgs = [.. setup.WorkerArgs, "--fake-revision", revision, "--fake-step-restore", "--fake-step-recover", "restored",
                .. ClosedRestoreLimitArgs()],
        });
        await using var client = await bridge.ConnectAsync();
        var (status, _) = await client.CallAsync("sw_status");
        var capabilities = status["writeCapabilities"]!;
        foreach (var boundary in new[] { capabilities["export"]!, capabilities["closedNativeEdit"]!,
            capabilities["nativeSave"]!["saveClosedToCurrentPath"]! })
        {
            if (!limited)
            {
                Assert.Equal("conditional", boundary["state"]!.GetValue<string>());
                Assert.Null(boundary["knownLimit"]);
                continue;
            }
            Assert.Equal("unavailable", boundary["state"]!.GetValue<string>());
            var limit = boundary["knownLimit"]!;
            Assert.Equal((revision, "2026 SP1.1", TestRestoreLimit.Reason, TestRestoreLimit.Evidence),
                (limit["revision"]!.GetValue<string>(), limit["release"]!.GetValue<string>(), limit["reason"]!.GetValue<string>(),
                    limit["evidence"]!.GetValue<string>()));
            var prerequisite = boundary["unmetPrerequisite"]!.GetValue<string>();
            Assert.Contains($"SolidWorks 2026 SP1.1 (revision {revision})", prerequisite, StringComparison.Ordinal);
            Assert.Contains(TestRestoreLimit.Reason, prerequisite, StringComparison.Ordinal);
            Assert.Contains(TestRestoreLimit.Evidence, prerequisite, StringComparison.Ordinal);
            Assert.Equal(WriteCapabilityStatus.CapabilityNextStep, boundary["nextStep"]!.GetValue<string>());
        }
        // The live routes have no recorded failure and stay available.
        Assert.Equal("conditional", capabilities["liveEdit"]!["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_recorded_limit_refuses_an_agent_export_at_admission_and_a_closed_edit_in_the_worker()
    {
        using var table = UseClosedRestoreLimit();
        var presenter = new FixedApproval(true);
        var setup = AgentSetup("closed-ok");
        await using var bridge = await Ready(setup with
        {
            WorkerArgs = [.. setup.WorkerArgs, "--fake-revision", "34.1.1", "--fake-step-restore", "--fake-step-recover", "restored",
                .. ClosedRestoreLimitArgs()],
            WriteApprovalPresenter = presenter,
        });
        await using var client = await bridge.ConnectAsync();

        var (export, isError) = await client.CallAsync("sw_run_snippet", new
        {
            code = "ctx.SetResult(42);", purpose = "Export an independent closed part.", effects = "writes-new-files",
            targets = SavedTargets, outputFolder = @"C:\Work\output", @params = new { fileName = "fixture.step" },
            writeContract = "agent-v1", recoveryPolicy = "agent-managed",
        });
        Assert.True(isError);
        Assert.Equal("preflight_failed", Code(export));
        Assert.Empty(bridge.Host.Changes.Recent(10)); // refused at admission: no change, no worker job
        var diagnostic = export["diagnostic"]!;
        Assert.Equal(("capability", AgentWritePlan.Export, "2026 SP1.1"),
            (diagnostic["kind"]!.GetValue<string>(), diagnostic["attemptedRoute"]!.GetValue<string>(), diagnostic["release"]!.GetValue<string>()));
        Assert.Contains(TestRestoreLimit.Reason, diagnostic["failingPrerequisite"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.False(diagnostic["approvalCouldProceed"]!.GetValue<bool>());

        var (edit, _) = await client.CallAsync("sw_run_snippet", new
        {
            code = "ctx.SetResult(42);", purpose = "Edit an independent closed part.", effects = "modifies-models",
            targets = SavedTargets, writeContract = "agent-v1", recoveryPolicy = "agent-managed",
        });
        if (edit["pending"] is not null)
            edit = await PollFinal(client, edit["id"]!.GetValue<string>());
        Assert.Equal("preflight_failed", Code(edit));
        Assert.False(edit["actDispatched"]!.GetValue<bool>());
        var editDiagnostic = edit["diagnostic"]!;
        Assert.Equal(("capability", AgentWritePlan.ClosedEdit), (editDiagnostic["kind"]!.GetValue<string>(),
            editDiagnostic["attemptedRoute"]!.GetValue<string>()));
        Assert.Contains(TestRestoreLimit.Reason, editDiagnostic["failingPrerequisite"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Null(presenter.Review);
    }

    [Theory]
    [InlineData("live-save", "saveOpenToCurrentPath", "modifies-models", true, "success")]
    [InlineData("live-save-wrong", "saveOpenToCurrentPath", "modifies-models", true, "partial")]
    [InlineData("first-save-overwrite", "firstSave", "writes-new-files", true, "success")]
    [InlineData("first-save-wrong", "firstSave", "writes-new-files", true, "partial")]
    [InlineData("first-save-overwrite", "firstSave", "writes-new-files", false, "failed")]
    public async Task Negotiated_native_save_review_displays_prior_bytes_and_requires_overwrite_for_remap(
        string mode, string capability, string effect, bool overwrite, string outcome)
    {
        var presenter = new FixedApproval(true);
        await using var bridge = await Ready(AgentSetup(mode) with { WriteApprovalPresenter = presenter });
        await using var client = await bridge.ConnectAsync();
        var (status, _) = await client.CallAsync("sw_status");
        Assert.Equal("agent-v1", status["writeCapabilities"]!["nativeSave"]![capability]!["acceptedContracts"]![0]!.GetValue<string>());
        var liveSave = effect == "modifies-models";
        var (result, _) = await client.CallAsync("sw_run_snippet", new
        {
            code = "ctx.SetResult(42);",
            purpose = "Save a disposable native part.",
            effects = effect,
            targets = liveSave ? [@"C:\Work\fixture.SLDPRT"] : LiveTargets,
            outputFolder = liveSave ? null : @"C:\Work",
            @params = liveSave ? null : new { fileName = "fixture.SLDPRT", overwrite },
            writeContract = "agent-v1",
            recoveryPolicy = "agent-managed",
            activeConfiguration = "Default",
        });
        if (result["pending"] is not null)
            result = await PollFinal(client, result["id"]!.GetValue<string>());
        Assert.Equal(outcome, result["outcome"]!.GetValue<string>());
        Assert.Equal(overwrite, result["actDispatched"]!.GetValue<bool>());
        if (!overwrite)
        {
            Assert.Null(presenter.Review);
            return;
        }
        if (outcome == "partial")
            Assert.Equal("verify_incomplete", Code(result));
        var review = presenter.Review!;
        Assert.Equal("Save", review.Action);
        Assert.Contains("manual recovery", review.Purpose, StringComparison.Ordinal);
        Assert.Contains("Active configuration must be Default.", review.Purpose, StringComparison.Ordinal);
        var destination = Assert.Single(review.Paths, path => path.Role == "Back up and replace existing destination");
        Assert.Equal(new string('c', 64), destination.BeforeSha256);
        Assert.Equal(@"C:\Work\fixture.SLDPRT", destination.Path);
        Assert.Contains(review.Paths, path => path.Role == "Preserve unsaved live baseline");
    }

    // Issue #18: the private preflight result echoes the code in its write plan, and the scheduler used to cut every worker
    // result at the client's 20,000-character cap, so admission lost the plan. Code that JSON-escapes heavily is longest on the wire.
    [Theory]
    [InlineData(21_000)]
    [InlineData(VerifiedScriptRequest.MaxCodeLength)]
    public async Task Agent_part_creation_admits_code_up_to_the_code_limit_and_binds_it_exactly(int length)
    {
        await using var bridge = await Ready(AgentSetup("live-ok"));
        await using var client = await bridge.ConnectAsync();
        var code = LongCode(length);
        var (text, isError) = await client.CallTextAsync("sw_run_snippet", AgentCreate(code));
        var result = JsonNode.Parse(text)!.AsObject();
        if (result["pending"] is not null)
            (text, isError) = await PollFinalText(client, result["id"]!.GetValue<string>());
        result = JsonNode.Parse(text)!.AsObject();

        Assert.False(isError, text);
        Assert.Equal("success", result["outcome"]!.GetValue<string>());
        Assert.True(result["actDispatched"]!.GetValue<bool>());
        Assert.Equal(AgentWritePlan.CreatePart, result["route"]!.GetValue<string>());
        Assert.Equal("retain-artifacts", result["recoveryGuarantee"]!.GetValue<string>());
        Assert.True(text.Length <= ResultText.MaxResultChars, $"{text.Length} characters");
        var record = Assert.Single(bridge.Host.Changes.Recent(10));
        var approved = AgentWriteActRequest.Parse(record.Approval!.Value);
        Assert.Equal(code, approved.Plan.Request.Code);
        Assert.Equal(approved.Plan.ComputeHash(), approved.PlanHash);
        Assert.Equal(approved.PlanHash, result["planHash"]!.GetValue<string>());
    }

    // Issue #18 review: an act receipt over the cap verifies whole, the change record keeps it bounded, and the agent's capped answer
    // keeps every receipt field it needs to name and clean up the part it created.
    [Fact]
    public async Task Agent_part_creation_verifies_an_act_receipt_over_the_result_cap_and_keeps_its_receipt_fields()
    {
        await using var bridge = await Ready(AgentSetup("large-result"));
        await using var client = await bridge.ConnectAsync();
        var (text, isError) = await client.CallTextAsync("sw_run_snippet", AgentCreate("ctx.SetResult(new string('x', 30000));"));
        var result = JsonNode.Parse(text)!.AsObject();
        if (result["pending"] is not null)
            (text, isError) = await PollFinalText(client, result["id"]!.GetValue<string>());
        result = JsonNode.Parse(text)!.AsObject();

        Assert.False(isError, text);
        Assert.Equal("success", result["outcome"]!.GetValue<string>());
        Assert.True(text.Length <= ResultText.MaxResultChars, $"{text.Length} characters");
        Assert.True(result["truncated"]!.GetValue<bool>());
        Assert.False(result.ContainsKey("result"));
        var changeId = result["changeId"]!.GetValue<string>();
        var record = bridge.Host.Changes.Find(changeId)!;
        var approved = AgentWriteActRequest.Parse(record.Approval!.Value);
        Assert.Equal(approved.PlanHash, result["planHash"]!.GetValue<string>());
        Assert.Equal(AgentWritePlan.CreatePart, result["route"]!.GetValue<string>());
        Assert.Equal("Part1", result["document"]!["title"]!.GetValue<string>());
        Assert.StartsWith("artifact:", Assert.Single(result["artifacts"]!.AsArray())!["artifactRef"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("retain-artifacts", result["recoveryGuarantee"]!.GetValue<string>());
        var whole = WholeResult(result);
        Assert.Equal(36_000, whole["result"]!.GetValue<string>().Length);
        Assert.Equal(changeId, whole["changeId"]!.GetValue<string>());

        // The durable record keeps the bounded report; the whole one is in the pruned results folder, written once.
        Assert.True(record.Report!.ToJsonString().Length <= ResultText.MaxResultChars);
        Assert.False(record.Report.ContainsKey("result"));
        var wholeFile = Path.Combine(bridge.DataRoot.ResultsDir, changeId + ".json");
        Assert.Equal(record.Report["fullResultPath"]!.GetValue<string>(), wholeFile, ignoreCase: true);
        var written = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(wholeFile, written);
        var (again, _) = await client.CallTextAsync("sw_change", new { id = changeId, waitSeconds = 0 });
        Assert.Equal(text, again);
        Assert.Equal(written, File.GetLastWriteTimeUtc(wholeFile));

        // The act job's own id shows its capped receipt; the job no longer holds the whole one.
        var act = result["queueReceipt"]!["jobs"]!.AsArray().Single(job => job!["changeStage"]!.GetValue<string>() == "act")!;
        var actId = act["jobId"]!.GetValue<string>();
        var (jobText, jobError) = await client.CallTextAsync("sw_change", new { id = actId, waitSeconds = 0 });
        Assert.False(jobError, jobText);
        Assert.True(jobText.Length <= ResultText.MaxResultChars, $"{jobText.Length} characters");
        var jobAnswer = JsonNode.Parse(jobText)!.AsObject();
        Assert.True(jobAnswer["truncated"]!.GetValue<bool>());
        Assert.Equal(approved.PlanHash, jobAnswer["planHash"]!.GetValue<string>());
        Assert.Equal(36_000, WholeResult(jobAnswer)["result"]!.GetValue<string>().Length);
        var retained = bridge.Host.Slots.FindJob(JobId.Parse(actId))!.Value.Job.Result!;
        Assert.True(retained.ToJsonString().Length <= ResultText.MaxResultChars);
    }

    [Fact]
    public async Task An_unverified_receipt_over_the_result_cap_keeps_its_error_and_leaves_out_the_evidence()
    {
        await using var bridge = await Ready(AgentSetup("large-result-wrong"));
        await using var client = await bridge.ConnectAsync();
        var (text, isError) = await client.CallTextAsync("sw_run_snippet", AgentCreate("ctx.SetResult(new string('x', 30000));"));
        var result = JsonNode.Parse(text)!.AsObject();
        if (result["pending"] is not null)
            (text, isError) = await PollFinalText(client, result["id"]!.GetValue<string>());
        result = JsonNode.Parse(text)!.AsObject();

        Assert.True(isError, text);
        Assert.True(text.Length <= ResultText.MaxResultChars, $"{text.Length} characters");
        Assert.Equal("verify_incomplete", Code(result));
        Assert.Equal("The worker did not return verified evidence for the exact approved plan.",
            result["error"]!["message"]!.GetValue<string>());
        Assert.Equal("verification", result["diagnostic"]!["kind"]!.GetValue<string>());
        Assert.Equal("partial", result["outcome"]!.GetValue<string>());
        Assert.True(result["truncated"]!.GetValue<bool>());
        var observation = result["observation"]!.AsObject();
        Assert.False(observation.ContainsKey("result"));
        Assert.Equal(new string('0', 64), observation["planHash"]!.GetValue<string>());
        Assert.Equal(36_000, WholeResult(result)["observation"]!["result"]!.GetValue<string>().Length);
    }

    [Fact]
    public async Task A_preflight_result_cut_by_the_worker_is_refused_saying_it_was_cut()
    {
        await using var bridge = await Ready(AgentSetup("cut-preflight"));
        await using var client = await bridge.ConnectAsync();
        var (result, isError) = await client.CallAsync("sw_run_snippet", AgentCreate("ctx.SetResult(1);"));
        if (result["pending"] is not null)
            (result, isError) = (await PollFinal(client, result["id"]!.GetValue<string>()), true);

        Assert.True(isError);
        Assert.Equal("preflight_failed", Code(result));
        Assert.Equal("The worker cut its preflight result at the 20,000-character result cap (it was 48,000 characters), " +
            "so the preflight evidence is incomplete and cannot be checked. No write was started.",
            result["error"]!["message"]!.GetValue<string>());
        Assert.False(result["actDispatched"]!.GetValue<bool>());
    }

    // A recovery receipt over the cap is read whole: the interrupted closed edit is restored, and its report keeps the recovery
    // receipt's own fields within the cap.
    [Fact]
    public async Task A_recovery_receipt_over_the_result_cap_still_restores_the_interrupted_write()
    {
        var setup = AgentSetup("closed-crash");
        await using var bridge = await Ready(setup with
        {
            WorkerArgs = [.. setup.WorkerArgs, "--fake-step-restore", "--fake-step-recover", "restored", "--fake-large-receipts"],
            WriteApprovalPresenter = new FixedApproval(true),
        });
        await using var client = await bridge.ConnectAsync();
        var (text, _) = await client.CallTextAsync("sw_run_snippet", new
        {
            code = "ctx.SetResult(42);", purpose = "Edit an independent closed part.", effects = "modifies-models",
            targets = SavedTargets, writeContract = "agent-v1", recoveryPolicy = "verified-only", activeConfiguration = "Default",
        });
        var result = JsonNode.Parse(text)!.AsObject();
        if (result["pending"] is not null)
            (text, _) = await PollFinalText(client, result["id"]!.GetValue<string>());
        result = JsonNode.Parse(text)!.AsObject();

        Assert.Equal("restored", result["outcome"]!.GetValue<string>());
        Assert.True(text.Length <= ResultText.MaxResultChars, $"{text.Length} characters");
        Assert.Equal("restored", result["recovery"]!["stage"]!.GetValue<string>());
        Assert.False(result["recovery"]!.AsObject().ContainsKey("workerLog"));
        Assert.Equal(30_000, WholeResult(result)["recovery"]!["workerLog"]!.GetValue<string>().Length);
        Assert.Contains(Assert.Single(bridge.Host.Changes.Recent(10)).Stages, stage => stage.Stage == ChangeStage.RestorePending);
    }

    [Fact]
    public async Task A_request_key_on_a_read_only_snippet_is_named_as_what_made_it_a_negotiated_write()
    {
        await using var bridge = await Ready(Setup());
        await using var client = await bridge.ConnectAsync();
        var (result, isError) = await client.CallAsync("sw_run_snippet", new
        {
            code = "ctx.SetResult(1);", purpose = "Read a value", effects = "read-only", requestKey = "read-1",
        });
        Assert.True(isError);
        Assert.Equal("invalid_argument", Code(result));
        Assert.Equal("requestKey makes this a negotiated write. Negotiated writes require writeContract agent-v1, " +
            "an explicit recoveryPolicy, and a write effect. Omit requestKey for a read-only snippet.",
            result["error"]!["message"]!.GetValue<string>());
        Assert.Empty(bridge.Host.Changes.Recent(10));
    }

    [Fact]
    public void First_save_set_status_discloses_verified_sp0_and_keeps_tray_review()
    {
        var now = DateTimeOffset.UnixEpoch;
        var connection = new StateMessage(ConnectionState.Attached, 4242, now, "34.0.0");
        var snapshot = new SupervisorSnapshot(BridgeState.Ready, now, null, null, 4243, null,
            connection.State, connection, null, new("8", null, CallAnswer.Run, "ready"),
            WriteCapabilities: [AgentWriteRequest.Capability, AgentDocumentTools.Capability, AgentWritePlan.FirstSaveSet],
            WorkerGeneration: "worker");
        var boundary = WriteCapabilityStatus.Answer(snapshot)["firstSaveSet"]!;
        Assert.Equal("conditional", boundary["state"]!.GetValue<string>());
        Assert.Equal("tray-confirmation", boundary["approvalPolicy"]!.GetValue<string>());
        Assert.Equal("verified", boundary["qualification"]!["state"]!.GetValue<string>());
        Assert.Equal("34.0.0", boundary["qualification"]!["revision"]!.GetValue<string>());
        Assert.Contains("agent-managed",
            boundary["agentV1RecoveryPolicies"]!.AsArray().Select(value => value!.GetValue<string>()));
        Assert.False(boundary["equationCurves"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("32.5.0", true, "conditional", "verified")]
    [InlineData("34.1.1", true, "conditional", "verified")]
    [InlineData("34.0.0", true, "conditional", "verified")]
    [InlineData("33.3.0", true, "conditional", "unverified-revision")]
    [InlineData("future revision", true, "conditional", "unverified-revision")]
    [InlineData("34.1.1", false, "unavailable", "verified")]
    [InlineData(null, true, "unavailable", "unavailable")]
    public void Live_assembly_edit_status_requires_an_attached_worker_and_discloses_revision(
        string? revision, bool advertisesRoute, string boundaryState, string qualificationState)
    {
        var now = DateTimeOffset.UnixEpoch;
        var connection = revision is null ? new StateMessage(ConnectionState.NoSolidWorks)
            : new StateMessage(ConnectionState.Attached, 4242, now, revision);
        List<string> capabilities = [AgentWriteRequest.Capability, AgentDocumentTools.Capability];
        if (advertisesRoute)
            capabilities.Add(AgentWritePlan.LiveAssemblyEdit);
        var snapshot = new SupervisorSnapshot(BridgeState.Ready, now, null, null, 4243, null,
            connection.State, connection, null, new("8", null, CallAnswer.Run, "ready"),
            WriteCapabilities: capabilities, WorkerGeneration: "worker");
        var boundary = WriteCapabilityStatus.Answer(snapshot)["liveAssemblyEdit"]!;
        Assert.Equal(boundaryState, boundary["state"]!.GetValue<string>());
        Assert.Equal(qualificationState, boundary["qualification"]!["state"]!.GetValue<string>());
        Assert.Equal(VerifiedAssemblyRevisions, boundary["qualification"]!["verifiedOn"]!.AsArray()
            .Select(value => value!.GetValue<string>()));
        Assert.Equal("manual-assembly-copy", boundary["recoveryGuarantee"]!.GetValue<string>());
        Assert.Equal(boundaryState == "conditional" ? ["agent-v1"] : Array.Empty<string>(),
            boundary["acceptedContracts"]!.AsArray().Select(value => value!.GetValue<string>()));
        Assert.Equal(boundaryState == "unavailable", boundary["unmetPrerequisite"] is not null);
    }

    [Theory]
    [InlineData(AgentWritePlan.FirstSaveSetEquationCurves, AgentWritePlan.LiveAssemblyEditEquationCurves)]
    [InlineData(AgentWritePlan.LiveAssemblyEditEquationCurves, AgentWritePlan.FirstSaveSetEquationCurves)]
    public void Equation_curves_require_independent_worker_support_and_evidence_on_the_attached_major(string qualified, string other)
    {
        const string revision = "32.5.0";
        var now = DateTimeOffset.UnixEpoch;
        var attached = new StateMessage(ConnectionState.Attached, 4242, now, revision);
        var snapshot = new SupervisorSnapshot(BridgeState.Ready, now, null, null, 4243, null,
            attached.State, attached, null, new("8", null, CallAnswer.Run, "ready"),
            WriteCapabilities: [AgentWriteRequest.Capability, AgentDocumentTools.Capability, AgentWritePlan.FirstSaveSet,
                AgentWritePlan.LiveAssemblyEdit, qualified, other], WorkerGeneration: "worker");
        // Evidence for the qualified route on another 2024 service pack counts; the other route has only 2026 evidence.
        var policies = new Dictionary<string, RevisionPolicy>(StepRevisionQualification.Rows, StringComparer.Ordinal)
        {
            [qualified] = new(false, [new("32.4.0", "Test acceptance report", ["test-change"])], []),
            [other] = new(false, [new("34.0.0", "Test acceptance report", ["test-change"])], []),
        };
        using (StepRevisionQualification.UseTableForTests(policies))
        {
            Assert.True(WriteCapabilityStatus.SupportsEquationCurves(snapshot, true, qualified));
            Assert.False(WriteCapabilityStatus.SupportsEquationCurves(snapshot, true, other));
            Assert.False(WriteCapabilityStatus.SupportsEquationCurves(snapshot, false, qualified));
            Assert.False(WriteCapabilityStatus.SupportsEquationCurves(snapshot with { WriteCapabilities = [other] }, true, qualified));
            Assert.False(WriteCapabilityStatus.SupportsEquationCurves(snapshot with { SelectionPending = true }, true, qualified));
            Assert.False(WriteCapabilityStatus.SupportsEquationCurves(snapshot with { WorkerGeneration = null }, true, qualified));
            Assert.False(WriteCapabilityStatus.SupportsEquationCurves(snapshot with { Connection = new(ConnectionState.NoSolidWorks) },
                true, qualified));
        }
        using (StepRevisionQualification.UseTableForTests(StepRevisionQualification.WithKnownLimitsForTests(
            [(qualified, new RevisionLimit(revision, "Test limit.", "https://example.invalid/limit"))])))
            Assert.False(WriteCapabilityStatus.SupportsEquationCurves(snapshot, true, qualified)); // a recorded limit on this exact revision

        var status = WriteCapabilityStatus.Answer(snapshot);
        foreach (var name in new[] { "firstSaveSet", "liveAssemblyEdit" })
        {
            Assert.Equal("conditional", status[name]!["state"]!.GetValue<string>());
            Assert.True(status[name]!["equationCurves"]!.GetValue<bool>());
        }
    }

    [Theory]
    [InlineData("32.5.0", "verified", true)]
    [InlineData("34.0.0", "verified", true)]
    [InlineData("34.1.1", "verified", true)] // 2026 evidence on 34.0.0 counts for every 2026 service pack (PR #50)
    [InlineData("34.2.0", "verified", true)]
    [InlineData("33.3.0", "unverified-revision", false)]
    public async Task Public_status_qualifies_session_a_routes_and_equation_curves_independently(
        string revision, string qualification, bool curves)
    {
        var setup = AgentSetup("equation-curves");
        await using var bridge = await Ready(setup with
        {
            WorkerArgs = [.. setup.WorkerArgs, "--fake-revision", revision],
        });
        await using var client = await bridge.ConnectAsync();
        var (status, isError) = await client.CallAsync("sw_status");
        Assert.False(isError);

        var capabilities = status["writeCapabilities"]!;
        foreach (var name in new[] { "isolatedPartCreation", "isolatedAssemblyCreation", "liveAssemblyEdit", "firstSaveSet" })
        {
            var boundary = capabilities[name]!;
            Assert.Equal("conditional", boundary["state"]!.GetValue<string>());
            Assert.Equal(qualification, boundary["qualification"]!["state"]!.GetValue<string>());
        }
        Assert.Equal(curves, capabilities["firstSaveSet"]!["equationCurves"]!.GetValue<bool>());
        Assert.Equal(curves, capabilities["liveAssemblyEdit"]!["equationCurves"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("owned-budget", "firstSaveSet")]
    [InlineData("live-assembly-features", "liveAssemblyEdit")]
    public async Task Equation_curve_fields_are_additive_booleans_for_workers_with_only_the_parent_route(string mode, string parent)
    {
        await using var bridge = await Ready(AgentSetup(mode));
        await using var client = await bridge.ConnectAsync();
        var (status, isError) = await client.CallAsync("sw_status");

        Assert.False(isError);
        var capabilities = status["writeCapabilities"]!;
        Assert.Equal("conditional", capabilities[parent]!["state"]!.GetValue<string>());
        Assert.Equal(["agent-v1"], capabilities[parent]!["acceptedContracts"]!.AsArray().Select(value => value!.GetValue<string>()));
        Assert.False(capabilities["firstSaveSet"]!["equationCurves"]!.GetValue<bool>());
        Assert.False(capabilities["liveAssemblyEdit"]!["equationCurves"]!.GetValue<bool>());
    }


    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_in_memory_preference_requires_an_attachment_that_can_restore_it(bool create)
    {
        await using var bridge = await Ready(AgentSetup("live-ok"));
        await using var client = await bridge.ConnectAsync();
        var (status, _) = await client.CallAsync("sw_status");
        var boundary = status["writeCapabilities"]![create ? "isolatedPartCreation" : "liveEdit"]!;
        Assert.Equal("conditional", boundary["state"]!.GetValue<string>());
        Assert.Empty(boundary["preferences"]!.AsArray());

        var (answer, isError) = await client.CallAsync("sw_run_snippet", new
        {
            code = "ctx.SetResult(1);",
            purpose = "Edit an in-memory part with an application preference.",
            effects = "edits-open-document",
            newDocument = create ? "part" : null,
            targets = create ? null : LiveTargets,
            writeContract = "agent-v1",
            recoveryPolicy = "agent-managed",
            @params = new { preferences = InputDimensionPreferences },
        });

        Assert.True(isError);
        Assert.Equal("preflight_failed", Code(answer));
        Assert.False(answer["actDispatched"]!.GetValue<bool>());
        Assert.Contains("lacks journaled preferences",
            answer["diagnostic"]!["failingPrerequisite"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("live-ok", "lacks journaled batch support")]
    [InlineData("lost-batch-intent", "does not match the submitted request")]
    public async Task A_declared_batch_is_refused_before_act_when_unsupported_or_missing_from_the_plan(string mode, string reason)
    {
        await using var bridge = await Ready(AgentSetup(mode));
        await using var client = await bridge.ConnectAsync();
        var (result, _) = await client.CallAsync("sw_run_snippet", new
        {
            code = "using (Kit.Batch(ctx.Document!)) { }",
            purpose = "Create a part with a journaled batch.",
            effects = "edits-open-document",
            newDocument = "part",
            writeContract = "agent-v1",
            recoveryPolicy = "agent-managed",
            batch = true,
        });
        if (result["pending"] is not null)
            result = await PollFinal(client, result["id"]!.GetValue<string>());
        Assert.Equal("preflight_failed", Code(result));
        Assert.False(result["actDispatched"]!.GetValue<bool>());
        Assert.Contains(reason, result.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_live_assembly_edit_binds_its_preference_and_batch_to_the_approved_plan()
    {
        var setup = AgentSetup("live-assembly-features");
        await using var bridge = await Ready(setup with
        {
            WorkerArgs = [.. setup.WorkerArgs, "--fake-revision", "32.5.0"],
        });
        await using var client = await bridge.ConnectAsync();
        var (status, _) = await client.CallAsync("sw_status");
        var boundary = status["writeCapabilities"]!["liveAssemblyEdit"]!;
        Assert.True(boundary["batch"]!.GetValue<bool>());
        Assert.Equal(AgentWriteRequest.InputDimensionToggle, Assert.Single(boundary["preferences"]!.AsArray())!.GetValue<string>());

        var (result, _) = await client.CallAsync("sw_run_snippet", new
        {
            code = "using (Kit.Batch(ctx.Document!)) { }",
            purpose = "Edit the open assembly with journaled settings.",
            effects = "edits-open-document",
            targets = LiveAssemblyTargets,
            writeContract = "agent-v1",
            recoveryPolicy = "agent-managed",
            @params = new { preferences = InputDimensionPreferences },
            batch = true,
        });
        if (result["pending"] is not null)
            result = await PollFinal(client, result["id"]!.GetValue<string>());
        Assert.Equal("success", result["outcome"]!.GetValue<string>());
        var approved = AgentWriteActRequest.Parse(Assert.Single(bridge.Host.Changes.Recent(10)).Approval!.Value);
        Assert.Equal(AgentWritePlan.LiveAssemblyEdit, approved.Plan.Route);
        Assert.True(approved.Plan.Request.RequiresInMemoryPreferences);
        Assert.True(approved.Plan.Request.Batch == true);
    }

    // SPEC/12: a repeated capture holds the assembly under the update stamp it moved to. The applied edit is a success only when the
    // receipt accounts for that movement and nothing else differs; reported as partial, the agent would send it again.
    [Theory]
    [InlineData("assembly-restamped", true)]
    [InlineData("assembly-restamped-unreported", false)]
    [InlineData("assembly-restamped-wrong-before", false)]
    [InlineData("assembly-restamped-wrong-after", false)]
    [InlineData("assembly-restamped-other", false)]
    [InlineData("assembly-restamped-flag", true)]
    [InlineData("assembly-restamped-flag-silent", false)]
    [InlineData("assembly-restamped-flagoff", false)]
    public async Task A_repeated_capture_is_accepted_only_with_an_exact_account_of_the_moved_stamp(string mode, bool accepted)
    {
        var setup = AgentSetup(mode);
        await using var bridge = await Ready(setup with
        {
            WorkerArgs = [.. setup.WorkerArgs, "--fake-revision", "32.5.0"],
        });
        await using var client = await bridge.ConnectAsync();

        var (result, _) = await client.CallAsync("sw_run_snippet", new
        {
            code = "ctx.SetResult(1);",
            purpose = "Edit the open assembly.",
            effects = "edits-open-document",
            targets = LiveAssemblyTargets,
            writeContract = "agent-v1",
            recoveryPolicy = "agent-managed",
        });
        if (result["pending"] is not null)
            result = await PollFinal(client, result["id"]!.GetValue<string>());

        if (accepted)
            Assert.Equal("success", result["outcome"]!.GetValue<string>());
        else
            Assert.Equal("verify_incomplete", Code(result));
    }

    [Fact]
    public async Task Status_discovers_qualified_release_part_creation_without_legacy_debug_capability()
    {
        await using var bridge = await Ready(Setup() with { WorkerArgs = ["--fake-attached", "4242", "--fake-qualified-part-write"] });
        await using var client = await bridge.ConnectAsync();
        var (result, _) = await client.CallAsync("sw_status");
        var supported = result["writeCapabilities"]!["isolatedPartCreation"]!;
        Assert.Equal("conditional", supported["state"]!.GetValue<string>());
        Assert.Equal("legacy", Assert.Single(supported["acceptedContracts"]!.AsArray())!.GetValue<string>());
        Assert.Equal("none", supported["approvalPolicy"]!.GetValue<string>());
        Assert.Equal("tray-confirmation", supported["legacyApprovalPolicy"]!.GetValue<string>());
        Assert.Equal("retain-artifacts", supported["recoveryGuarantee"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("live-ok", false)]
    [InlineData("in-memory-edit-features", true)]
    public async Task Status_reports_supported_in_memory_edit_features(string mode, bool supported)
    {
        await using var bridge = await Ready(AgentSetup(mode));
        await using var client = await bridge.ConnectAsync();
        var (status, _) = await client.CallAsync("sw_status");
        foreach (var route in InMemoryPartRoutes)
        {
            var boundary = status["writeCapabilities"]![route]!;
            Assert.Equal("conditional", boundary["state"]!.GetValue<string>());
            Assert.Equal(supported, boundary["batch"]!.GetValue<bool>());
            var preferences = boundary["preferences"]!.AsArray();
            if (supported)
                Assert.Equal(AgentWriteRequest.InputDimensionToggle, Assert.Single(preferences)!.GetValue<string>());
            else
                Assert.Empty(preferences);
        }
    }

    [Theory]
    [InlineData("part", "live-ok", "writeContract: \"agent-v1\"")]
    [InlineData("part", null, "does not advertise the agent-v1 write contract")]
    [InlineData("part", "without-document-tools", "lacks scoped document tools")]
    [InlineData("assembly", "live-ok", "supports parts only")]
    [InlineData("assembly", null, "supports parts only")]
    [InlineData("drawing", "live-ok", "supports parts only")]
    [InlineData("drawing", null, "supports parts only")]
    public async Task Legacy_creation_without_a_legacy_capability_reports_the_available_route(
        string kind, string? workerMode, string prerequisite)
    {
        var presenter = new FixedApproval(true);
        var agentSupported = workerMode == "live-ok";
        var setup = workerMode is null ? Setup() : AgentSetup(workerMode);
        await using var bridge = await Ready(setup with { WriteApprovalPresenter = presenter });
        await using var client = await bridge.ConnectAsync();
        var (status, _) = await client.CallAsync("sw_status");
        var boundary = status["writeCapabilities"]!["isolatedPartCreation"]!;
        Assert.Equal(agentSupported ? "conditional" : "unavailable", boundary["state"]!.GetValue<string>());
        Assert.Equal("none", boundary["approvalPolicy"]!.GetValue<string>());
        Assert.Equal("retain-artifacts", boundary["recoveryGuarantee"]!.GetValue<string>());
        Assert.False(boundary.AsObject().ContainsKey("legacyApprovalPolicy"));
        Assert.NotNull(boundary["nextStep"]);
        Assert.Equal(!agentSupported, boundary["unmetPrerequisite"] is not null);

        var (answer, isError) = await client.CallAsync("sw_run_snippet", new
        {
            code = "ctx.SetResult(Kit.Read.OpenDocuments());",
            purpose = "Create an isolated document.",
            effects = "edits-open-document",
            newDocument = kind,
        });
        Assert.True(isError);
        Assert.Equal("preflight_failed", Code(answer));
        Assert.False(answer["actDispatched"]!.GetValue<bool>());
        Assert.Null(presenter.Review);
        var diagnostic = answer["diagnostic"]!;
        Assert.Equal(AgentWritePlan.CreatePart, diagnostic["attemptedRoute"]!.GetValue<string>());
        Assert.False(diagnostic["approvalCouldProceed"]!.GetValue<bool>());
        var reason = diagnostic["failingPrerequisite"]!.GetValue<string>();
        Assert.Contains(prerequisite, reason, StringComparison.Ordinal);
        var nextStep = diagnostic["nextStep"]!.GetValue<string>();
        if (kind == "part" && agentSupported)
        {
            Assert.Contains("study part is retained and named", reason, StringComparison.Ordinal);
            Assert.Contains("sw_cleanup_change", reason, StringComparison.Ordinal);
            Assert.Contains("writeContract: \"agent-v1\"", nextStep, StringComparison.Ordinal);
            Assert.Contains("recoveryPolicy: \"agent-managed\"", nextStep, StringComparison.Ordinal);
        }
        else if (kind == "part")
        {
            Assert.Equal(boundary["unmetPrerequisite"]!.GetValue<string>(), reason);
            Assert.Equal(boundary["nextStep"]!.GetValue<string>(), nextStep);
        }
    }

    [Fact]
    public async Task Native_save_reports_the_blocked_live_route_before_approval()
    {
        var presenter = new FixedApproval(true);
        await using var bridge = await Ready(AgentSetup("live-save-blocked") with { WriteApprovalPresenter = presenter });
        await using var client = await bridge.ConnectAsync();
        var (result, _) = await client.CallAsync("sw_run_snippet", new
        {
            code = "ctx.SetResult(42);", purpose = "Save this active part.", effects = "modifies-models",
            targets = SavedTargets, writeContract = "agent-v1", recoveryPolicy = "agent-managed",
        });
        if (result["pending"] is not null)
            result = await PollFinal(client, result["id"]!.GetValue<string>());
        Assert.Equal("live-native-save", result["diagnostic"]!["attemptedRoute"]!.GetValue<string>());
        Assert.False(result["actDispatched"]!.GetValue<bool>());
        Assert.Null(presenter.Review);
    }

    [Theory]
    [InlineData("closed-ok", "success")]
    [InlineData("closed-wrong-manifest", "partial")]
    [InlineData("closed-crash", "restored")]
    [InlineData("closed-fail", "restored")]
    public async Task Closed_generic_file_write_checks_manifest_and_recovers_after_worker_loss(string mode, string expected)
    {
        var setup = AgentSetup(mode);
        await using var bridge = await Ready(setup with
        {
            WorkerArgs = [.. setup.WorkerArgs, "--fake-step-restore", "--fake-step-recover", "restored"],
            WriteApprovalPresenter = new FixedApproval(true),
        });
        await using var client = await bridge.ConnectAsync();
        var (result, _) = await client.CallAsync("sw_run_snippet", new
        {
            code = "ctx.SetResult(42);", purpose = "Edit an independent closed part.", effects = "modifies-models",
            targets = SavedTargets, writeContract = "agent-v1", recoveryPolicy = "verified-only", activeConfiguration = "Default",
        });
        if (result["pending"] is not null)
            result = await PollFinal(client, result["id"]!.GetValue<string>());
        Assert.Equal(expected, result["outcome"]!.GetValue<string>());
        Assert.True(result["actDispatched"]!.GetValue<bool>());
        var saved = Assert.Single(bridge.Host.Changes.Recent(10));
        Assert.Equal(mode == "closed-ok", saved.UndoAvailable);
        Assert.Equal(expected == "restored", saved.Stages.Any(stage => stage.Stage == ChangeStage.RestorePending));
        Assert.Null(bridge.Host.Changes.SlotStatus);
        if (expected != "restored")
            return;

        Assert.False(result["ok"]!.GetValue<bool>());
        Assert.False(result["requestedWriteCompleted"]!.GetValue<bool>());
        Assert.Equal("restored", result["stage"]!.GetValue<string>());
        Assert.Equal("closed-native-edit", result["route"]!.GetValue<string>());
        Assert.Equal(AgentWriteActRequest.Parse(saved.Approval!.Value).PlanHash, result["planHash"]!.GetValue<string>());
        Assert.Equal("verified-baseline-restored", result["recoveryGuarantee"]!.GetValue<string>());
        Assert.Equal("verified-only", result["recoveryPolicy"]!.GetValue<string>());
        Assert.Equal("restored", result["recovery"]!["stage"]!.GetValue<string>());
        var diagnosis = result["diagnostic"]!;
        Assert.Equal("restored", diagnosis["recoveryStage"]!.GetValue<string>());
        Assert.Equal("34.0.0", diagnosis["revision"]!.GetValue<string>());
        Assert.Contains("before submitting a new attempt", diagnosis["nextStep"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.True(JsonNode.DeepEquals(result["interruption"]!["error"], diagnosis["originalFailure"]));
        if (mode == "closed-fail")
            Assert.Contains("could not be opened exclusively", diagnosis["failingPrerequisite"]!.GetValue<string>(), StringComparison.Ordinal);

        await using var reader = await bridge.ConnectAsync();
        Assert.True(JsonNode.DeepEquals(result, await PollFinal(reader, saved.Id)));
        var (recent, _) = await reader.CallAsync("sw_changes_list");
        var row = Assert.Single(recent["rows"]!.AsArray())!.AsArray();
        Assert.Equal("restored", row[6]!.GetValue<string>());
        Assert.False(row[8]!["requestedWriteCompleted"]!.GetValue<bool>());
        Assert.Equal(result["planHash"]!.GetValue<string>(), row[8]!["planHash"]!.GetValue<string>());
    }

    [Fact]
    public async Task Bridge_restart_keeps_original_failure_and_approval_in_the_recovered_file_result()
    {
        var instance = new InstanceRef(4242, new DateTimeOffset(2026, 11, 18, 8, 0, 0, TimeSpan.Zero));
        var edit = new AgentWriteRequest(instance, "ctx.SetResult(42);", "modifies-models", SavedTargets, null,
            new JsonObject(), null, null, "verified-only", "Edit a disposable part.", "earlier-worker");
        var state = new WriteFileState(new(1, 2, 3), 100, new string('a', 64));
        var input = new ClosedStepInputs(SavedTargets[0], state, Path.GetDirectoryName(SavedTargets[0])!,
            new(1, 6, 7), Path.GetFileName(SavedTargets[0]), state);
        var plan = new AgentWritePlan(edit, AgentWritePlan.ClosedEdit, "34.0.0", true, "backup-restore",
            input.Source, input.Source, null, new JsonObject { ["files"] = input.ToJson() });
        var setup = AgentSetup("closed-restart");
        string? changeId = null;
        await using var bridge = await Ready(setup with
        {
            WorkerArgs = [.. setup.WorkerArgs, "--fake-step-recover", "restored"],
            BeforeStart = data =>
            {
                var history = new ChangeHistory(data.ChangesDir, TimeProvider.System);
                var original = JsonSerializer.SerializeToElement(new { original = new
                {
                    writeContract = "agent-v1", recoveryPolicy = edit.RecoveryPolicy, effects = edit.Effect, targets = edit.Targets,
                } });
                Assert.True(history.TryAdmit(new ChangeOwner("owner", "test"), new ChangeInstance(instance.Pid, instance.Start),
                    "sw_run_snippet", "Edit fixture", original, out var change, ChangePolicy.Admitted(SafetyMode.Guarded)));
                changeId = change.Id;
                var approval = new AgentWriteActRequest(change.Id, "owner", Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan);
                history.Advance(change.Id, ChangeStage.Queued, ChangeStage.Preflight);
                history.Advance(change.Id, ChangeStage.Preflight, ChangeStage.Confirming, approval.ToPayload());
                history.Advance(change.Id, ChangeStage.Confirming, ChangeStage.Backup);
                history.Advance(change.Id, ChangeStage.Backup, ChangeStage.Acting);
            },
        });
        await using var client = await bridge.ConnectAsync();
        var result = await PollFinal(client, changeId!);
        Assert.Equal("restored", result["outcome"]!.GetValue<string>());
        Assert.Equal(plan.ComputeHash(), result["planHash"]!.GetValue<string>());
        Assert.False(result["requestedWriteCompleted"]!.GetValue<bool>());
        Assert.Equal("bridge_restarted", result["diagnostic"]!["originalFailure"]!["code"]!.GetValue<string>());
        Assert.Contains("restarted before the requested file change", result["diagnostic"]!["failingPrerequisite"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cleanup_reports_the_stale_solidworks_generation_before_admission()
    {
        var presenter = new FixedApproval(true);
        await using var bridge = await Ready(AgentSetup("cleanup-wrong") with { WriteApprovalPresenter = presenter });
        var attached = bridge.Host.Supervisor.Snapshot().Attached!;
        var history = bridge.Host.Changes;
        var artifact = "artifact:" + Guid.NewGuid().ToString("N");
        var old = new ChangeInstance(attached.Pid, attached.Start.AddHours(-1));
        Assert.True(history.TryAdmit(new ChangeOwner("owner", "test"), old, "sw_run_snippet",
            "Origin fixture", JsonSerializer.SerializeToElement(new { }), out var origin, ChangePolicy.Admitted(SafetyMode.Guarded)));
        history.Advance(origin.Id, ChangeStage.Queued, ChangeStage.Preflight);
        history.Advance(origin.Id, ChangeStage.Preflight, ChangeStage.Backup);
        history.Advance(origin.Id, ChangeStage.Backup, ChangeStage.Acting);
        history.Advance(origin.Id, ChangeStage.Acting, ChangeStage.Verifying);
        history.Finish(origin.Id, ChangeStage.Verifying, "success", false, ToolResult.Success("Created fixture."));
        await using var client = await bridge.ConnectAsync();
        var (result, _) = await client.CallAsync("sw_cleanup_change", new { changeId = origin.Id, artifactRefs = new[] { artifact } });
        Assert.Equal("stale_change", Code(result));
        Assert.False(result["actDispatched"]!.GetValue<bool>());
        var diagnostic = result["diagnostic"]!;
        Assert.Equal("owned-untitled-part-close", diagnostic["attemptedRoute"]!.GetValue<string>());
        Assert.Equal("identity", diagnostic["kind"]!.GetValue<string>());
        Assert.Equal("34.0.0", diagnostic["revision"]!.GetValue<string>());
        Assert.Contains("process generation", diagnostic["failingPrerequisite"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("sw_describe_document", diagnostic["nextStep"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.False(diagnostic["approvalCouldProceed"]!.GetValue<bool>());
        Assert.Equal(new[] { origin.Id, artifact }, diagnostic["affectedScope"]!.AsArray().Select(entry => entry!.GetValue<string>()));
        Assert.Null(presenter.Review);
        Assert.Single(history.Recent(10));
    }

    [Theory]
    [InlineData(false, "live-document-inspection")]
    [InlineData(true, "live-document-checkpoint")]
    public async Task Describe_and_checkpoint_preserve_worker_stale_reason_and_scoped_diagnostic(bool checkpoint, string route)
    {
        await using var bridge = await Ready(AgentSetup("document-stale"));
        await using var client = await bridge.ConnectAsync();
        var reference = "document:" + Guid.NewGuid().ToString("N");
        var args = new Dictionary<string, string> { [checkpoint ? "documentRef" : "target"] = reference };
        var (result, _) = await client.CallAsync(checkpoint ? "sw_checkpoint_document" : "sw_describe_document", args);
        if (result["pending"] is not null)
            result = await PollFinal(client, result["id"]!.GetValue<string>());
        Assert.Equal("preflight_failed", Code(result));
        Assert.False(result["actDispatched"]!.GetValue<bool>());
        var diagnostic = result["diagnostic"]!;
        Assert.Equal(route, diagnostic["attemptedRoute"]!.GetValue<string>());
        Assert.Equal(reference, Assert.Single(diagnostic["affectedScope"]!.AsArray())!.GetValue<string>());
        Assert.Equal("34.0.0", diagnostic["revision"]!.GetValue<string>());
        Assert.Contains("stale or unavailable", diagnostic["failingPrerequisite"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Incomplete_checkpoint_receipt_cannot_report_success()
    {
        await using var bridge = await Ready(AgentSetup("checkpoint-wrong"));
        await using var client = await bridge.ConnectAsync();
        var (checkpoint, _) = await client.CallAsync("sw_checkpoint_document",
            new { documentRef = "document:" + Guid.NewGuid().ToString("N") });
        if (checkpoint["pending"] is not null)
            checkpoint = await PollFinal(client, checkpoint["id"]!.GetValue<string>());
        Assert.Equal("verify_incomplete", Code(checkpoint));
        Assert.False(checkpoint["actDispatched"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData(false, 190_000)]
    [InlineData(true, 600_000)]
    public void Measurement_deadlines_apply_only_to_owned_cleanup_and_save_set(bool measure, int expectedOwnedBudget)
    {
        var instance = new InstanceRef(42, DateTimeOffset.UnixEpoch);
        var prior = "c_" + JobId.New().Value[2..];
        var refs = new[] { "artifact:" + Guid.NewGuid().ToString("N") };
        var owned = new AgentCleanupPlan(new(instance, prior, refs),
            new(refs[0], prior, new("document", "", "Fixture", null, true, 1, 1, true)));
        var assemblyEdit = owned with { AssemblyEditEvidence = new JsonObject() };

        var ownedBudget = OwnedStagePlan.Price([4_000d, 6_000d], measure, saveSet: false);
        Assert.Equal(expectedOwnedBudget, ownedBudget);
        Assert.Equal(new JobDeadlines(ownedBudget, 600_000) { FollowBridgeClock = true },
            WriteAdmission.WritePreflightDeadlines(false, ownedBudget));
        Assert.Equal(new JobDeadlines(ownedBudget, 600_000) { FollowBridgeClock = true },
            WriteAdmission.WriteActDeadlines(owned, false, false, null, ownedBudget));
        Assert.Equal(new JobDeadlines(ownedBudget, 600_000) { FollowBridgeClock = true },
            WriteAdmission.WriteActDeadlines(null, false, false, 1, ownedBudget));
        Assert.Equal(new JobDeadlines(30_000, 600_000),
            WriteAdmission.WritePreflightDeadlines(false, null));
        Assert.Equal(new JobDeadlines(60_000, 600_000),
            WriteAdmission.WritePreflightDeadlines(true, null));
        Assert.Equal(new JobDeadlines(120_000, 600_000),
            WriteAdmission.WriteActDeadlines(null, true, false, null, null));
        Assert.Equal(new JobDeadlines(60_000, 600_000),
            WriteAdmission.WriteActDeadlines(assemblyEdit, false, false, null, null));
        Assert.Equal(new JobDeadlines(60_000, 600_000),
            WriteAdmission.WriteActDeadlines(null, false, true, null, null));
        Assert.Equal(new JobDeadlines(180_000, 600_000),
            WriteAdmission.WriteActDeadlines(null, false, false, 3, null));
    }

    [Fact]
    public void Owned_stage_allowances_round_up_saturate_and_use_the_ceiling_for_unmeasured_members()
    {
        Assert.Equal(30_000, OwnedStagePlan.Price([0d], false, false));
        Assert.Equal(30_017, OwnedStagePlan.Price([1.05], false, false));
        Assert.Equal(600_000, OwnedStagePlan.Price([double.MaxValue, double.MaxValue], false, false));
        Assert.Equal(600_000, OwnedStagePlan.Price([null], false, false));
        Assert.Equal(600_000, OwnedStagePlan.Price([10_000d, null], false, false));
        Assert.Equal(600_000, OwnedStagePlan.Price([10_000d, null], false, true));
    }

    [Fact]
    public void Save_set_stage_pricing_uses_its_normal_multiplier_and_retains_the_stage_ceiling()
    {
        Assert.Equal(30_022, OwnedStagePlan.Price([1.051], measure: false, saveSet: true));
        Assert.Equal(30_000, OwnedStagePlan.Price([0d], measure: false, saveSet: true));
        Assert.Equal(183_826, OwnedStagePlan.Price([7_691.295], measure: false, saveSet: true));
        Assert.Equal(600_000, OwnedStagePlan.Price([50_000d], measure: false, saveSet: true));
        Assert.Equal(600_000, OwnedStagePlan.Price([1.05], measure: true, saveSet: true));
    }

    [Fact]
    public void First_save_set_preflight_prices_exact_refs_and_uses_the_ceiling_for_title_aliases()
    {
        var costs = new Dictionary<string, double?>
        {
            ["document:first"] = 3_000,
            ["document:second"] = 4_000,
            ["doc:Former Title"] = 100,
            ["document:unmeasured"] = null,
            ["document:zero"] = 0,
        };
        var exact = WriteAdmission.FirstSaveSetPreflightStages(["document:first", "document:second"], costs, false);
        var alias = WriteAdmission.FirstSaveSetPreflightStages(["document:first", "doc:Former Title"], costs, false);

        Assert.Equal(OwnedStagePlan.Price([3_000d, 4_000d], false, true), exact.InitialAllowanceMs);
        Assert.Equal(600_000, WriteAdmission.FirstSaveSetPreflightStages(["document:unmeasured"], costs, false).InitialAllowanceMs);
        Assert.Equal(30_000, WriteAdmission.FirstSaveSetPreflightStages(["document:zero"], costs, false).InitialAllowanceMs);
        Assert.Equal(600_000, alias.InitialAllowanceMs);
        Assert.Contains(alias.Stages, stage => stage is { MemberRef: "target:2", Stage: "inspectMember", AllowanceMs: 600_000 });
        Assert.Contains(alias.Stages, stage => stage.MemberRef == "target:1" && stage.Stage == "inspectMember" &&
            stage.AllowanceMs == OwnedStagePlan.Price([3_000d], false, true));
    }

    [Fact]
    public void Stage_plans_cover_full_cleanup_and_large_save_sets_without_overflow()
    {
        var artifacts = Enumerable.Range(0, 32).Select(_ => "artifact:" + Guid.NewGuid().ToString("N")).ToArray();
        var cleanup = WriteAdmission.CleanupStagePlan(artifacts.Select(reference => new WriteAdmission.OwnedStageMember(reference, null)).ToArray(),
            measure: false, approved: artifacts);
        Assert.Equal(32, cleanup.Stages.Count(stage => stage.Stage == "backup"));
        Assert.Equal(32, cleanup.Stages.Count(stage => stage.Stage == "close"));
        Assert.Equal(32, cleanup.Stages.Count(stage => stage.Stage == "recheckMember"));
        Assert.All(cleanup.Stages, stage => Assert.Equal(600_000, stage.AllowanceMs));

        var documents = Enumerable.Range(0, 400)
            .Select(_ => new WriteAdmission.OwnedStageMember("document:" + Guid.NewGuid().ToString("N"), null)).ToArray();
        var save = WriteAdmission.SaveSetStagePlan(documents, measure: false, act: true);
        Assert.Equal(documents.Length, save.Stages.Count(stage => stage.Stage == "save"));
        Assert.Equal(documents.Length, save.Stages.Single(stage => stage.Stage == "snippetAfterMember").Starts);
        Assert.True(save.ComputeMs > int.MaxValue);

        var payload = JsonSerializer.SerializeToElement(new { });
        foreach (var plan in new[] { cleanup, save })
        {
            var frame = new RunMessage(JobId.New(), JobKind.Tool, payload, SwAgent.Core.Paths.CallerInfo.Windows,
                new(plan.ComputeMs, 600_000) { FollowBridgeClock = true }, AgentWriteActRequest.Tool)
            { OwnedStagePlan = plan };
            frame.Validate();
        }
    }

    [Theory]
    [InlineData(false, "cooperative")]
    [InlineData(true, "cooperative")]
    [InlineData(false, "force")]
    [InlineData(true, "force")]
    [InlineData(false, "stop-timeout")]
    [InlineData(true, "stage-deadline")]
    public async Task Owned_preflight_stop_preserves_the_worker_or_reconciles_the_whole_generation(bool saveSet, string stop)
    {
        using var attached = System.Diagnostics.Process.GetCurrentProcess();
        var attachedStart = new DateTimeOffset(attached.StartTime.ToUniversalTime(), TimeSpan.Zero).ToString("O");
        var time = new PooledFakeClock(DateTimeOffset.UtcNow);
        var afterSnapshot = stop is "stop-timeout" or "stage-deadline";
        var args = new List<string> { "--fake-attached", attached.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--fake-attached-started", attachedStart, "--fake-agent-write", "owned-budget", "--fake-revision", "32.5.0" };
        if (afterSnapshot)
            args.Add("--fake-ignore-cancel");
        await using var bridge = await Ready(Setup() with
        {
            WorkerArgs = args,
            Time = time,
            Supervisor = options => options with { StopJobWait = TimeSpan.FromSeconds(1) },
            WriteApprovalPresenter = new FixedApproval(true),
            KillEnabled = true,
        }, attached.Id);
        // Several of the bridge's waits end on the fake clock, at moments the test cannot see: it runs for the whole test.
        await using var clock = new RunningClock(time);
        await using var owner = await bridge.ConnectAsync();
        await using var other = await bridge.ConnectAsync();
        var first = await Create(owner, afterSnapshot ? "Pause inspect" : "Pause setup");
        var bystander = await Create(other, "Another owner's part");
        var cleanup = new { changeId = first.ChangeId, artifactRefs = new[] { first.ArtifactRef } };
        var save = new
        {
            code = "ctx.SetResult(1);", purpose = "Stop the first-save preflight.", effects = "writes-new-files",
            targets = new[] { first.Document.DocumentRef }, outputFolder = Path.Combine(bridge.DataRoot.Root, "preflight"),
            timeoutMinutes = 1, writeContract = "agent-v1", recoveryPolicy = "agent-managed",
            @params = new { fileNames = new[] { "First.sldprt" }, simulatePreflightPause = afterSnapshot ? "inspect" : "setup" },
        };

        var generation = bridge.Host.Supervisor.Snapshot().WorkerGeneration!;
        var submitted = saveSet ? owner.CallAsync("sw_run_snippet", save) : owner.CallAsync("sw_cleanup_change", cleanup);
        await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot().RunningJob is not null,
            TimeSpan.FromSeconds(5), "the owned preflight");
        var job = bridge.Host.Supervisor.Snapshot().RunningJob!.Value;
        var (pending, _) = await submitted.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var id = pending["id"]!.GetValue<string>();
        var supervisor = bridge.Host.Supervisor;
        if (afterSnapshot)
            await FakeWorkers.Until(() => CleanupTimingJournal.Read(bridge.DataRoot.ResultsDir, job, out _)?
                ["guardStages"]?.AsArray().Any(row => row?["stage"]?.GetValue<string>() == "inspectMember" &&
                    row["allowanceMs"] is not null) == true, TimeSpan.FromSeconds(5), "the acknowledged inspection stage");
        if (stop == "stage-deadline")
            time.Advance(TimeSpan.FromMinutes(11));
        else
        {
            var asked = time.GetUtcNow();
            var stopping = stop == "force" ? supervisor.ForceStopAsync(job, generation) : supervisor.StopNowAsync(job, generation);
            if (stop == "stop-timeout")
            {
                await FakeWorkers.Until(() => supervisor.Snapshot().StopNowPending,
                    TimeSpan.FromSeconds(5), "the cooperative stop wait");
            }
            Assert.Null(await stopping.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken));
            // The configured 1 s wait for a cooperative stop, not the product's 30 s.
            if (stop == "stop-timeout")
                Assert.InRange(time.GetUtcNow() - asked, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(20));
        }
        var receipt = await PollFinal(owner, id);
        Assert.Equal(stop == "stage-deadline" ? "timeout" : "cancelled", Code(receipt));
        Assert.Equal("preflight", receipt["stage"]!.GetValue<string>());
        Assert.False(receipt["actDispatched"]!.GetValue<bool>());
        if (stop != "cooperative")
        {
            Assert.True(receipt["workerTerminated"]!.GetValue<bool>());
            var reconciliation = receipt["ownedArtifactReconciliation"]!;
            Assert.Equal(afterSnapshot ? "preflight" : "generation", reconciliation["inventorySource"]!.GetValue<string>());
            var lost = reconciliation["ownershipProofLost"]!.AsArray();
            Assert.Equal(new[] { first.ArtifactRef, bystander.ArtifactRef }.Order(),
                lost.Select(row => row!["artifactRef"]!.GetValue<string>()).Order());
            Assert.All(lost, row => Assert.Equal("open-state-unconfirmed", row!["disposition"]!.GetValue<string>()));
            await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot() is { State: BridgeState.Ready } state &&
                state.Attached?.Pid == attached.Id && state.WorkerGeneration != generation,
                // The supervisor restarts a terminated worker after its backoff; a loaded machine has taken longer than 10 s.
                TimeSpan.FromSeconds(30), "the replacement worker");
            var (retry, _) = await owner.CallAsync("sw_cleanup_change", cleanup);
            if (retry["pending"] is not null)
                retry = await PollFinal(owner, retry["id"]!.GetValue<string>());
            Assert.Equal("preflight_failed", Code(retry));
        }
        else
        {
            Assert.Null(receipt["workerTerminated"]);
            Assert.Null(receipt["ownedArtifactReconciliation"]);
            Assert.Equal(generation, bridge.Host.Supervisor.Snapshot().WorkerGeneration);
        }

        async Task<AgentDocumentArtifact> Create(BridgeUnderTest.Client client, string title)
        {
            var request = JsonSerializer.SerializeToNode(AgentCreate("ctx.SetResult(1);"))!.AsObject();
            request["params"] = new JsonObject { ["fixtureTitle"] = title };
            var (created, _) = await client.CallAsync("sw_run_snippet", request);
            if (created["pending"] is not null)
                created = await PollFinal(client, created["id"]!.GetValue<string>());
            Assert.Equal("success", created["outcome"]!.GetValue<string>());
            return Assert.Single(created["artifacts"]!.AsArray())!.Deserialize<AgentDocumentArtifact>(JsonSerializerOptions.Web)!;
        }
    }

    [Theory]
    [InlineData("budget", "verify_incomplete", "readReopenedContent")]
    [InlineData("input-released", "user_busy", "workspaceSetup")]
    [InlineData("user-busy", "user_busy", "workspaceSetup")]
    public async Task Approved_owned_stop_preserves_its_backup_stage_before_acting(string reason, string error, string stoppedAt)
    {
        using var attached = System.Diagnostics.Process.GetCurrentProcess();
        var attachedStart = new DateTimeOffset(attached.StartTime.ToUniversalTime(), TimeSpan.Zero).ToString("O");
        await using var bridge = await Ready(Setup() with
        {
            WorkerArgs = ["--fake-attached", attached.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--fake-attached-started", attachedStart, "--fake-agent-write", "owned-budget", "--fake-revision", "32.5.0"],
            WriteApprovalPresenter = new FixedApproval(true),
        }, attached.Id);
        await using var client = await bridge.ConnectAsync();
        var create = JsonSerializer.SerializeToNode(AgentCreate("ctx.SetResult(1);"))!.AsObject();
        create["params"] = new JsonObject { ["fixtureTitle"] = "Cleanup backup budget" };
        var created = await Submit("sw_run_snippet", create);
        var artifact = Assert.Single(created["artifacts"]!.AsArray())!.Deserialize<AgentDocumentArtifact>(JsonSerializerOptions.Web)!;
        var fileNames = new[] { "First.sldprt" };
        var receipt = reason == "budget"
            ? await Submit("sw_cleanup_change", new { changeId = artifact.ChangeId, artifactRefs = new[] { artifact.ArtifactRef } })
            : await Submit("sw_run_snippet", new
            {
                code = "ctx.SetResult(1);", purpose = "Approve an owned set and stop at setup.", effects = "writes-new-files",
                targets = new[] { artifact.Document.DocumentRef },
                outputFolder = Path.Combine(bridge.DataRoot.Root, "save-set-backup"),
                timeoutMinutes = 1, writeContract = "agent-v1", recoveryPolicy = "agent-managed",
                @params = new { fileNames, simulateBackupStop = reason },
            });
        Assert.Equal(error, Code(receipt));
        Assert.Equal("backup", receipt["stage"]!.GetValue<string>());
        Assert.Equal(stoppedAt, receipt["stoppedAt"]!["stage"]!.GetValue<string>());
        Assert.Equal(reason, receipt["stopReason"]!.GetValue<string>());
        Assert.False(receipt["actDispatched"]!.GetValue<bool>());
        Assert.False(receipt["requestedWriteCompleted"]!.GetValue<bool>());
        Assert.NotNull(bridge.Host.Changes.Find(receipt["changeId"]!.GetValue<string>())!.Approval);
        Assert.Contains(receipt["queueReceipt"]!["jobs"]!.AsArray(),
            row => row!["changeStage"]!.GetValue<string>() == "act" && row["workerDispatched"]!.GetValue<bool>());

        async Task<JsonObject> Submit(string tool, object request)
        {
            var (result, _) = await client.CallAsync(tool, request);
            return result["pending"] is null ? result : await PollFinal(client, result["id"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task Owned_routes_dispatch_generation_bound_capture_budgets()
    {
        using var attached = System.Diagnostics.Process.GetCurrentProcess();
        var attachedStart = new DateTimeOffset(attached.StartTime.ToUniversalTime(), TimeSpan.Zero)
            .ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        await using var bridge = await Ready(Setup() with
        {
            WorkerArgs = ["--fake-attached", attached.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--fake-attached-started", attachedStart, "--fake-agent-write", "owned-budget", "--fake-revision", "32.5.0"],
            WriteApprovalPresenter = new FixedApproval(true),
        }, attached.Id);
        await using var owner = await bridge.ConnectAsync();
        await using var other = await bridge.ConnectAsync();

        var first = await Create(owner);
        var second = await Create(owner);
        var folder = Path.Combine(bridge.DataRoot.Root, "save-set-output");
        var save = new
        {
            code = "ctx.SetResult(1);",
            purpose = "Test an owned first-save set.",
            effects = "writes-new-files",
            targets = new[] { first.Document.DocumentRef, second.Document.DocumentRef },
            outputFolder = folder,
            timeoutMinutes = 1,
            writeContract = "agent-v1",
            recoveryPolicy = "agent-managed",
            @params = new { fileNames = new[] { "First.sldprt", "Second.sldprt" } },
        };
        var cleanup = new { changeId = first.ChangeId, artifactRefs = new[] { first.ArtifactRef } };

        var saved = await Submit(owner, "sw_run_snippet", save);
        Assert.Equal("verify_incomplete", Code(saved));
        var timing = saved["artifactCaptureTimings"]!;
        const double firstCaptureMs = 4_000d;
        const double secondCaptureMs = 5_000d;
        var setupAllowance = OwnedStagePlan.Price([firstCaptureMs, secondCaptureMs], measure: false, saveSet: true);
        var firstAllowance = OwnedStagePlan.Price([firstCaptureMs], measure: false, saveSet: true);
        var secondAllowance = OwnedStagePlan.Price([secondCaptureMs], measure: false, saveSet: true);
        Assert.Equal(setupAllowance, Allowance(saved, "preflight", "setup"));
        Assert.Equal(setupAllowance, Allowance(saved, "act", "setup"));
        Assert.Equal(firstAllowance, Allowance(saved, "preflight", "inspectMember", "target:1"));
        Assert.Equal(secondAllowance, Allowance(saved, "act", "save", second.Document.DocumentRef));
        Assert.Null(timing["preflight"]!["computeDeadlineMs"]);
        Assert.Null(timing["act"]!["computeDeadlineMs"]);
        Assert.True(timing["act"]!["computeAllowanceTotalMs"]!.GetValue<long>() > 600_000);
        Assert.Contains(timing["preflight"]!["entries"]!.AsArray(),
            item => item!["callSite"]!.GetValue<string>() == first.Document.DocumentRef + ".readContent");
        Assert.Contains(timing["act"]!["entries"]!.AsArray(),
            item => item!["callSite"]!.GetValue<string>() == second.Document.DocumentRef + ".saveAs");
        var approval = bridge.Host.Changes.Find(saved["changeId"]!.GetValue<string>())!.Approval!.Value;
        Assert.Equal(9_000d, AgentFirstSaveSetScope.Read(AgentWriteActRequest.Parse(approval).Plan).CaptureMilliseconds);

        // Cleanup permits another session to ask for approval and still uses the exact originating cost.
        var closed = await Submit(other, "sw_cleanup_change", cleanup);
        Assert.Equal("verify_incomplete", Code(closed));
        Assert.Equal(94_000, Allowance(closed, "preflight", "inspectMember", first.ArtifactRef));
        Assert.Equal(94_000, Allowance(closed, "act", "backup", first.ArtifactRef));

        // This caller cannot borrow the original session's first-save budget or approval.
        var foreign = await Submit(other, "sw_run_snippet", save);
        Assert.Equal(600_000, Allowance(foreign, "preflight", "setup"));
        Assert.False(foreign["actDispatched"]!.GetValue<bool>());

        var unmeasured = await Create(owner, captureRefresh: "unmeasured");
        var unknownCleanup = await Submit(owner, "sw_cleanup_change",
            new { changeId = unmeasured.ChangeId, artifactRefs = new[] { unmeasured.ArtifactRef } });
        Assert.True(unknownCleanup["actDispatched"]!.GetValue<bool>());
        Assert.Equal(600_000, Allowance(unknownCleanup, "preflight", "inspectMember", unmeasured.ArtifactRef));
        Assert.Equal(600_000, Allowance(unknownCleanup, "act", "backup", unmeasured.ArtifactRef));

        var truncated = await Create(owner, captureRefresh: "truncated");
        var truncatedCleanup = await Submit(owner, "sw_cleanup_change",
            new { changeId = truncated.ChangeId, artifactRefs = new[] { truncated.ArtifactRef } });
        Assert.True(truncatedCleanup["actDispatched"]!.GetValue<bool>());
        Assert.Equal(600_000, Allowance(truncatedCleanup, "preflight", "inspectMember", truncated.ArtifactRef));
        Assert.Equal(600_000, Allowance(truncatedCleanup, "act", "backup", truncated.ArtifactRef));

        var zero = await Create(owner, captureRefresh: "zero");
        var zeroCleanup = await Submit(owner, "sw_cleanup_change",
            new { changeId = zero.ChangeId, artifactRefs = new[] { zero.ArtifactRef } });
        Assert.True(zeroCleanup["actDispatched"]!.GetValue<bool>());
        Assert.Equal(30_000, Allowance(zeroCleanup, "preflight", "inspectMember", zero.ArtifactRef));
        Assert.Equal(30_000, Allowance(zeroCleanup, "act", "backup", zero.ArtifactRef));

        var generation = bridge.Host.Supervisor.Snapshot().WorkerGeneration;
        var third = await Create(owner);
        var closedBeforeWorkerLoss = await Create(owner);
        var interrupted = await Submit(owner, "sw_run_snippet", new
        {
            save.code, save.purpose, save.effects, save.outputFolder, save.timeoutMinutes, save.writeContract, save.recoveryPolicy,
            targets = new[] { first.Document.DocumentRef, second.Document.DocumentRef, third.Document.DocumentRef },
            @params = new { fileNames = save.@params.fileNames.Append("Third.sldprt").ToArray(), simulateWorkerExit = true,
                simulateClosedArtifactRef = closedBeforeWorkerLoss.ArtifactRef },
        });
        Assert.Equal("query_failed", Code(interrupted));
        Assert.Equal("partial", interrupted["outcome"]!.GetValue<string>());
        Assert.True(interrupted["workerTerminated"]!.GetValue<bool>());
        Assert.Null(interrupted["inputHeldAtKill"]);
        Assert.Equal("saveAs", interrupted["stoppedAt"]!["stage"]!.GetValue<string>());
        var actTiming = interrupted["artifactCaptureTimings"]!["act"]!;
        Assert.Empty(actTiming["entries"]!.AsArray());
        Assert.True(actTiming["ownershipProofReadable"]!.GetValue<bool>());
        Assert.Contains(actTiming["savedOwnedDocuments"]!.AsArray(),
            row => row!.GetValue<string>() == first.Document.DocumentRef);
        Assert.Contains(actTiming["mutatingOwnedDocuments"]!.AsArray(),
            row => row!.GetValue<string>() == second.Document.DocumentRef);
        var killedStage = actTiming["activeGuardStage"]!;
        Assert.Equal("save", killedStage["stage"]!.GetValue<string>());
        Assert.Equal(second.Document.DocumentRef, killedStage["memberRef"]!.GetValue<string>());
        Assert.Equal(secondAllowance, killedStage["allowanceMs"]!.GetValue<int>());
        Assert.Equal(3L, killedStage["sequence"]!.GetValue<long>());
        var attemptedStage = actTiming["guardStages"]!.AsArray().Last()!;
        Assert.Equal("unexpected", attemptedStage["stage"]!.GetValue<string>());
        Assert.Null(attemptedStage["allowanceMs"]);
        var queueJob = Assert.Single(interrupted["queueReceipt"]!["jobs"]!.AsArray(),
            item => item!["changeStage"]!.GetValue<string>() == "act")!;
        Assert.True(JsonNode.DeepEquals(killedStage, queueJob["hangGuard"]));
        Assert.True(JobId.TryParse(queueJob["jobId"]!.GetValue<string>(), out var interruptedJobId));
        var rawProof = CleanupTimingJournal.Read(bridge.DataRoot.ResultsDir, interruptedJobId, out var verifiedClosed)!;
        Assert.Equal(closedBeforeWorkerLoss.ArtifactRef, Assert.Single(verifiedClosed));
        Assert.Equal(second.ArtifactRef, Assert.Single(rawProof["cleanupInterruptedArtifacts"]!.AsArray())!["artifactRef"]!.GetValue<string>());
        var fileRows = interrupted["files"]!.AsArray();
        Assert.Equal(["saved", "unverified", "not-saved"], fileRows.Select(row => row!["status"]!.GetValue<string>()));
        Assert.True(fileRows[0]!["verified"]!.GetValue<bool>());
        var lost = interrupted["ownedArtifactReconciliation"]!["ownershipProofLost"]!.AsArray();
        Assert.DoesNotContain(lost, row => row!["artifactRef"]!.GetValue<string>() == first.ArtifactRef);
        Assert.DoesNotContain(lost, row => row!["artifactRef"]!.GetValue<string>() == closedBeforeWorkerLoss.ArtifactRef);
        var attempted = Assert.Single(lost, row => row!["artifactRef"]!.GetValue<string>() == second.ArtifactRef)!;
        Assert.Equal("mutation-unconfirmed", attempted["agentDisposition"]!.GetValue<string>());
        var untouched = Assert.Single(lost, row => row!["artifactRef"]!.GetValue<string>() == third.ArtifactRef)!;
        Assert.Equal("left-to-user", untouched["agentDisposition"]!.GetValue<string>());
        Assert.All(lost, row => Assert.Equal("open-state-unconfirmed", row!["disposition"]!.GetValue<string>()));
        await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot() is { State: BridgeState.Ready } state
            && state.Attached?.Pid == attached.Id && state.WorkerGeneration != generation,
            TimeSpan.FromSeconds(10), "a new worker on the same SolidWorks instance");

        var staleCleanup = await Submit(owner, "sw_cleanup_change", cleanup);
        Assert.Equal("preflight_failed", Code(staleCleanup));
        Assert.Equal(600_000, Allowance(staleCleanup, "preflight", "inspectMember", first.ArtifactRef));
        Assert.False(staleCleanup["actDispatched"]!.GetValue<bool>());
        var staleSave = await Submit(owner, "sw_run_snippet", save);
        Assert.Equal("preflight_failed", Code(staleSave));
        Assert.Equal(600_000, Allowance(staleSave, "preflight", "setup"));
        Assert.False(staleSave["actDispatched"]!.GetValue<bool>());

        async Task<AgentDocumentArtifact> Create(BridgeUnderTest.Client client, string? captureRefresh = null)
        {
            var request = JsonSerializer.SerializeToNode(AgentCreate("ctx.SetResult(1);"))!.AsObject();
            if (captureRefresh is not null)
                request["params"] = new JsonObject { ["simulateCaptureRefresh"] = captureRefresh };
            var created = await Submit(client, "sw_run_snippet", request);
            Assert.Equal("success", created["outcome"]!.GetValue<string>());
            return Assert.Single(created["artifacts"]!.AsArray())!.Deserialize<AgentDocumentArtifact>(JsonSerializerOptions.Web)!;
        }

        int Allowance(JsonObject report, string changeStage, string stage, string? member = null)
        {
            var job = Assert.Single(report["queueReceipt"]!["jobs"]!.AsArray(),
                job => job!["changeStage"]!.GetValue<string>() == changeStage);
            Assert.True(JobId.TryParse(job!["jobId"]!.GetValue<string>(), out var id));
            var timing = CleanupTimingJournal.Read(bridge.DataRoot.ResultsDir, id, out _)!;
            return Assert.Single(timing["guardStages"]!.AsArray(), row =>
                row!["stage"]!.GetValue<string>() == stage && row["memberRef"]?.GetValue<string>() == member)!
                ["allowanceMs"]!.GetValue<int>();
        }

        static async Task<JsonObject> Submit(BridgeUnderTest.Client client, string tool, object request)
        {
            var (result, _) = await client.CallAsync(tool, request);
            return result["pending"] is null ? result : await PollFinal(client, result["id"]!.GetValue<string>());
        }
    }

    [Theory]
    [InlineData("cleanup-wrong", "owned-untitled-part-close", 600_000)]
    [InlineData("assembly-cleanup-wrong", "live-assembly-edit-cleanup", 60_000)]
    public async Task Cleanup_dispatches_with_its_route_budget_and_rejects_incomplete_evidence(
        string mode, string route, int computeMs)
    {
        await using var cleanupBridge = await Ready(AgentSetup(mode) with { WriteApprovalPresenter = new FixedApproval(true) });
        var attached = cleanupBridge.Host.Supervisor.Snapshot().Attached!;
        var history = cleanupBridge.Host.Changes;
        var artifactRef = "artifact:" + Guid.NewGuid().ToString("N");
        Assert.True(history.TryAdmit(new ChangeOwner("owner", "test"), new ChangeInstance(attached.Pid, attached.Start),
            "sw_run_snippet", "Origin fixture", JsonSerializer.SerializeToElement(new { }), out var origin, ChangePolicy.Admitted(SafetyMode.Guarded)));
        history.Advance(origin.Id, ChangeStage.Queued, ChangeStage.Preflight);
        history.Advance(origin.Id, ChangeStage.Preflight, ChangeStage.Backup);
        history.Advance(origin.Id, ChangeStage.Backup, ChangeStage.Acting);
        history.Advance(origin.Id, ChangeStage.Acting, ChangeStage.Verifying);
        history.Finish(origin.Id, ChangeStage.Verifying, "success", false, ToolResult.Success("Created fixture."));
        await using var cleanupClient = await cleanupBridge.ConnectAsync();
        var (cleanup, _) = await cleanupClient.CallAsync("sw_cleanup_change", new { changeId = origin.Id, artifactRefs = new[] { artifactRef } });
        if (cleanup["pending"] is not null)
            cleanup = await PollFinal(cleanupClient, cleanup["id"]!.GetValue<string>());
        Assert.Equal("verify_incomplete", Code(cleanup));
        Assert.Equal("partial", cleanup["outcome"]!.GetValue<string>());
        Assert.True(cleanup["actDispatched"]!.GetValue<bool>());
        var observed = cleanup["observation"]!;
        Assert.Equal(route, observed["route"]!.GetValue<string>());
        Assert.Equal(computeMs, observed["computeMs"]!.GetValue<int>());
        Assert.Null(history.SlotStatus);
    }

    [Theory]
    [InlineData("ok", "Default", "success", true)]
    [InlineData("ok", "Missing", "failed", false)]
    [InlineData("config-drift", "Default", "failed", false)]
    public async Task Named_configuration_binds_live_edit_and_blocks_missing_or_drifted_scope(
        string mode, string configuration, string outcome, bool dispatched)
    {
        var presenter = new FixedApproval(true);
        await using var bridge = await Ready(AgentSetup(mode) with { WriteApprovalPresenter = presenter });
        await using var client = await bridge.ConnectAsync();
        var request = AgentEdit("configure", discardUnsaved: mode == "config-drift", activeConfiguration: configuration);
        var (result, _) = await client.CallAsync("sw_run_snippet", request);
        if (result["pending"] is not null)
            result = await PollFinal(client, result["id"]!.GetValue<string>());
        Assert.Equal(outcome, result["outcome"]!.GetValue<string>());
        Assert.Equal(dispatched, result["actDispatched"]!.GetValue<bool>());
        var record = Assert.Single(bridge.Host.Changes.Recent(10));
        Assert.Equal(configuration, record.Request.GetProperty("scope").GetProperty("activeConfiguration").GetString());
        if (configuration == "Default")
            Assert.Equal(configuration, AgentWriteActRequest.Parse(record.Approval!.Value).Plan.Request.ActiveConfiguration);
        else
            Assert.Null(record.Approval);
        if (mode == "config-drift")
            Assert.Equal("scope-drift", result["diagnostic"]!["kind"]!.GetValue<string>());

        var (changed, _) = await client.CallAsync("sw_run_snippet", AgentEdit("configure", discardUnsaved: mode == "config-drift",
            activeConfiguration: "Other"));
        if (changed["pending"] is not null)
            changed = await PollFinal(client, changed["id"]!.GetValue<string>());
        Assert.False(changed["ok"]!.GetValue<bool>());
        if (dispatched)
        {
            // A change that dispatched its act keeps its request key: a different request with it is refused.
            Assert.Equal("invalid_argument", Code(changed));
            Assert.Single(bridge.Host.Changes.Recent(10));
        }
        else
        {
            // One that never dispatched released its key (SPEC/11 §5.3): the new request is a fresh change, refused on its own scope.
            Assert.Equal("preflight_failed", Code(changed));
            Assert.Equal(2, bridge.Host.Changes.Recent(10).Count);
        }
    }

    [Fact]
    public async Task Legacy_write_rejects_named_configuration_instead_of_ignoring_it()
    {
        await using var bridge = await Ready(Setup());
        await using var client = await bridge.ConnectAsync();
        var (result, error) = await client.CallAsync("sw_run_snippet", new
        {
            code = "ctx.SetResult(42);", purpose = "Require an active configuration.", effects = "edits-open-document",
            targets = LiveTargets, activeConfiguration = "Default",
        });
        Assert.True(error);
        Assert.Equal("invalid_argument", Code(result));
        Assert.Empty(bridge.Host.Changes.Recent(10));
    }

    [Theory]
    [InlineData("decline")]
    [InlineData("expire")]
    [InlineData("complete")]
    public async Task Save_set_removes_private_part_content_on_every_terminal_path(string ending)
    {
        var presenter = new SaveSetContentApproval(ending);
        var setup = AgentSetup("owned-budget");
        await using var bridge = await Ready(setup with
        {
            WorkerArgs = [.. setup.WorkerArgs, "--fake-revision", "34.0.0"],
            WriteApprovalPresenter = presenter,
            WriteApprovalTimeout = TimeSpan.FromMilliseconds(600),
        });
        presenter.Root = bridge.DataRoot.Root;
        await using var client = await bridge.ConnectAsync();
        var (origin, _) = await client.CallAsync("sw_run_snippet", AgentCreate("ctx.SetResult(1);"));
        if (origin["pending"] is not null)
            origin = await PollFinal(client, origin["id"]!.GetValue<string>());
        var artifact = Assert.Single(origin["artifacts"]!.AsArray())!.Deserialize<AgentDocumentArtifact>(JsonSerializerOptions.Web)!;
        var (result, _) = await client.CallAsync("sw_run_snippet", new
        {
            code = "ctx.SetResult(1);", purpose = "Exercise the save-set preflight lifecycle.", effects = "writes-new-files",
            targets = new[] { artifact.Document.DocumentRef }, outputFolder = Path.Combine(bridge.DataRoot.Root, "output"),
            timeoutMinutes = 1, writeContract = "agent-v1", recoveryPolicy = "agent-managed",
            @params = new { fileNames = PrivateContentDestinations, simulatePrivateContent = true },
        });
        if (result["pending"] is not null)
            result = await PollFinal(client, result["id"]!.GetValue<string>());

        Assert.NotNull(presenter.PrivateContent);
        Assert.Contains("private Exact content", presenter.PrivateContent, StringComparison.Ordinal);
        if (ending == "complete")
            Assert.Equal("success", result["outcome"]!.GetValue<string>());
        else
        {
            Assert.Equal("not_confirmed", Code(result));
            Assert.Contains(ending == "expire" ? "expired" : "declined",
                result["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
        }
        var privateDirectory = AgentFirstSaveSetScope.PreflightDirectory(bridge.DataRoot.Root, result["changeId"]!.GetValue<string>());
        Assert.False(Directory.Exists(privateDirectory));
        Assert.DoesNotContain("private Exact content", result.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Save_set_prepass_refusal_keeps_occupied_and_new_destinations_untouched()
    {
        var presenter = new FixedApproval(true);
        var setup = AgentSetup("owned-budget");
        await using var bridge = await Ready(setup with
        {
            WorkerArgs = [.. setup.WorkerArgs, "--fake-revision", "34.0.0"],
            WriteApprovalPresenter = presenter,
        });
        await using var client = await bridge.ConnectAsync();
        var targets = new string[3];
        for (var index = 0; index < targets.Length; index++)
        {
            var created = await Submit(AgentCreate("ctx.SetResult(1);"));
            targets[index] = Assert.Single(created["artifacts"]!.AsArray())!["document"]!["documentRef"]!.GetValue<string>();
        }

        var output = Directory.CreateDirectory(Path.Combine(bridge.DataRoot.Root, "prepass-destinations")).FullName;
        string[] names = ["First.sldprt", "Second.sldprt", "Third.sldprt"];
        var firstPath = Path.Combine(output, names[0]);
        var thirdPath = Path.Combine(output, names[2]);
        File.WriteAllText(firstPath, "Existing first fixture");
        File.WriteAllText(thirdPath, "Existing third fixture");
        using var observation = FileWriteObservation.ArmTree([firstPath, thirdPath], [output], TestContext.Current.CancellationToken);
        observation.CaptureBaseline(TestContext.Current.CancellationToken);
        var result = await Submit(new
        {
            code = "ctx.SetResult(1);", purpose = "Report a refusal before any approved save.", effects = "writes-new-files",
            targets, outputFolder = output, timeoutMinutes = 1, writeContract = "agent-v1", recoveryPolicy = "agent-managed",
            @params = new { fileNames = names, overwrite = true, simulatePrepassRefusal = true },
        });

        Assert.True(Code(result) == "set_refused", result.ToJsonString());
        Assert.NotNull(presenter.Review);
        Assert.Equal("backup", result["stage"]!.GetValue<string>());
        Assert.False(result["actDispatched"]!.GetValue<bool>());
        Assert.False(result["requestedWriteCompleted"]!.GetValue<bool>());
        Assert.Equal("prepass", result["stoppedAt"]!["stage"]!.GetValue<string>());
        Assert.Equal(targets[1], result["stoppedAt"]!["documentRef"]!.GetValue<string>());
        Assert.Equal(names.Select(name => Path.Combine(output, name)), result["files"]!.AsArray()
            .Select(row => row!["destination"]!.GetValue<string>()));
        Assert.All(result["files"]!.AsArray(), row =>
        {
            Assert.Equal("not-saved", row!["status"]!.GetValue<string>());
            Assert.Null(row["previousDestinationBackup"]);
        });
        Assert.Empty(observation.Verify(TestContext.Current.CancellationToken));
        Assert.Equal("Existing first fixture", File.ReadAllText(firstPath));
        Assert.Equal("Existing third fixture", File.ReadAllText(thirdPath));
        Assert.False(File.Exists(Path.Combine(output, names[1])));

        async Task<JsonObject> Submit(object request)
        {
            var (result, _) = await client.CallAsync("sw_run_snippet", request);
            return result["pending"] is null ? result : await PollFinal(client, result["id"]!.GetValue<string>());
        }
    }

    private static readonly string[] PrivateContentDestinations = ["First.sldprt"];

    private sealed class SaveSetContentApproval(string ending) : IWriteApprovalPresenter
    {
        public string Root { get; set; } = null!;
        public string? PrivateContent { get; private set; }

        public async Task<bool> PresentAsync(WriteApproval approval, CancellationToken cancellationToken)
        {
            var directory = AgentFirstSaveSetScope.PreflightDirectory(Root, approval.ChangeId);
            PrivateContent = File.ReadAllText(Path.Combine(directory, AgentFirstSaveSetScope.PreflightContentName));
            if (ending == "expire")
                await Task.Delay(Timeout.Infinite, cancellationToken);
            return ending == "complete";
        }
    }

    private sealed class UnansweredApproval(bool fails) : IWriteApprovalPresenter
    {
        public async Task<bool> PresentAsync(WriteApproval approval, CancellationToken cancellationToken)
        {
            if (fails)
                throw new InvalidOperationException("The tray is not running.");
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return false;
        }
    }

    private sealed class FixedApproval(bool approve) : IWriteApprovalPresenter
    {
        public WriteApproval? Review { get; private set; }

        public Task<bool> PresentAsync(WriteApproval approval, CancellationToken cancellationToken)
        {
            Review = approval;
            return Task.FromResult(approve);
        }
    }

    private static BridgeSetup AgentSetup(string mode) => Setup() with
    {
        WorkerArgs = ["--fake-attached", "4242", "--fake-agent-write", mode],
    };

    private static object AgentEdit(string key, string policy = "agent-managed", bool discardUnsaved = false,
        string? activeConfiguration = null, string? expectedState = null) => new
    {
        code = "ctx.SetResult(Kit.Read.OpenDocuments());",
        purpose = "Test an admitted standalone live edit.",
        effects = "edits-open-document",
        targets = LiveTargets,
        writeContract = "agent-v1",
        recoveryPolicy = policy,
        @params = new { discardUnsaved },
        activeConfiguration,
        expectedState,
        requestKey = key,
    };

    private static object AgentCreate(string code) => new
    {
        code,
        purpose = "Create an isolated study part.",
        effects = "edits-open-document",
        newDocument = "part",
        writeContract = "agent-v1",
        recoveryPolicy = "agent-managed",
    };

    // A valid snippet padded with comments to exactly length characters, in text that JSON-escapes heavily (quotes, backslashes,
    // HTML-sensitive and non-ASCII characters, tabs): one character can take six on the wire.
    private static string LongCode(int length)
    {
        const string head = "ctx.SetResult(ctx.Document is not null);\n";
        const string line = "// \"quoted\" C:\\Work\\part <a&b> 'é' 中文 ±→ \t tab\n";
        var code = new System.Text.StringBuilder(head);
        while (code.Length < length)
            code.Append(line);
        return code.ToString(0, length);
    }

    private static async Task<BridgeUnderTest> Ready(BridgeSetup setup, int pid = 4242)
    {
        var bridge = await BridgeUnderTest.StartAsync(setup);
        await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot() is { State: BridgeState.Ready } state &&
            state.Attached?.Pid == pid,
            TimeSpan.FromSeconds(10), "the bound fake instance");
        return bridge;
    }

    private static object Export(bool slow) => new
    {
        code = "throw new InvalidOperationException();",
        purpose = "Inspect the declared export scope",
        effects = "writes-new-files",
        targets = Array.Empty<string>(),
        outputFolder = slow ? @"C:\Work\output-slow" : @"C:\Work\output",
    };

    private static readonly string[] LiveTargets = ["doc:Part1"];
    private static readonly string[] LiveAssemblyTargets = ["doc:Fixture"];
    private static readonly string[] InputDimensionPreferences = [AgentWriteRequest.InputDimensionToggle];
    private static readonly string[] InMemoryPartRoutes = ["isolatedPartCreation", "liveEdit"];
    private static readonly string[] SavedTargets = [@"C:\Work\fixture.SLDPRT"];

    private static object LiveEdit() => new
    {
        code = "throw new InvalidOperationException();",
        purpose = "Inspect a live write target",
        effects = "edits-open-document",
        targets = LiveTargets,
    };

    private static async Task<JsonObject> PollFinal(BridgeUnderTest.Client client, string id) =>
        JsonNode.Parse((await PollFinalText(client, id)).Text)!.AsObject();

    // Long-polls until the change finishes: sw_change answers as soon as its stage moves, so this waits no longer than the
    // change takes, and the generous deadline only bounds a hung change.
    private static async Task<(string Text, bool IsError)> PollFinalText(BridgeUnderTest.Client client, string id)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(90);
        while (DateTime.UtcNow < deadline)
        {
            var (text, isError) = await client.CallTextAsync("sw_change", new { id, waitSeconds = 10 });
            if (JsonNode.Parse(text)!["pending"] is null)
                return (text, isError);
        }
        throw new TimeoutException($"Change {id} did not finish within 90 s.");
    }

    // The whole result a capped answer names: fullResultPath is in the WSL test caller's form.
    private static JsonNode WholeResult(JsonObject capped)
    {
        var path = capped["fullResultPath"]!.GetValue<string>();
        Assert.StartsWith("/mnt/", path, StringComparison.Ordinal);
        return JsonNode.Parse(File.ReadAllText(PathTranslator.ToWindows(path, CallerInfo.Wsl("Ubuntu"))))!;
    }

    private static string Code(JsonObject result) => result["error"]!["code"]!.GetValue<string>();
}
