using System.Text.Json.Nodes;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Worker;
using SwAgent.Core.Ipc;
using SwAgent.Core.Safety;
using Xunit;

namespace SwAgent.Bridge.Tests.Safety;

/// <summary>
/// SPEC/11 §7 through a real bridge and a fake worker: the unrestricted snippet's mode gate before admission, its change record and
/// policy, the receipt checks, floor breaches shown once in sw_status, and an interrupted act ending partial without needs_recovery.
/// </summary>
public sealed class UnrestrictedSnippetTests
{
    private static readonly string[] Targets = [@"C:\Work\assembly.SLDASM"];

    [Fact]
    public async Task Guarded_refuses_it_before_admission()
    {
        await using var bridge = await Ready(Setup("ok", SafetyMode.Guarded));
        await using var client = await bridge.ConnectAsync();
        var (result, _) = await client.CallAsync("sw_run_snippet", Snippet("gate-guarded"));

        Assert.Equal("preflight_failed", Code(result));
        var error = result["error"]!;
        Assert.Equal((SafetyRules.ModeUnrestricted, "mode"), (error["ruleId"]!.GetValue<string>(), error["ruleClass"]!.GetValue<string>()));
        Assert.True(error["overridable"]!.GetValue<bool>());
        Assert.Null(error["reason"]);
        Assert.Contains("Auto", error["nextStep"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("only in Ask mode, after the user allows them, or in Auto mode", error["message"]!.GetValue<string>(), StringComparison.Ordinal);
        // Ask would ask the user and run it (SPEC/11 §7.1).
        Assert.True(result["diagnostic"]!["approvalCouldProceed"]!.GetValue<bool>());
        Assert.Equal(UnrestrictedSnippetRequest.Route, result["diagnostic"]!["attemptedRoute"]!.GetValue<string>());
        Assert.Empty(bridge.Host.Changes.Recent(10));
    }

    [Fact]
    public async Task Auto_runs_it_in_the_write_slot_and_records_the_waiver_and_recovery_level()
    {
        await using var bridge = await Ready(Setup("ok", SafetyMode.Auto));
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", Snippet("auto-ok")));

        Assert.True(result["ok"]!.GetValue<bool>(), result.ToJsonString());
        Assert.Equal("ok", result["outcome"]!.GetValue<string>());
        Assert.Equal(UnrestrictedSnippetRequest.Route, result["route"]!.GetValue<string>());
        Assert.Equal(42, result["result"]!.GetValue<int>());
        Assert.True(result["waived"]!.GetValue<bool>());
        var policy = result["policy"]!;
        Assert.Equal(("auto", "mode-skipped", "unverified-copy", "reduced"), (policy["mode"]!.GetValue<string>(), policy["consent"]!.GetValue<string>(),
            policy["recoveryLevel"]!.GetValue<string>(), policy["verificationLevel"]!.GetValue<string>()));
        var waiver = Assert.Single(policy["waivers"]!.AsArray())!;
        Assert.Equal((SafetyRules.ModeUnrestricted, "mode", "preflight", "auto"), (waiver["ruleId"]!.GetValue<string>(),
            waiver["class"]!.GetValue<string>(), waiver["foundAt"]!.GetValue<string>(), waiver["decision"]!.GetValue<string>()));
        Assert.Equal(Targets, waiver["targets"]!.AsArray().Select(target => target!.GetValue<string>()));
        Assert.Single(result["copies"]!["live"]!.AsArray());

        var record = Assert.Single(bridge.Host.Changes.Recent(10));
        Assert.Equal(SnippetRequest.Tool, record.Tool);
        Assert.False(record.UndoAvailable);
        Assert.Contains(record.Stages, step => step.Stage == ChangeStage.Acting);
        Assert.Null(bridge.Host.Changes.SlotStatus);
    }

    [Theory]
    [InlineData("drawing-bystander")]
    [InlineData("drawing-target")]
    public async Task An_open_drawing_does_not_fail_the_preflight(string mode)
    {
        await using var bridge = await Ready(Setup(mode, SafetyMode.Auto));
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", Snippet(mode)));

        Assert.True(result["ok"]!.GetValue<bool>(), result.ToJsonString());
    }

    [Fact]
    public async Task A_floor_breach_is_reported_and_shown_once_in_the_owning_sessions_status()
    {
        await using var bridge = await Ready(Setup("breach", SafetyMode.Auto));
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", Snippet("breach")));

        Assert.True(result["ok"]!.GetValue<bool>(), result.ToJsonString());
        var breach = Assert.Single(result["floorBreached"]!.AsArray())!;
        Assert.Equal(SafetyRules.FloorAskDiscardUnsaved, breach["ruleId"]!.GetValue<string>());
        Assert.EndsWith(@"live\bystander.SLDPRT", breach["earlierState"]!["liveCopy"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Single(result["vetoedSaves"]!.AsArray());

        var (first, _) = await client.CallAsync("sw_status");
        var warning = Assert.Single(first["floorBreaches"]!.AsArray())!;
        Assert.Equal(result["changeId"]!.GetValue<string>(), warning["changeId"]!.GetValue<string>());
        var (second, _) = await client.CallAsync("sw_status");
        Assert.Null(second["floorBreaches"]);

        // The change record keeps when the breach was shown, and the history counts its breaches.
        var id = result["changeId"]!.GetValue<string>();
        Assert.NotNull(bridge.Host.Changes.Find(id)!.FloorBreachesShown);
        var (history, _) = await client.CallAsync("sw_changes_list");
        var columns = history["columns"]!.AsArray().Select(column => column!.GetValue<string>()).ToList();
        var row = Assert.Single(history["rows"]!.AsArray())!.AsArray();
        Assert.Equal(1, row[columns.IndexOf("floorBreaches")]!.GetValue<int>());
    }

    [Fact]
    public async Task A_failed_snippet_that_already_changed_documents_ends_partial()
    {
        await using var bridge = await Ready(Setup("failed-changed", SafetyMode.Auto));
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", Snippet("failed-changed")));

        Assert.Equal("query_failed", Code(result));
        Assert.Equal("partial", result["outcome"]!.GetValue<string>());
        Assert.Single(result["floorBreached"]!.AsArray());
    }

    [Fact]
    public async Task A_receipt_without_an_after_check_ends_verify_incomplete_and_still_reports_its_breaches()
    {
        await using var bridge = await Ready(Setup("notices-only", SafetyMode.Auto));
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", Snippet("notices-only")));

        Assert.Equal("verify_incomplete", Code(result));
        Assert.Equal("verify_incomplete", result["outcome"]!.GetValue<string>());
        Assert.Equal("notices-only", result["policy"]!["verificationLevel"]!.GetValue<string>());
        Assert.Single(result["floorBreached"]!.AsArray());
        var (status, _) = await client.CallAsync("sw_status");
        Assert.Single(status["floorBreaches"]!.AsArray());
    }

    [Fact]
    public async Task An_interruption_while_verifying_ends_verify_incomplete_with_the_copies()
    {
        await using var bridge = await Ready(Setup("crash-verifying", SafetyMode.Auto));
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", Snippet("crash-verifying")));

        Assert.Equal("verify_incomplete", result["outcome"]!.GetValue<string>());
        Assert.Contains("could not detect what it saved or closed", result["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.True(result["actDispatched"]!.GetValue<bool>());
        var record = Assert.Single(bridge.Host.Changes.Recent(10));
        Assert.DoesNotContain(record.Stages, step => step.Stage == ChangeStage.NeedsRecovery);
        Assert.Null(bridge.Host.Changes.SlotStatus);
    }

    [Fact]
    public async Task A_bridge_restart_while_acting_ends_the_change_partial_with_its_copies_and_frees_the_write_slot()
    {
        using var folder = new TempFolder();
        var data = new SwAgent.Core.DataRoot(folder.Path);
        var request = System.Text.Json.JsonSerializer.SerializeToElement(new { original = new { effects = UnrestrictedSnippetRequest.Effect } });
        string id;
        await using (var first = await Ready(Setup("ok", SafetyMode.Auto) with { ExistingDataRoot = data }))
        {
            Assert.True(first.Host.Changes.TryAdmit(new ChangeOwner("owner", "test agent"), new ChangeInstance(4242, DateTimeOffset.UtcNow),
                SnippetRequest.Tool, "Unrestricted snippet", request, out var admitted, ChangePolicy.Admitted(SafetyMode.Auto)));
            id = admitted.Id;
            first.Host.Changes.Advance(id, ChangeStage.Queued, ChangeStage.Preflight);
            first.Host.Changes.Advance(id, ChangeStage.Preflight, ChangeStage.Backup);
            first.Host.Changes.Advance(id, ChangeStage.Backup, ChangeStage.Acting);
            var copies = new UnrestrictedCopies(id, [new("document:" + new string('b', 32), "bystander.SLDPRT", @"C:\Work\bystander.SLDPRT",
                @"C:\b\live\bystander.SLDPRT")], [], false, []);
            Directory.CreateDirectory(Path.Combine(data.BackupsDir, id));
            File.WriteAllBytes(Path.Combine(data.BackupsDir, id, UnrestrictedCopies.FileName), copies.ToUtf8());
        }

        // The bridge stopped with the change at acting; the next start settles it (WriteAdmission.SettleInterruptedPreflight).
        await using var second = await Ready(Setup("ok", SafetyMode.Auto) with { ExistingDataRoot = data });
        var record = second.Host.Changes.Find(id)!;
        Assert.Equal((ChangeStage.Done, "partial"), (record.Stage, record.Outcome));
        Assert.DoesNotContain(record.Stages, step => step.Stage == ChangeStage.NeedsRecovery);
        Assert.Equal("unverified-copy", record.Report!["recoveryLevel"]!.GetValue<string>());
        Assert.Contains("could not detect what it saved or closed", record.Report!["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Null(second.Host.Changes.SlotStatus);
    }

    [Fact]
    public async Task A_mode_change_between_the_first_check_and_the_freeze_refuses_before_the_act()
    {
        await using var bridge = await Ready(Setup("ok", SafetyMode.Auto) with { SafetyModes = new FlippingMode(SafetyMode.Auto, SafetyMode.Guarded) });
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", Snippet("flip")));

        Assert.Equal("preflight_failed", Code(result));
        Assert.Equal(SafetyRules.ModeUnrestricted, result["error"]!["ruleId"]!.GetValue<string>());
        Assert.DoesNotContain(bridge.Host.Changes.Recent(10), change => change.Stages.Any(step => step.Stage == ChangeStage.Acting));
    }

    [Fact]
    public void Extensions_and_service_clients_are_refused_in_every_mode()
    {
        var refusal = WriteAdmission.UnrestrictedCallerRefusal("34.1.1", Targets, null);
        var annotated = SafetyRefusals.Annotate(refusal, SafetyMode.Auto).ToJson();

        var error = annotated["error"]!;
        Assert.Equal((SafetyRules.ModeUnrestricted, "mode", SafetyRefusalReasons.Caller),
            (error["ruleId"]!.GetValue<string>(), error["ruleClass"]!.GetValue<string>(), error["reason"]!.GetValue<string>()));
        Assert.False(error["overridable"]!.GetValue<bool>());
        Assert.DoesNotContain("Auto", error["nextStep"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(121)]
    public async Task A_timeout_outside_the_route_limits_is_refused(int minutes)
    {
        await using var bridge = await Ready(Setup("ok", SafetyMode.Auto));
        await using var client = await bridge.ConnectAsync();
        var request = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(Snippet("timeout")))!.AsObject();
        request["timeoutMinutes"] = minutes;
        var (result, _) = await client.CallAsync("sw_run_snippet", request);

        Assert.Equal("invalid_argument", Code(result));
        Assert.Contains("timeoutMinutes", result["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(bridge.Host.Changes.Recent(10));
    }

    [Fact]
    public async Task A_failed_snippet_ends_failed_with_what_it_changed_and_the_copies()
    {
        await using var bridge = await Ready(Setup("script-failed", SafetyMode.Auto));
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", Snippet("failed")));

        Assert.Equal("query_failed", Code(result));
        Assert.Equal("failed", result["outcome"]!.GetValue<string>());
        Assert.Contains("boom", result["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.NotNull(result["copies"]);
        Assert.Equal("unverified-copy", result["policy"]!["recoveryLevel"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_receipt_for_another_plan_is_not_accepted()
    {
        await using var bridge = await Ready(Setup("wrong-receipt", SafetyMode.Auto));
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", Snippet("wrong")));

        Assert.Equal("verify_incomplete", Code(result));
        Assert.Equal("verify_incomplete", result["outcome"]!.GetValue<string>());
        Assert.True(result["actDispatched"]!.GetValue<bool>());
    }

    [Fact]
    public async Task An_interrupted_act_ends_partial_and_frees_the_write_slot()
    {
        await using var bridge = await Ready(Setup("crash", SafetyMode.Auto));
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", Snippet("crash")));

        Assert.Equal("partial", result["outcome"]!.GetValue<string>());
        Assert.Contains("restored nothing", result["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
        var record = Assert.Single(bridge.Host.Changes.Recent(10));
        Assert.Equal(ChangeStage.Done, record.Stage);
        Assert.DoesNotContain(record.Stages, step => step.Stage == ChangeStage.NeedsRecovery);
        Assert.Null(bridge.Host.Changes.SlotStatus);
    }

    [Fact]
    public async Task A_floor_refusal_at_preflight_runs_nothing()
    {
        await using var bridge = await Ready(Setup("refuse-floor", SafetyMode.Auto));
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", Snippet("floor")));

        Assert.Equal("preflight_failed", Code(result));
        Assert.Equal((SafetyRules.FloorPrivateDataRoot, "floor"), (result["error"]!["ruleId"]!.GetValue<string>(), result["error"]!["reason"]!.GetValue<string>()));
        Assert.False(result["actDispatched"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_worker_without_the_capability_refuses_before_admission()
    {
        await using var bridge = await Ready(Setup("no-capability", SafetyMode.Auto));
        await using var client = await bridge.ConnectAsync();
        var (result, _) = await client.CallAsync("sw_run_snippet", Snippet("capability"));

        Assert.Equal("preflight_failed", Code(result));
        Assert.Equal(SafetyRules.PlumbingWorkerCapability, result["error"]!["ruleId"]!.GetValue<string>());
        Assert.Empty(bridge.Host.Changes.Recent(10));
    }

    [Theory]
    [InlineData("writeContract", "agent-v1")]
    [InlineData("recoveryPolicy", "agent-managed")]
    [InlineData("newDocument", "part")]
    [InlineData("scriptId", "export-step")]
    public async Task Scoped_route_fields_are_refused(string field, string value)
    {
        await using var bridge = await Ready(Setup("ok", SafetyMode.Auto));
        await using var client = await bridge.ConnectAsync();
        var request = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(Snippet("fields")))!.AsObject();
        request[field] = value;
        var (result, _) = await client.CallAsync("sw_run_snippet", request);

        Assert.Equal("invalid_argument", Code(result));
        Assert.Contains(field, result["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(bridge.Host.Changes.Recent(10));
    }

    [Fact]
    public async Task A_request_key_replays_a_dispatched_unrestricted_change()
    {
        await using var bridge = await Ready(Setup("ok", SafetyMode.Auto));
        await using var client = await bridge.ConnectAsync();
        var first = await Final(client, await client.CallAsync("sw_run_snippet", Snippet("replay")));
        var (again, _) = await client.CallAsync("sw_run_snippet", Snippet("replay"));

        Assert.Equal(first["changeId"]!.GetValue<string>(), again["changeId"]!.GetValue<string>());
        Assert.Single(bridge.Host.Changes.Recent(10));
    }

    [Fact]
    public async Task Status_says_unrestricted_snippets_are_available_in_Auto_and_confirmations_are_skipped()
    {
        await using var bridge = await Ready(Setup("ok", SafetyMode.Auto));
        // sw_status reads the mode the tray holds; the fixed source above is what the write gate freezes.
        Assert.Null(bridge.Host.SetSafetyMode(SafetyMode.Auto));
        await using var client = await bridge.ConnectAsync();
        var (status, _) = await client.CallAsync("sw_status");

        Assert.Equal("available", status["safetyMode"]!["unrestrictedSnippets"]!.GetValue<string>());
        // With the S4a write waivers (proof, scope, backup) first, in class order.
        Assert.Equal(["proof", "scope", "backup", "approval", "mode"], status["safetyMode"]!["relaxes"]!.AsArray().Select(item => item!.GetValue<string>()));
        Assert.Equal("mode-skipped", status["writeCapabilities"]!["closedNativeEdit"]!["approvalPolicy"]!.GetValue<string>());
        Assert.Equal("risk-based", status["writeCapabilities"]!["liveEdit"]!["approvalPolicy"]!.GetValue<string>());
    }

    private static BridgeSetup Setup(string mode, SafetyMode safety) => new()
    {
        WorkerArgs = ["--fake-attached", "4242", "--fake-unrestricted", mode],
        InlineWindow = TimeSpan.FromMilliseconds(200),
        SessionGrace = TimeSpan.FromSeconds(1),
        SafetyModes = new FixedMode(safety),
    };

    private static object Snippet(string key) => new
    {
        code = "ctx.SetResult(42);",
        purpose = "Add a sketch dimension to a part the open assembly loads hidden.",
        effects = "unrestricted",
        targets = Targets,
        requestKey = key,
    };

    private static async Task<BridgeUnderTest> Ready(BridgeSetup setup)
    {
        var bridge = await BridgeUnderTest.StartAsync(setup);
        await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot() is { Attached.Pid: 4242, State: BridgeState.Ready },
            TimeSpan.FromSeconds(10), "the bound fake instance");
        return bridge;
    }

    private static async Task<JsonObject> Final(BridgeUnderTest.Client client, (JsonObject Result, bool IsError) answer)
    {
        var result = answer.Result;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(90);
        while (result["pending"] is not null)
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The change did not finish within 90 s.");
            (result, _) = await client.CallAsync("sw_change", new { id = result["id"]!.GetValue<string>(), waitSeconds = 10 });
        }
        return result;
    }

    private static string Code(JsonObject result) => result["error"]!["code"]!.GetValue<string>();

    private sealed class FixedMode(SafetyMode mode) : ISafetyModeSource
    {
        public SafetyMode Current => mode;
    }

    // The user changes the mode in the tray between the request's first check and the freeze at admission.
    private sealed class FlippingMode(SafetyMode first, SafetyMode then) : ISafetyModeSource
    {
        private int _reads;

        public SafetyMode Current => Interlocked.Increment(ref _reads) == 1 ? first : then;
    }
}
