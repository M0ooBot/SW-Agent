using System.Text.Json.Nodes;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Worker;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Safety;
using Xunit;

namespace SwAgent.Bridge.Tests;

/// <summary>
/// SPEC/11 S1: every refusal names its rule, its class and what the user's mode makes of it (§2.2 item 4), through the real
/// bridge with a fake worker; and a request key is released by a change that never dispatched its act (§5.3, issue #43).
/// </summary>
public sealed class SafetyRefusalTests
{
    private static readonly string[] LiveTargets = ["doc:Part1"];
    private static readonly string[] SavedTargets = [@"C:\Work\fixture.SLDPRT"];
    private static readonly SafetyMode[] Modes = [SafetyMode.Guarded, SafetyMode.Ask, SafetyMode.Auto];

    // One registered rule per class, as the worker reports it; the expected class and reason are the same in every mode. The
    // proof, scope and backup rows have no relaxed path (SafetyWaiverTests covers the ones that have). From S2 the approval rule
    // has its relaxed path (Auto skips it, §6.2) and the mode rule its unrestricted snippet (§7): both are overridable.
    private static readonly (string Rule, string Class, string? Reason, bool ProceedsInAsk)[] WorkerRules =
    [
        (SafetyRules.PlumbingScopeDrift, "plumbing", "plumbing", false),
        (SafetyRules.FloorPrivateDataRoot, "floor", "floor", false),
        // A confirmation rule refused at preflight was never waiting for the user, so it could not proceed with approval.
        (SafetyRules.FloorAskDiscardUnsaved, "floor-ask", "floor-ask", false),
        (SafetyRules.ContractExpectedState, "contract", "contract", false),
        (SafetyRules.RevisionUnverified, "revision", "revision", false),
        (SafetyRules.ProofReadVerifyFindings, "proof", "no-relaxed-path", false),
        (SafetyRules.ScopeLiveTargetReadOnly, "scope", "no-relaxed-path", false),
        (SafetyRules.BackupAssemblyCheckpoint, "backup", "no-relaxed-path", false),
        (SafetyRules.ApprovalWriteConfirmation, "approval", null, false),
        // A mode rule asks in Ask (SPEC/11 §7.1, §6.1 item 7), so the same request would proceed there with the user's answer.
        (SafetyRules.ModeUnrestricted, "mode", null, true),
        (SafetyRules.Unclassified, "unclassified", "unclassified", false),
    ];

    public static TheoryData<string, string, string?, bool, SafetyMode> ClassesByMode()
    {
        var data = new TheoryData<string, string, string?, bool, SafetyMode>();
        foreach (var (rule, @class, reason, proceeds) in WorkerRules)
            foreach (var mode in Modes)
                data.Add(rule, @class, reason, proceeds, mode);
        return data;
    }

    [Theory]
    [MemberData(nameof(ClassesByMode))]
    public async Task A_worker_refusal_reports_its_rule_class_and_mode_policy(string rule, string ruleClass, string? reason,
        bool proceedsInAsk, SafetyMode mode)
    {
        await using var bridge = await Ready(AgentSetup("refuse:" + rule, mode));
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("class-" + rule)));

        Assert.Equal("preflight_failed", Code(result));
        Assert.False(result["actDispatched"]!.GetValue<bool>());
        var error = result["error"]!;
        Assert.Equal(rule, error["ruleId"]!.GetValue<string>());
        Assert.Equal(ruleClass, error["ruleClass"]!.GetValue<string>());
        Assert.Equal(reason is null, error["overridable"]!.GetValue<bool>());
        Assert.Equal(reason, error["reason"]?.GetValue<string>());
        // A check Ask or Auto would waive gets the Guarded next step at the refusal (SPEC/11 S6 acceptance).
        var guardedStep = mode == SafetyMode.Guarded && reason is null && ruleClass is "proof" or "scope" or "backup";
        Assert.Equal(rule == SafetyRules.RevisionUnverified ? SafetyRefusals.AgentV1Generic : guardedStep ? SafetyRefusals.GuardedOverridable : null,
            error["nextStep"]?.GetValue<string>());
        Assert.Equal(proceedsInAsk, result["diagnostic"]!["approvalCouldProceed"]!.GetValue<bool>());
        // The change record keeps the refusal as the agent saw it.
        var saved = Assert.Single(bridge.Host.Changes.Recent(10)).Report!["error"]!;
        Assert.Equal((rule, ruleClass), (saved["ruleId"]!.GetValue<string>(), saved["ruleClass"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData(SafetyMode.Guarded, SafetyRefusals.VerifiedOnlyGuarded)]
    [InlineData(SafetyMode.Ask, SafetyRefusals.VerifiedOnlyRelaxed)]
    [InlineData(SafetyMode.Auto, SafetyRefusals.VerifiedOnlyRelaxed)]
    public async Task A_verified_only_refusal_names_the_agent_managed_resubmission_for_the_mode(SafetyMode mode, string nextStep)
    {
        await using var bridge = await Ready(AgentSetup("ok", mode));
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("verified-only", "verified-only")));

        Assert.Equal("preflight_failed", Code(result));
        var error = result["error"]!;
        Assert.Equal((SafetyRules.ContractVerifiedOnly, "contract", "contract"),
            (error["ruleId"]!.GetValue<string>(), error["ruleClass"]!.GetValue<string>(), error["reason"]!.GetValue<string>()));
        Assert.False(error["overridable"]!.GetValue<bool>());
        Assert.Equal(nextStep, error["nextStep"]!.GetValue<string>());
        Assert.False(result["diagnostic"]!["approvalCouldProceed"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData(SafetyMode.Guarded)]
    [InlineData(SafetyMode.Ask)]
    [InlineData(SafetyMode.Auto)]
    public async Task A_declined_discard_of_unsaved_work_is_floor_ask(SafetyMode mode)
    {
        await using var bridge = await Ready(AgentSetup("scope-drift", mode) with { WriteApprovalPresenter = new FixedApproval(false) });
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("discard", discardUnsaved: true)));

        Assert.Equal("not_confirmed", Code(result));
        var error = result["error"]!;
        // A decline is the user's decision (SPEC/11 §2.2 item 4, as amended): it stands in every mode.
        Assert.Equal((SafetyRules.FloorAskDiscardUnsaved, "floor-ask", SafetyRefusalReasons.Declined),
            (error["ruleId"]!.GetValue<string>(), error["ruleClass"]!.GetValue<string>(), error["reason"]!.GetValue<string>()));
        Assert.False(error["overridable"]!.GetValue<bool>());
        Assert.Equal(SafetyRefusals.DeclinedNextStep, error["nextStep"]!.GetValue<string>());
        Assert.True(result["diagnostic"]!["approvalCouldProceed"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData(SafetyMode.Guarded)]
    [InlineData(SafetyMode.Ask)]
    public async Task A_declined_confirmation_is_an_approval_refusal(SafetyMode mode)
    {
        var setup = AgentSetup("closed-ok", mode);
        await using var bridge = await Ready(setup with
        {
            WorkerArgs = [.. setup.WorkerArgs, "--fake-step-restore", "--fake-step-recover", "restored"],
            WriteApprovalPresenter = new FixedApproval(false),
        });
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", ClosedEdit("approval")));

        Assert.Equal("not_confirmed", Code(result));
        var error = result["error"]!;
        Assert.Equal((SafetyRules.ApprovalWriteConfirmation, "approval"),
            (error["ruleId"]!.GetValue<string>(), error["ruleClass"]!.GetValue<string>()));
        // Auto skips this confirmation (SPEC/11 §6.2), but a decline is the user's decision, not missing proof: it stands in every
        // mode, and the next step never steers the user to Auto to get past it.
        Assert.False(error["overridable"]!.GetValue<bool>());
        Assert.Equal(SafetyRefusalReasons.Declined, error["reason"]!.GetValue<string>());
        Assert.Equal(SafetyRefusals.DeclinedNextStep, error["nextStep"]!.GetValue<string>());
        Assert.DoesNotContain("Auto", error["nextStep"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.True(result["diagnostic"]!["approvalCouldProceed"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Auto_runs_a_confirmed_route_without_showing_the_confirmation()
    {
        var setup = AgentSetup("closed-ok", SafetyMode.Auto);
        var presenter = new CountingApproval(false);
        await using var bridge = await Ready(setup with
        {
            WorkerArgs = [.. setup.WorkerArgs, "--fake-step-restore", "--fake-step-recover", "restored"],
            WriteApprovalPresenter = presenter,
        });
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", ClosedEdit("auto-skip")));

        Assert.True(result["ok"]!.GetValue<bool>(), result.ToJsonString());
        Assert.Equal(0, presenter.Count);
        Assert.Equal("""{"mode":"auto","consent":"mode-skipped","waivers":[],"recoveryLevel":"verified-checkpoint","verificationLevel":"full"}""",
            result["policy"]!.ToJsonString());
        Assert.True(Assert.Single(bridge.Host.Changes.Recent(10)).UndoAvailable);
    }

    [Theory]
    [InlineData(SafetyMode.Guarded)]
    [InlineData(SafetyMode.Auto)]
    public async Task Act_time_scope_drift_is_plumbing(SafetyMode mode)
    {
        await using var bridge = await Ready(AgentSetup("scope-drift", mode) with { WriteApprovalPresenter = new FixedApproval(true) });
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("drift", discardUnsaved: true)));

        Assert.Equal("preflight_failed", Code(result));
        Assert.Equal((SafetyRules.PlumbingScopeDrift, "plumbing"),
            (result["error"]!["ruleId"]!.GetValue<string>(), result["error"]!["reason"]!.GetValue<string>()));
        Assert.False(result["diagnostic"]!["approvalCouldProceed"]!.GetValue<bool>());
    }

    private static readonly string[] LimitedClosedRows =
    [
        WriteCapabilities.ClosedStep, WriteCapabilities.ClosedStepRestore, WriteCapabilities.ClosedStepRecovery,
        AgentWritePlan.Export, AgentWritePlan.ClosedEdit, StepRevisionQualification.AgentFileRestore,
        StepRevisionQualification.AgentFileRecovery,
    ];

    private static readonly RevisionLimit TestLimit = new("34.1.1", "Test limit: the backup restore fails on this revision.",
        "https://github.com/M0ooBot/SW-Agent/blob/main/docs/spikes/sp11-standard-routes.md");

    [Theory]
    [InlineData(SafetyMode.Guarded, AgentWritePlan.Export)]
    [InlineData(SafetyMode.Auto, AgentWritePlan.Export)]
    [InlineData(SafetyMode.Guarded, AgentWritePlan.ClosedEdit)]
    public async Task A_known_limit_capability_refusal_is_scope_without_a_relaxed_path(SafetyMode mode, string route)
    {
        // No shipped row has a known limit, so the test records one on 34.1.1 for the closed routes and their restore, in this
        // test's bridge and in its fake worker.
        using var table = StepRevisionQualification.UseTableForTests(
            StepRevisionQualification.WithKnownLimitsForTests(LimitedClosedRows.Select(row => (row, TestLimit))));
        var setup = AgentSetup("closed-ok", mode);
        await using var bridge = await Ready(setup with
        {
            WorkerArgs = [.. setup.WorkerArgs, "--fake-revision", "34.1.1", "--fake-step-restore", "--fake-step-recover", "restored",
                .. LimitedClosedRows.SelectMany(row => new[] { "--fake-known-limit", row + "@" + TestLimit.Revision })],
            WriteApprovalPresenter = new FixedApproval(true),
        });
        await using var client = await bridge.ConnectAsync();
        object request = route == AgentWritePlan.Export
            ? new
            {
                code = "ctx.SetResult(42);", purpose = "Export an independent closed part.", effects = "writes-new-files",
                targets = SavedTargets, outputFolder = @"C:\Work\output", @params = new { fileName = "fixture.step" },
                writeContract = "agent-v1", recoveryPolicy = "agent-managed",
            }
            : ClosedEdit("limit");
        var result = await Final(client, await client.CallAsync("sw_run_snippet", request));

        Assert.Equal("preflight_failed", Code(result));
        Assert.Equal("capability", result["diagnostic"]!["kind"]!.GetValue<string>());
        var error = result["error"]!;
        Assert.Equal(SafetyRules.ScopeRevisionKnownLimit, error["ruleId"]!.GetValue<string>());
        Assert.Equal(("scope", "no-relaxed-path"), (error["ruleClass"]!.GetValue<string>(), error["reason"]!.GetValue<string>()));
        Assert.False(error["overridable"]!.GetValue<bool>());
        Assert.False(result["diagnostic"]!["approvalCouldProceed"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_request_key_refused_at_preflight_is_admitted_fresh_once_the_refusing_condition_is_gone()
    {
        // Issue #43 item 4: the first preflight refuses (the user then fixes the cause); the retry with the same key must be a
        // fresh change, not a replay of the refusal.
        await using var bridge = await Ready(AgentSetup("refuse-once:" + SafetyRules.ProofLiveTargetReferenced, SafetyMode.Guarded));
        await using var client = await bridge.ConnectAsync();
        var refused = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("issue-43")));
        Assert.Equal("preflight_failed", Code(refused));
        var refusedId = refused["changeId"]!.GetValue<string>();

        var retried = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("issue-43")));
        Assert.True(retried["ok"]!.GetValue<bool>(), retried.ToJsonString());
        Assert.NotEqual(refusedId, retried["changeId"]!.GetValue<string>());
        Assert.True(retried["actDispatched"]!.GetValue<bool>());
        Assert.Equal(2, bridge.Host.Changes.Recent(10).Count);

        // The dispatched change now owns the key: the same request replays it.
        var (replayed, replayError) = await client.CallAsync("sw_run_snippet", AgentEdit("issue-43"));
        Assert.False(replayError);
        Assert.Equal(retried["changeId"]!.GetValue<string>(), (replayed["changeId"] ?? replayed["id"])!.GetValue<string>());
        Assert.Equal(2, bridge.Host.Changes.Recent(10).Count);
    }

    [Fact]
    public async Task A_declined_change_releases_its_request_key_so_a_new_request_asks_again()
    {
        var presenter = new CountingApproval(approve: false);
        await using var bridge = await Ready(AgentSetup("scope-drift", SafetyMode.Guarded) with { WriteApprovalPresenter = presenter });
        await using var client = await bridge.ConnectAsync();
        var first = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("declined", discardUnsaved: true)));
        var second = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("declined", discardUnsaved: true)));

        Assert.Equal(("not_confirmed", "not_confirmed"), (Code(first), Code(second)));
        Assert.NotEqual(first["changeId"]!.GetValue<string>(), second["changeId"]!.GetValue<string>());
        Assert.Equal(2, presenter.Count);
    }

    [Fact]
    public async Task Released_keys_survive_a_restart_and_the_dispatched_holder_still_replays()
    {
        using var folder = new TempFolder();
        var setup = AgentSetup("refuse-once:" + SafetyRules.ScopeLiveTargetHidden, SafetyMode.Guarded) with
        {
            ExistingDataRoot = new SwAgent.Core.DataRoot(folder.Path),
        };
        string holder;
        await using (var bridge = await Ready(setup))
        {
            await using var client = await bridge.ConnectAsync();
            Assert.Equal("preflight_failed", Code(await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("restart-key")))));
            var retried = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("restart-key")));
            Assert.True(retried["ok"]!.GetValue<bool>(), retried.ToJsonString());
            holder = retried["changeId"]!.GetValue<string>();
        }

        // An older bridge refuses to load a history in which two records share a request binding ("Multiple changes have the
        // same durable request key"), so the released record carries its binding in releasedRequestBinding instead.
        var records = Directory.EnumerateFiles(setup.ExistingDataRoot!.ChangesDir, "c_*.json")
            .Select(path => JsonNode.Parse(File.ReadAllText(path))!.AsObject()).ToArray();
        Assert.Equal(2, records.Length);
        var held = records.Select(record => record["requestBinding"]).OfType<JsonObject>()
            .Select(binding => (binding["callerSid"]!.GetValue<string>(), binding["key"]!.GetValue<string>())).ToArray();
        Assert.Equal(held.Length, held.Distinct().Count());
        Assert.Equal(holder, Assert.Single(records, record => record["requestBinding"] is JsonObject)["id"]!.GetValue<string>());
        var released = Assert.Single(records, record => record["releasedRequestBinding"] is JsonObject);
        Assert.Equal("restart-key", released["releasedRequestBinding"]!["key"]!.GetValue<string>());

        // Two durable records name the key; only the dispatched one holds it, so the index loads and replays that one.
        await using var restarted = await Ready(setup);
        await using var reader = await restarted.ConnectAsync();
        var (durable, durableError) = await reader.CallAsync("sw_run_snippet", AgentEdit("restart-key"));
        Assert.False(durableError, durable.ToJsonString());
        Assert.Equal(holder, durable["changeId"]!.GetValue<string>());
        Assert.Equal(2, restarted.Host.Changes.Recent(10).Count);
    }

    [Fact]
    public void Annotate_is_idempotent_and_leaves_successes_and_other_codes_alone()
    {
        var refusal = ToolResult.Failure(ErrorCode.PreflightFailed, "refused");
        var once = SafetyRefusals.Annotate(refusal, SafetyMode.Guarded);
        Assert.Equal("unclassified", once.ToJson()["error"]!["ruleId"]!.GetValue<string>());
        Assert.Equal(once.ToJsonString(), SafetyRefusals.Annotate(once, SafetyMode.Auto).ToJsonString());

        var busy = ToolResult.Failure(ErrorCode.UserBusy, "The user is in a sketch.");
        Assert.Equal(busy.ToJsonString(), SafetyRefusals.Annotate(busy, SafetyMode.Auto).ToJsonString());
        var ok = ToolResult.Success("Done.");
        Assert.Equal(ok.ToJsonString(), SafetyRefusals.Annotate(ok, SafetyMode.Ask).ToJsonString());

        // A failure under another code that names a rule (a Kit refusal is invalid_argument) gets the same fields.
        var kit = SafetyRefusals.Annotate(SafetyRefusals.WithRule(ToolResult.Failure(ErrorCode.InvalidArgument, "On the WSL file system."),
            SafetyRules.FloorWslFileSystem), SafetyMode.Auto).ToJson()["error"]!;
        Assert.Equal(("floor", "floor", false), (kit["ruleClass"]!.GetValue<string>(), kit["reason"]!.GetValue<string>(), kit["overridable"]!.GetValue<bool>()));

        // A rule a site already named is kept unless it is replaced.
        var named = SafetyRefusals.WithRule(ToolResult.Failure(ErrorCode.PreflightFailed, "x"), SafetyRules.RevisionUnverified);
        Assert.Equal(SafetyRules.RevisionUnverified, SafetyRefusals.WithRule(named, SafetyRules.PlumbingWorkerCapability).ToJson()["error"]!["ruleId"]!.GetValue<string>());
        Assert.Equal(SafetyRules.PlumbingWorkerCapability,
            SafetyRefusals.WithRule(named, SafetyRules.PlumbingWorkerCapability, replace: true).ToJson()["error"]!["ruleId"]!.GetValue<string>());

        // A rule this bridge does not know is unclassified.
        var unknown = SafetyRefusals.Annotate(SafetyRefusals.WithRule(ToolResult.Failure(ErrorCode.VerifyFailed, "x"), "proof.from-the-future"),
            SafetyMode.Auto).ToJson()["error"]!;
        Assert.Equal(("unclassified", "unclassified"), (unknown["ruleId"]!.GetValue<string>(), unknown["ruleClass"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData(WriteCapabilities.NativeClosedPart, "effects \"modifies-models\" and the closed part as the target")]
    [InlineData(WriteCapabilities.ClosedStep, "params.fileName ending in .step")]
    [InlineData(LivePartWriteScope.Capability, "effects \"edits-open-document\"")]
    [InlineData(LivePartWriteScope.SaveCapability, "for a checked save to its current path")]
    [InlineData(FirstSaveWriteScope.Capability, "params.fileName ending in .sldprt")]
    [InlineData(CreatedPartWriteScope.Capability, "newDocument: \"part\"")]
    [InlineData(StudyCaptureActRequest.Capability, "Check sw_status.writeCapabilities for the agent-v1 route")]
    public void A_legacy_revision_refusal_names_the_equivalent_agent_v1_request(string capability, string expected) =>
        Assert.Contains(expected, SafetyRefusals.AgentV1Equivalent(capability), StringComparison.Ordinal);

    [Fact]
    public void A_legacy_capability_block_on_an_unverified_revision_carries_the_agent_v1_next_step()
    {
        var rule = SafetyRefusals.CapabilityRule("32.5.0", WriteCapabilities.NativeClosedPart);
        Assert.Equal(SafetyRules.RevisionUnverified, rule);
        var result = SafetyRefusals.Annotate(WriteAdmission.WriteDiagnostic("32.5.0", "legacy-closed-native-edit", SavedTargets, "capability",
            "not verified", WriteCapabilityStatus.CapabilityNextStep, capability: WriteCapabilities.NativeClosedPart, ruleId: rule,
            ruleNextStep: SafetyRefusals.AgentV1Equivalent(WriteCapabilities.NativeClosedPart)), SafetyMode.Guarded).ToJson();
        Assert.Equal(("revision", "revision"), (result["error"]!["ruleClass"]!.GetValue<string>(), result["error"]!["reason"]!.GetValue<string>()));
        Assert.Contains("writeContract \"agent-v1\"", result["error"]!["nextStep"]!.GetValue<string>(), StringComparison.Ordinal);
        // The diagnostic keeps today's next step; the structured one is additive.
        Assert.Equal(WriteCapabilityStatus.CapabilityNextStep, result["diagnostic"]!["nextStep"]!.GetValue<string>());

        Assert.Equal(SafetyRules.PlumbingWorkerCapability, SafetyRefusals.CapabilityRule("34.0.0", WriteCapabilities.NativeClosedPart));
        Assert.Equal(SafetyRules.PlumbingWorkerCapability, SafetyRefusals.CapabilityRule("34.0.0", "not-a-policy-row"));
        // A worker that has not reported its revision is plumbing, never an agent-v1 hint.
        Assert.Equal(SafetyRules.PlumbingRevisionUnreported, SafetyRefusals.CapabilityRule(null, AgentWritePlan.LiveEdit));
        Assert.Equal(SafetyRules.PlumbingRevisionUnreported, SafetyRefusals.CapabilityRule(null, WriteCapabilities.NativeClosedPart));
    }

    [Fact]
    public void The_worker_observation_rule_matches_the_registry()
    {
        Assert.Equal(SafetyRules.ProofWriteDiskObservation, SwAgent.Win32.Files.FileWriteObservation.UnavailableRule);
        Assert.Equal(SafetyRules.DataKey, SwAgent.Win32.Files.FileWriteObservation.RuleDataKey);
    }

    internal static BridgeSetup AgentSetup(string mode, SafetyMode safety) => new()
    {
        WorkerArgs = ["--fake-attached", "4242", "--fake-agent-write", mode],
        InlineWindow = TimeSpan.FromMilliseconds(200),
        SessionGrace = TimeSpan.FromSeconds(1),
        SafetyModes = new FixedMode(safety),
    };

    internal static object AgentEdit(string key, string policy = "agent-managed", bool discardUnsaved = false) => new
    {
        code = "ctx.SetResult(Kit.Read.OpenDocuments());",
        purpose = "Test an admitted standalone live edit.",
        effects = "edits-open-document",
        targets = LiveTargets,
        writeContract = "agent-v1",
        recoveryPolicy = policy,
        @params = new { discardUnsaved },
        requestKey = key,
    };

    // A live edit whose act meets a waivable rule the preflight could not probe (the fake worker's params.actRule).
    internal static Dictionary<string, object> AgentEditMeetingAtAct(string key, string actRule, string? priorChangeId = null,
        string? actTarget = null, bool actFail = false, string code = "ctx.SetResult(Kit.Read.OpenDocuments());")
    {
        var arguments = new Dictionary<string, object>
        {
            ["code"] = code,
            ["purpose"] = "Test an act-time waiver.",
            ["effects"] = "edits-open-document",
            ["targets"] = LiveTargets,
            ["writeContract"] = "agent-v1",
            ["recoveryPolicy"] = "agent-managed",
            ["params"] = actFail ? new { actRule, actFail } : actTarget is null ? (object)new { actRule } : new { actRule, actTarget },
            ["requestKey"] = key,
        };
        if (priorChangeId is not null)
            arguments["priorChangeId"] = priorChangeId;
        return arguments;
    }

    private static object ClosedEdit(string key) => new
    {
        code = "ctx.SetResult(42);", purpose = "Edit an independent closed part.", effects = "modifies-models",
        targets = SavedTargets, writeContract = "agent-v1", recoveryPolicy = "agent-managed", requestKey = key,
    };

    internal static async Task<BridgeUnderTest> Ready(BridgeSetup setup)
    {
        var bridge = await BridgeUnderTest.StartAsync(setup);
        await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot() is { Attached.Pid: 4242, State: BridgeState.Ready },
            TimeSpan.FromSeconds(10), "the bound fake instance");
        return bridge;
    }

    // The final answer: the inline one, or the change's report once it finishes.
    internal static async Task<JsonObject> Final(BridgeUnderTest.Client client, (JsonObject Result, bool IsError) answer)
    {
        var result = answer.Result;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(90);
        while (result["pending"] is not null)
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The change did not finish within 90 s.");
            var id = result["id"]!.GetValue<string>();
            (result, _) = await client.CallAsync("sw_change", new { id, waitSeconds = 10 });
        }
        return result;
    }

    internal static string Code(JsonObject result) => result["error"]!["code"]!.GetValue<string>();

    internal sealed class FixedMode(SafetyMode mode) : ISafetyModeSource
    {
        public SafetyMode Mode { get; set; } = mode;

        public SafetyMode Current => Mode;
    }

    private sealed class FixedApproval(bool approve) : IWriteApprovalPresenter
    {
        public Task<bool> PresentAsync(WriteApproval approval, CancellationToken cancellationToken) => Task.FromResult(approve);
    }

    private sealed class CountingApproval(bool approve) : IWriteApprovalPresenter
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public Task<bool> PresentAsync(WriteApproval approval, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _count);
            return Task.FromResult(approve);
        }
    }
}
