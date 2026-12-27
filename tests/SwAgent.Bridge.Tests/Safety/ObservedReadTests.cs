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
/// SPEC/11 §6.1 and §12 S3 through the real bridge with a fake worker: the verification each mode runs, the refusals that name
/// <c>mode.observed-read</c> and the read rules it covers, the observed result's fields, its history in <c>sw_changes_list</c>,
/// and a write admitted while an observed read runs.
/// </summary>
public sealed class ObservedReadTests
{
    private const string AssemblyTarget = @"C:\Work\top.SLDASM";
    private const string PartTarget = @"C:\Work\gear.SLDPRT";
    private static readonly string[] LiveTarget = ["doc:Part1"];
    private static readonly string[] AgentWrite = ["--fake-agent-write", "ok"];

    [Fact]
    public async Task Guarded_refuses_an_observed_read_with_an_overridable_rule()
    {
        // Ask asks the user instead (AskModeTests).
        const SafetyMode mode = SafetyMode.Guarded;
        const string nextStep = SafetyRefusals.ObservedReadGuarded;
        await using var bridge = await Ready(mode);
        await using var client = await bridge.ConnectAsync();
        var (result, isError) = await client.CallAsync("sw_run_snippet", Read(AssemblyTarget, "observed"));

        Assert.True(isError);
        var error = result["error"]!;
        Assert.Equal("preflight_failed", error["code"]!.GetValue<string>());
        Assert.Equal((SafetyRules.ModeObservedRead, "proof"), (error["ruleId"]!.GetValue<string>(), error["ruleClass"]!.GetValue<string>()));
        Assert.True(error["overridable"]!.GetValue<bool>());
        Assert.Null(error["reason"]);
        Assert.Equal(nextStep, error["nextStep"]!.GetValue<string>());
        Assert.Empty(bridge.Host.ObservedReads.Recent(10));
    }

    [Fact]
    public async Task Auto_runs_an_observed_read_and_reports_it_without_a_change_record()
    {
        await using var bridge = await Ready(SafetyMode.Auto);
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", Read(AssemblyTarget, "observed")));

        Assert.True(result["ok"]!.GetValue<bool>(), result.ToJsonString());
        Assert.Equal(ObservedReads.ObservedSummary, result["summary"]!.GetValue<string>());
        Assert.Equal("observed", result["verification"]!.GetValue<string>());
        Assert.True(result["waived"]!.GetValue<bool>());
        var waiver = Assert.Single(result["waivers"]!.AsArray())!;
        Assert.Equal((SafetyRules.ModeObservedRead, "proof", "auto", "preflight"),
            (waiver["ruleId"]!.GetValue<string>(), waiver["class"]!.GetValue<string>(), waiver["decision"]!.GetValue<string>(), waiver["foundAt"]!.GetValue<string>()));
        Assert.Equal(6, result["value"]!["components"]!.GetValue<int>());
        Assert.Equal("changedDuringJob", Assert.Single(result["findings"]!.AsArray())!["kind"]!.GetValue<string>());
        // A job, not a change (SPEC/11 §6.1 item 6): no change record and no write slot.
        Assert.Empty(bridge.Host.Changes.Recent(10));

        var history = await History(bridge);
        Assert.Equal(("ok", "auto", 1, 1, false), (history.Outcome, history.Mode, history.Waivers, history.Findings, history.Withheld));
        // SPEC/11 §9 item 4: the monitor counts the observed read by its rule, and nothing as a waived change.
        Assert.Equal([SafetyRules.ModeObservedRead], history.RuleIds!);
        MonitorSafety? counts = null;
        await FakeWorkers.Until(() => (counts = bridge.Host.Observations.State.Safety) is { ObservedReads: 1 }, TimeSpan.FromSeconds(10),
            "the observed read in the monitor's counts");
        Assert.Equal((0L, 0L), (counts!.DirectCom, counts.WaivedChanges));
        Assert.Equal(new MonitorRuleCount(SafetyRules.ModeObservedRead, 1), Assert.Single(counts.Observed));

        var (listed, _) = await client.CallAsync("sw_changes_list", new { includeReads = true });
        var columns = listed["columns"]!.AsArray().Select(column => column!.GetValue<string>()).ToArray();
        Assert.Equal("read", columns[^1]);
        var row = Assert.Single(listed["rows"]!.AsArray())!.AsArray();
        Assert.Equal(history.Id, row[0]!.GetValue<string>());
        Assert.Equal("observed", row[^1]!["verification"]!.GetValue<string>());
        var (plain, _) = await client.CallAsync("sw_changes_list", new { });
        Assert.Empty(plain["rows"]!.AsArray());
        Assert.DoesNotContain("read", plain["columns"]!.AsArray().Select(column => column!.GetValue<string>()));
    }

    [Theory]
    [InlineData(SafetyMode.Auto, AssemblyTarget, null, "observed")]
    [InlineData(SafetyMode.Auto, PartTarget, null, "verified")]
    [InlineData(SafetyMode.Auto, AssemblyTarget, "verified", "verified")]
    [InlineData(SafetyMode.Guarded, AssemblyTarget, "auto", "verified")]
    [InlineData(SafetyMode.Ask, AssemblyTarget, "auto", "verified")]
    [InlineData(SafetyMode.Guarded, AssemblyTarget, null, "verified")]
    public async Task Each_mode_resolves_the_requested_verification(SafetyMode mode, string target, string? verification, string expected)
    {
        await using var bridge = await Ready(mode);
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", Read(target, verification)));
        Assert.True(result["ok"]!.GetValue<bool>(), result.ToJsonString());
        Assert.Equal(expected, result["verification"]!.GetValue<string>());
        Assert.Equal(expected == "observed", result["waived"] is not null);
    }

    [Fact]
    public async Task A_worker_without_observed_reads_refuses_observed_and_runs_auto_verified()
    {
        await using var bridge = await Ready(SafetyMode.Auto, observed: false);
        await using var client = await bridge.ConnectAsync();
        var (refused, _) = await client.CallAsync("sw_run_snippet", Read(AssemblyTarget, "observed"));
        Assert.Equal((SafetyRules.PlumbingWorkerCapability, "plumbing"),
            (refused["error"]!["ruleId"]!.GetValue<string>(), refused["error"]!["reason"]!.GetValue<string>()));
        var auto = await Final(client, await client.CallAsync("sw_run_snippet", Read(AssemblyTarget, null)));
        Assert.Equal("verified", auto["verification"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(SafetyMode.Guarded, SafetyRefusals.ObservedReadGuarded)]
    [InlineData(SafetyMode.Ask, SafetyRefusals.ObservedReadAsk)]
    [InlineData(SafetyMode.Auto, SafetyRefusals.ObservedReadAuto)]
    public async Task A_verified_read_refused_by_a_rule_the_observed_read_covers_is_overridable(SafetyMode mode, string nextStep)
    {
        // guarded_unchanged: the verified read refuses exactly as before, now naming its rule and the observed read as the way on.
        await using var bridge = await Ready(mode);
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet",
            Read(PartTarget, "verified", "refuse:" + SafetyRules.ProofReadEmbeddedOwnership)));
        var error = result["error"]!;
        Assert.Equal("preflight_failed", error["code"]!.GetValue<string>());
        Assert.Equal((SafetyRules.ProofReadEmbeddedOwnership, "proof"), (error["ruleId"]!.GetValue<string>(), error["ruleClass"]!.GetValue<string>()));
        Assert.True(error["overridable"]!.GetValue<bool>());
        Assert.Equal(nextStep, error["nextStep"]!.GetValue<string>());
        // Nothing was verified, so the result must not say it was.
        Assert.Null(result["verification"]);
    }

    // SPEC/11 §6.1 item 8: the worker refuses a verified read that names the active document; the fake stands in for that refusal.
    [Theory]
    [InlineData(SafetyMode.Guarded, "verified", SafetyRefusals.ObservedReadGuarded)]
    [InlineData(SafetyMode.Ask, null, SafetyRefusals.ObservedReadAsk)]
    [InlineData(SafetyMode.Auto, "verified", SafetyRefusals.ObservedReadAuto)]
    public async Task A_verified_read_refused_for_naming_the_active_document_says_to_declare_it(SafetyMode mode, string? verification, string step)
    {
        await using var bridge = await Ready(mode);
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet",
            Read(PartTarget, verification, "refuse:" + SafetyRules.ProofReadUncheckedDocument)));
        var error = result["error"]!;
        Assert.Equal((SafetyRules.ProofReadUncheckedDocument, "proof"), (error["ruleId"]!.GetValue<string>(), error["ruleClass"]!.GetValue<string>()));
        Assert.True(error["overridable"]!.GetValue<bool>());
        Assert.Equal(SafetyRefusals.UncheckedDocumentFirst + step, error["nextStep"]!.GetValue<string>());
        Assert.False(result["ok"]!.GetValue<bool>());
        Assert.Null(result["verification"]);
    }

    [Fact]
    public async Task A_read_announced_as_observed_is_never_labelled_verified()
    {
        await using var bridge = await Ready(SafetyMode.Auto);
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", Read(AssemblyTarget, "observed", "nowaiver")));
        Assert.True(result["ok"]!.GetValue<bool>(), result.ToJsonString());
        Assert.Equal("observed", result["verification"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("lose")]
    [InlineData("die")]
    public async Task A_failed_observed_read_without_a_waiver_is_still_labelled_observed(string code)
    {
        await using var bridge = await Ready(SafetyMode.Auto);
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", Read(AssemblyTarget, "observed", code)));
        Assert.False(result["ok"]!.GetValue<bool>(), result.ToJsonString());
        Assert.Equal("observed", result["verification"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("sw_query")]
    [InlineData("sw_run_script")]
    [InlineData(null)]
    public void A_read_rule_refused_by_another_tool_names_the_observed_read_instead_of_being_overridable(string? tool)
    {
        // 'overridable' means Ask or Auto would let this same request through; only a read-only sw_run_snippet can run observed.
        var refusal = SafetyRefusals.WithRule(SwAgent.Bridge.Tools.ToolResult.Failure(SwAgent.Core.Errors.ErrorCode.PreflightFailed, "refused"),
            SafetyRules.ProofReadEmbeddedOwnership);
        var error = SafetyRefusals.Annotate(refusal, SafetyMode.Auto, tool).ToJson()["error"]!;
        Assert.Equal((false, "no-relaxed-path"), (error["overridable"]!.GetValue<bool>(), error["reason"]!.GetValue<string>()));
        Assert.Equal(SafetyRefusals.ObservedReadRequest, error["relaxedVia"]!.GetValue<string>());
        var snippet = SafetyRefusals.Annotate(refusal, SafetyMode.Auto, "sw_run_snippet").ToJson()["error"]!;
        Assert.True(snippet["overridable"]!.GetValue<bool>());
        Assert.Null(snippet["relaxedVia"]);
    }

    [Fact]
    public async Task A_lightweight_refusal_points_to_the_component_api()
    {
        await using var bridge = await Ready(SafetyMode.Auto);
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", Read(PartTarget, "verified", "refuse:" + SafetyRules.ScopeReadLightweight)));
        var error = result["error"]!;
        Assert.Equal(SafetyRefusals.LightweightInPlace, error["nextStep"]!.GetValue<string>());
        // Reading the file would resolve the component in every mode: no relaxed path (SPEC/11 S0d).
        Assert.Equal((false, "no-relaxed-path"), (error["overridable"]!.GetValue<bool>(), error["reason"]!.GetValue<string>()));
    }

    [Fact]
    public async Task A_save_during_an_observed_read_withholds_the_value_on_the_floor()
    {
        await using var bridge = await Ready(SafetyMode.Auto);
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", Read(AssemblyTarget, "observed", "save")));
        var error = result["error"]!;
        Assert.Equal(("verify_failed", SafetyRules.FloorReadSaved, "floor"),
            (error["code"]!.GetValue<string>(), error["ruleId"]!.GetValue<string>(), error["reason"]!.GetValue<string>()));
        Assert.False(error["overridable"]!.GetValue<bool>());
        Assert.Null(result["value"]);
        Assert.Equal("observed", result["verification"]!.GetValue<string>());
        var history = await History(bridge);
        Assert.True(history.Withheld);
        Assert.Equal("verify_failed", history.Outcome);
    }

    [Fact]
    public async Task Verification_on_a_write_is_refused()
    {
        await using var bridge = await Ready(SafetyMode.Auto);
        await using var client = await bridge.ConnectAsync();
        var (result, _) = await client.CallAsync("sw_run_snippet", new
        {
            code = "ctx.SetResult(1);", purpose = "Edit.", effects = "edits-open-document", targets = LiveTarget,
            writeContract = "agent-v1", recoveryPolicy = "agent-managed", verification = "observed",
        });
        Assert.Equal("invalid_argument", result["error"]!["code"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("observed", AssemblyTarget, true)]
    [InlineData("verified", AssemblyTarget, false)]
    [InlineData("auto", PartTarget, false)]
    public async Task A_write_submitted_during_an_observed_read_waits_for_it(string verification, string target, bool admitted)
    {
        // The read outlasts the 1 s queue wait. Behind a verified read (an auto read the worker resolved to verified included) the
        // write's preflight still answers sw_busy, as it always has; behind an observed read it waits for the read (SPEC/11 §6.1 item 6).
        await using var bridge = await Ready(SafetyMode.Auto, extra: AgentWrite, queueWait: TimeSpan.FromSeconds(1));
        await using var reader = await bridge.ConnectAsync();
        await using var writer = await bridge.ConnectAsync();
        var (pending, _) = await reader.CallAsync("sw_run_snippet", Read(target, verification, "sleep:4000"));
        Assert.True(pending["pending"]!.GetValue<bool>(), pending.ToJsonString());
        Assert.Null(bridge.Host.Changes.SlotStatus); // the observed read holds no write slot

        var write = await writer.CallAsync("sw_run_snippet", new
        {
            code = "ctx.SetResult(Kit.Read.OpenDocuments());", purpose = "Edit while a read runs.", effects = "edits-open-document",
            targets = LiveTarget, writeContract = "agent-v1", recoveryPolicy = "agent-managed", requestKey = "during-read",
        });
        var written = await Final(writer, write);
        Assert.Equal(admitted, written["ok"]!.GetValue<bool>());
        if (!admitted)
            Assert.Equal("sw_busy", written["error"]!["code"]!.GetValue<string>());
        var read = await Final(reader, (pending, false));
        Assert.Equal(admitted ? "observed" : "verified", read["verification"]!.GetValue<string>());
    }

    // The history is written when the read's job finishes, just after its answer.
    private static async Task<ObservedReadRecord> History(BridgeUnderTest bridge)
    {
        ObservedReadRecord? record = null;
        await FakeWorkers.Until(() => (record = bridge.Host.ObservedReads.Recent(10).SingleOrDefault()) is not null,
            TimeSpan.FromSeconds(10), "the observed read history");
        return record!;
    }

    private static object Read(string target, string? verification, string code = "ctx.SetResult(6);") => verification is null
        ? new { code, purpose = "Count the components.", effects = "read-only", targets = new[] { target } }
        : new { code, purpose = "Count the components.", effects = "read-only", targets = new[] { target }, verification };

    private static async Task<BridgeUnderTest> Ready(SafetyMode mode, bool observed = true, string[]? extra = null, TimeSpan? queueWait = null)
    {
        string[] args = ["--fake-attached", "4242", .. observed ? ["--fake-observed-read"] : Array.Empty<string>(), .. extra ?? []];
        var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            WorkerArgs = args,
            InlineWindow = TimeSpan.FromMilliseconds(200),
            SessionGrace = TimeSpan.FromSeconds(1),
            SafetyModes = new FixedMode(mode),
            QueueWait = queueWait ?? TimeSpan.FromSeconds(5),
        });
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
                throw new TimeoutException("The call did not finish within 90 s.");
            (result, _) = await client.CallAsync("sw_change", new { id = result["id"]!.GetValue<string>(), waitSeconds = 10 });
        }
        return result;
    }

    private sealed class FixedMode(SafetyMode mode) : ISafetyModeSource
    {
        public SafetyMode Current => mode;
    }
}
