using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tools;
using SwAgent.Core.Safety;
using Xunit;
using static SwAgent.Bridge.Tests.SafetyRefusalTests;

namespace SwAgent.Bridge.Tests.Safety;

/// <summary>
/// SPEC/11 §2.3 and §5.2 item 2, through the real bridge with a fake worker: the frozen mode decides the waivable set the worker
/// gets; Guarded refuses a relaxable rule as before, with <c>overridable: true</c>; Auto records the worker's waiver on the change
/// and runs it; Ask, until its override review exists (S5), refuses with every waiver listed. An act-time rule is recorded in Auto
/// and stops the act before its first write in Ask, and a resubmission with <c>priorChangeId</c> carries it up front.
/// </summary>
public sealed class SafetyWaiverTests
{
    private const string Rule = SafetyRules.ScopeStepEquations;
    private const string ActRule = SafetyRules.ProofWriteDiskObservation;

    [Fact]
    public async Task Guarded_sends_no_waivable_set_and_the_relaxable_rule_refuses_as_overridable()
    {
        await using var bridge = await Ready(AgentSetup("waive:" + Rule, SafetyMode.Guarded));
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("guarded-waiver")));

        Assert.Equal("preflight_failed", Code(result));
        var error = result["error"]!;
        Assert.Equal((Rule, "scope"), (error["ruleId"]!.GetValue<string>(), error["ruleClass"]!.GetValue<string>()));
        Assert.True(error["overridable"]!.GetValue<bool>());
        Assert.Null(error["reason"]);
        // Ask refuses it too until the override review exists, so approval could not let it proceed.
        Assert.False(result["diagnostic"]!["approvalCouldProceed"]!.GetValue<bool>());
        var change = Assert.Single(bridge.Host.Changes.Recent(10));
        Assert.Empty(change.Policy!.Waivers);
        Assert.Null(result["waived"]);
    }

    [Fact]
    public async Task Auto_records_the_preflight_waiver_on_the_change_and_in_the_result()
    {
        await using var bridge = await Ready(AgentSetup("waive:" + Rule, SafetyMode.Auto));
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("auto-waiver")));

        Assert.True(result["ok"]!.GetValue<bool>(), result.ToJsonString());
        Assert.True(result["waived"]!.GetValue<bool>());
        var waiver = Assert.Single(result["policy"]!["waivers"]!.AsArray())!;
        Assert.Equal((Rule, "scope", "preflight", ChangeWaiver.DecisionAuto),
            (waiver["ruleId"]!.GetValue<string>(), waiver["class"]!.GetValue<string>(), waiver["foundAt"]!.GetValue<string>(),
                waiver["decision"]!.GetValue<string>()));
        Assert.Equal(["doc:Fixture"], waiver["targets"]!.AsArray().Select(target => target!.GetValue<string>()));
        var change = Assert.Single(bridge.Host.Changes.Recent(10));
        Assert.Equal("auto", change.Policy!.Mode);
        Assert.Equal(Rule, Assert.Single(change.Policy.Waivers).RuleId);
    }

    [Fact]
    public async Task Ask_refuses_a_waiver_candidate_until_the_override_review_exists()
    {
        await using var bridge = await Ready(AgentSetup("waive:" + Rule, SafetyMode.Ask));
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("ask-waiver")));

        Assert.Equal("preflight_failed", Code(result));
        Assert.False(result["actDispatched"]!.GetValue<bool>());
        var error = result["error"]!;
        Assert.Equal(Rule, error["ruleId"]!.GetValue<string>());
        Assert.True(error["overridable"]!.GetValue<bool>());
        Assert.Equal(WriteAdmission.AskReviewLater, error["nextStep"]!.GetValue<string>());
        var candidate = Assert.Single(result[SafetyRefusals.WaiversField]!.AsArray())!;
        Assert.Equal((Rule, "scope"), (candidate["ruleId"]!.GetValue<string>(), candidate["ruleClass"]!.GetValue<string>()));
        Assert.Equal(SafetyRules.Find(Rule)!.Summary, candidate["summary"]!.GetValue<string>());
        // Nothing was waived: the change records no waiver.
        Assert.Empty(Assert.Single(bridge.Host.Changes.Recent(10)).Policy!.Waivers);
    }

    [Fact]
    public async Task A_refusal_without_a_relaxed_path_at_its_site_is_not_overridable()
    {
        await using var bridge = await Ready(AgentSetup("refuse-fixed:" + SafetyRules.ProofLiveTargetReferenced, SafetyMode.Auto));
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("fixed")));

        var error = result["error"]!;
        Assert.Equal(SafetyRules.ProofLiveTargetReferenced, error["ruleId"]!.GetValue<string>());
        Assert.False(error["overridable"]!.GetValue<bool>());
        Assert.Equal("no-relaxed-path", error["reason"]!.GetValue<string>());
        Assert.Null(error["noRelaxedPath"]);
        Assert.False(result["diagnostic"]!["approvalCouldProceed"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Auto_records_an_act_time_waiver_as_found_at_act()
    {
        await using var bridge = await Ready(AgentSetup("ok", SafetyMode.Auto));
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", AgentEditMeetingAtAct("auto-act", ActRule)));

        Assert.True(result["ok"]!.GetValue<bool>(), result.ToJsonString());
        Assert.True(result["waived"]!.GetValue<bool>());
        var waiver = Assert.Single(result["policy"]!["waivers"]!.AsArray())!;
        Assert.Equal((ActRule, "act", ChangeWaiver.DecisionAuto),
            (waiver["ruleId"]!.GetValue<string>(), waiver["foundAt"]!.GetValue<string>(), waiver["decision"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Ask_stops_an_act_time_rule_before_the_first_write_and_the_resubmission_carries_it_up_front()
    {
        await using var bridge = await Ready(AgentSetup("ok", SafetyMode.Ask));
        await using var client = await bridge.ConnectAsync();
        var stopped = await Final(client, await client.CallAsync("sw_run_snippet", AgentEditMeetingAtAct("ask-act", ActRule)));

        Assert.Equal("not_confirmed", Code(stopped));
        Assert.Equal(WriteAdmission.WaiverFoundAtAct, stopped["reason"]!.GetValue<string>());
        Assert.False(stopped["actDispatched"]!.GetValue<bool>());
        var error = stopped["error"]!;
        Assert.Equal(ActRule, error["ruleId"]!.GetValue<string>());
        Assert.True(error["overridable"]!.GetValue<bool>());
        Assert.Contains("priorChangeId", error["nextStep"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(ActRule, Assert.Single(stopped[SafetyRefusals.WaiversField]!.AsArray())!["ruleId"]!.GetValue<string>());
        var stoppedId = stopped["changeId"]!.GetValue<string>();
        var record = bridge.Host.Changes.Find(stoppedId)!;
        Assert.Equal("not_confirmed", record.Outcome);
        Assert.DoesNotContain(record.Stages, step => step.Stage == ChangeStage.Acting);
        Assert.Empty(record.Policy!.Waivers);

        // The resubmission's preflight carries the waiver into the plan, so Ask reviews it up front (and, until S5, refuses).
        var resubmitted = await Final(client, await client.CallAsync("sw_run_snippet", AgentEditMeetingAtAct("ask-act-2", ActRule, stoppedId)));
        Assert.Equal("preflight_failed", Code(resubmitted));
        Assert.Equal(WriteAdmission.AskReviewLater, resubmitted["error"]!["nextStep"]!.GetValue<string>());
        Assert.Equal(ActRule, Assert.Single(resubmitted[SafetyRefusals.WaiversField]!.AsArray())!["ruleId"]!.GetValue<string>());
        Assert.False(resubmitted["actDispatched"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_carried_waiver_lets_the_act_through_in_Auto_without_a_new_act_waiver()
    {
        var mode = new FixedMode(SafetyMode.Ask);
        await using var bridge = await Ready(AgentSetup("ok", SafetyMode.Ask) with { SafetyModes = mode });
        await using var client = await bridge.ConnectAsync();
        var stopped = await Final(client, await client.CallAsync("sw_run_snippet", AgentEditMeetingAtAct("carry", ActRule)));
        var stoppedId = stopped["changeId"]!.GetValue<string>();
        mode.Mode = SafetyMode.Auto;

        var result = await Final(client, await client.CallAsync("sw_run_snippet", AgentEditMeetingAtAct("carry-2", ActRule, stoppedId)));
        Assert.True(result["ok"]!.GetValue<bool>(), result.ToJsonString());
        var waiver = Assert.Single(result["policy"]!["waivers"]!.AsArray())!;
        Assert.Equal((ActRule, "preflight"), (waiver["ruleId"]!.GetValue<string>(), waiver["foundAt"]!.GetValue<string>()));
    }

    [Fact]
    public async Task A_prior_change_that_did_not_stop_on_a_waiver_is_not_carried()
    {
        await using var bridge = await Ready(AgentSetup("ok", SafetyMode.Auto));
        await using var client = await bridge.ConnectAsync();
        var done = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("plain")));
        var result = await Final(client, await client.CallAsync("sw_run_snippet",
            AgentEditMeetingAtAct("not-a-stop", ActRule, done["changeId"]!.GetValue<string>())));

        Assert.Equal("stale_change", Code(result));
        Assert.Contains(WriteAdmission.WaiverFoundAtAct, result["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
    }
}
