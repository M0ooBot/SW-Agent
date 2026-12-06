using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Safety;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Tools;
using SwAgent.Core.Safety;
using Xunit;
using static SwAgent.Bridge.Tests.SafetyRefusalTests;

namespace SwAgent.Bridge.Tests.Safety;

/// <summary>
/// SPEC/11 §8 and §12 S5 through the real bridge with fake workers and a fake tray: one override review per change listing every
/// waiver, Allow once runs it, a decline is final and releases the request key, an unanswered review expires, the act-time stop and
/// its resubmission ask once, the unrestricted snippet and the observed read ask too (the read in a ledger of its own), session
/// allowances answer later requests until revoked, and a stricter mode withdraws an open review.
/// </summary>
public sealed class AskModeTests
{
    private const string Rule = SafetyRules.ScopeStepEquations;
    private const string OtherRule = SafetyRules.ProofWriteDiskObservation;
    private static readonly string[] SavedTargets = [@"C:\Work\fixture.SLDPRT"];
    private static readonly string[] UnrestrictedTargets = [@"C:\Work\assembly.SLDASM"];
    private const string AssemblyTarget = @"C:\Work\top.SLDASM";

    [Fact]
    public async Task Ask_shows_one_review_listing_the_waiver_and_Allow_once_runs_the_change()
    {
        var reviews = new FakeReviews();
        await using var bridge = await Ready(AgentSetup("waive:" + Rule, SafetyMode.Ask) with { WriteApprovalPresenter = reviews });
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("ask-once")));

        Assert.True(result["ok"]!.GetValue<bool>(), result.ToJsonString());
        Assert.True(result["waived"]!.GetValue<bool>());
        var policy = result["policy"]!;
        Assert.Equal(("ask", ChangePolicy.ConsentUser), (policy["mode"]!.GetValue<string>(), policy["consent"]!.GetValue<string>()));
        var waiver = Assert.Single(policy["waivers"]!.AsArray())!;
        Assert.Equal((Rule, "preflight", ChangeWaiver.DecisionAsked),
            (waiver["ruleId"]!.GetValue<string>(), waiver["foundAt"]!.GetValue<string>(), waiver["decision"]!.GetValue<string>()));

        var review = Assert.Single(reviews.Reviews);
        Assert.Equal(OverrideReviewKind.Write, review.Kind);
        Assert.Equal(result["changeId"]!.GetValue<string>(), review.Id);
        var shown = Assert.Single(review.Waivers);
        Assert.Equal((Rule, SafetyRules.Find(Rule)!.Summary), (shown.RuleId, shown.Summary));
        Assert.Contains("fake worker continues", shown.Message, StringComparison.Ordinal);
        Assert.Equal("ctx.SetResult(Kit.Read.OpenDocuments());", review.Code);
        Assert.Contains("session s-", review.Owner, StringComparison.Ordinal);
        Assert.NotEmpty(review.Caller);
        Assert.Contains("Checked copy", review.RecoveryLevel, StringComparison.Ordinal);
        // The answer binds to the plan hash, which covers the preflight waivers (SPEC/11 §8.2 item 2).
        var record = bridge.Host.Changes.Find(review.Id)!;
        Assert.Equal(record.Approval!.Value.GetProperty("planHash").GetString(), review.Hash);
        Assert.Contains(record.Stages, step => step.Stage == ChangeStage.Confirming);
        // A live edit needs no write confirmation of its own, so there is no second window.
        Assert.Null(review.Write);
        Assert.Empty(reviews.Approvals);
    }

    [Fact]
    public async Task A_decline_is_final_and_a_new_request_with_the_same_key_asks_again()
    {
        var reviews = new FakeReviews { Answer = OverrideAnswer.Declined };
        await using var bridge = await Ready(AgentSetup("waive:" + Rule, SafetyMode.Ask) with { WriteApprovalPresenter = reviews });
        await using var client = await bridge.ConnectAsync();
        var declined = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("declined-key")));

        Assert.Equal("not_confirmed", Code(declined));
        Assert.True(declined["declined"]!.GetValue<bool>());
        Assert.False(declined["actDispatched"]!.GetValue<bool>());
        var error = declined["error"]!;
        Assert.Equal((Rule, false, SafetyRefusalReasons.Declined), (error["ruleId"]!.GetValue<string>(), error["overridable"]!.GetValue<bool>(),
            error["reason"]!.GetValue<string>()));
        Assert.Equal(SafetyRefusals.DeclinedNextStep, error["nextStep"]!.GetValue<string>());
        Assert.Equal(Rule, Assert.Single(declined[SafetyRefusals.WaiversField]!.AsArray())!["ruleId"]!.GetValue<string>());
        var record = bridge.Host.Changes.Find(declined["changeId"]!.GetValue<string>())!;
        Assert.Equal("not_confirmed", record.Outcome);
        Assert.Empty(record.Policy!.Waivers);
        Assert.False(record.HoldsRequestKey);

        // SPEC/11 §5.3: the decline released the key, so the same key is a new change, and Ask asks again.
        reviews.Answer = OverrideAnswer.AllowOnce;
        var again = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("declined-key")));
        Assert.True(again["ok"]!.GetValue<bool>(), again.ToJsonString());
        Assert.NotEqual(declined["changeId"]!.GetValue<string>(), again["changeId"]!.GetValue<string>());
        Assert.Equal(2, reviews.Reviews.Count);
    }

    [Fact]
    public async Task An_unanswered_review_expires_not_confirmed()
    {
        var reviews = new FakeReviews { Hold = true };
        await using var bridge = await Ready(AgentSetup("waive:" + Rule, SafetyMode.Ask) with
        {
            WriteApprovalPresenter = reviews,
            WriteApprovalTimeout = TimeSpan.FromMilliseconds(500),
        });
        await using var client = await bridge.ConnectAsync();
        var expired = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("expires")));

        Assert.Equal("not_confirmed", Code(expired));
        Assert.True(expired["expired"]!.GetValue<bool>());
        var error = expired["error"]!;
        Assert.Equal((Rule, true), (error["ruleId"]!.GetValue<string>(), error["overridable"]!.GetValue<bool>()));
        Assert.Contains("10 minutes", error["nextStep"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.True(reviews.LastCancellation.IsCancellationRequested);
    }

    [Fact]
    public async Task A_write_that_also_needs_confirmation_shows_one_window_with_its_write_review()
    {
        var reviews = new FakeReviews();
        var setup = AgentSetup("closed-waive:" + Rule, SafetyMode.Ask);
        await using var bridge = await Ready(setup with
        {
            WorkerArgs = [.. setup.WorkerArgs, "--fake-step-restore", "--fake-step-recover", "restored"],
            WriteApprovalPresenter = reviews,
        });
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", ClosedEditRequest("closed-review")));

        Assert.True(result["ok"]!.GetValue<bool>(), result.ToJsonString());
        var review = Assert.Single(reviews.Reviews);
        Assert.NotNull(review.Write);
        Assert.Equal(review.Hash, review.Write!.PlanSha256);
        Assert.Contains(review.Targets, line => line.EndsWith(SavedTargets[0], StringComparison.OrdinalIgnoreCase));
        Assert.Contains("Verified backup", review.RecoveryLevel, StringComparison.Ordinal);
        // One window per change: the write confirmation is not shown separately.
        Assert.Empty(reviews.Approvals);
        Assert.Equal(ChangePolicy.ConsentUser, result["policy"]!["consent"]!.GetValue<string>());
    }

    [Fact]
    public async Task An_act_time_stop_resubmitted_with_priorChangeId_asks_once_with_the_carried_waiver()
    {
        var reviews = new FakeReviews();
        await using var bridge = await Ready(AgentSetup("ok", SafetyMode.Ask) with { WriteApprovalPresenter = reviews });
        await using var client = await bridge.ConnectAsync();
        var stopped = await Final(client, await client.CallAsync("sw_run_snippet", AgentEditMeetingAtAct("act-stop", OtherRule)));
        Assert.Equal(WriteAdmission.WaiverFoundAtAct, stopped["reason"]!.GetValue<string>());
        Assert.Empty(reviews.Reviews); // the stop itself asks nothing
        var stoppedId = stopped["changeId"]!.GetValue<string>();

        var resubmitted = await Final(client, await client.CallAsync("sw_run_snippet", AgentEditMeetingAtAct("act-stop-2", OtherRule, stoppedId)));
        Assert.True(resubmitted["ok"]!.GetValue<bool>(), resubmitted.ToJsonString());
        var review = Assert.Single(reviews.Reviews);
        Assert.Equal((OtherRule, stoppedId), (Assert.Single(review.Waivers).RuleId, review.Waivers[0].CarriedFrom));
        var waiver = Assert.Single(resubmitted["policy"]!["waivers"]!.AsArray())!;
        Assert.Equal((OtherRule, "act", ChangeWaiver.DecisionAsked, stoppedId), (waiver["ruleId"]!.GetValue<string>(),
            waiver["foundAt"]!.GetValue<string>(), waiver["decision"]!.GetValue<string>(), waiver["carriedFrom"]!.GetValue<string>()));
    }

    [Fact]
    public async Task A_session_allowance_lets_the_next_change_through_without_a_window_and_Revoke_ends_it()
    {
        var reviews = new FakeReviews { Answer = OverrideAnswer.AllowForSession };
        await using var bridge = await Ready(AgentSetup("waive:" + Rule, SafetyMode.Ask) with { WriteApprovalPresenter = reviews });
        await using var client = await bridge.ConnectAsync();
        await using var other = await bridge.ConnectAsync();
        var first = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("allow-1")));
        Assert.True(first["ok"]!.GetValue<bool>(), first.ToJsonString());

        var (status, _) = await client.CallAsync("sw_status");
        var allowance = Assert.Single(status["safetyMode"]!["allowances"]!.AsArray())!;
        Assert.Equal([Rule], allowance["ruleIds"]!.AsArray().Select(rule => rule!.GetValue<string>()));
        Assert.Equal(first["changeId"]!.GetValue<string>(), allowance["grantedFor"]!.GetValue<string>());
        var (otherStatus, _) = await other.CallAsync("sw_status");
        Assert.Empty(otherStatus["safetyMode"]!["allowances"]!.AsArray()); // one session's allowance only

        reviews.Answer = OverrideAnswer.Declined;
        var second = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("allow-2")));
        Assert.True(second["ok"]!.GetValue<bool>(), second.ToJsonString());
        Assert.Single(reviews.Reviews);
        Assert.Equal(ChangePolicy.ConsentAllowance, second["policy"]!["consent"]!.GetValue<string>());
        Assert.Equal(ChangeWaiver.DecisionAllowance, Assert.Single(second["policy"]!["waivers"]!.AsArray())!["decision"]!.GetValue<string>());

        // Another session is asked.
        var fromOther = await Final(other, await other.CallAsync("sw_run_snippet", AgentEdit("allow-other")));
        Assert.Equal("not_confirmed", Code(fromOther));
        Assert.Equal(2, reviews.Reviews.Count);

        // Revoke in the tray ends it; the next change asks again.
        Assert.True(bridge.Host.Allowances.Revoke(allowance["id"]!.GetValue<string>()));
        var third = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("allow-3")));
        Assert.Equal("not_confirmed", Code(third));
        Assert.Equal(3, reviews.Reviews.Count);
    }

    [Fact]
    public async Task Switching_to_Guarded_while_a_review_is_open_withdraws_it_and_a_mode_change_ends_allowances()
    {
        var reviews = new FakeReviews { Answer = OverrideAnswer.AllowForSession };
        // The tray-held setting, not a fixed source: its Tightened event withdraws the review.
        await using var bridge = await Ready(AgentSetup("waive:" + Rule, SafetyMode.Ask) with { WriteApprovalPresenter = reviews, SafetyModes = null });
        Assert.Null(bridge.Host.SetSafetyMode(SafetyMode.Ask));
        await using var client = await bridge.ConnectAsync();
        var allowed = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("tighten-allow")));
        Assert.True(allowed["ok"]!.GetValue<bool>(), allowed.ToJsonString());
        Assert.Single(bridge.Host.Allowances.Current());

        // Any mode change ends the allowances (SPEC/11 §8.3).
        Assert.Null(bridge.Host.SetSafetyMode(SafetyMode.Auto, confirmAuto: true));
        Assert.Empty(bridge.Host.Allowances.Current());
        Assert.Null(bridge.Host.SetSafetyMode(SafetyMode.Ask));

        reviews.Hold = true;
        var (pending, _) = await client.CallAsync("sw_run_snippet", AgentEdit("tighten-open"));
        await reviews.OpenedAsync();
        Assert.Null(bridge.Host.SetSafetyMode(SafetyMode.Guarded));
        var withdrawn = await Final(client, (pending, false));
        Assert.Equal("not_confirmed", Code(withdrawn));
        Assert.True(withdrawn["withdrawn"]!.GetValue<bool>());
        // The user's own decision, like a decline: no other mode is suggested to get past it.
        Assert.Equal((false, SafetyRefusalReasons.Withdrawn), (withdrawn["error"]!["overridable"]!.GetValue<bool>(), withdrawn["error"]!["reason"]!.GetValue<string>()));
        Assert.Equal(WriteAdmission.WithdrawnNextStep, withdrawn["error"]!["nextStep"]!.GetValue<string>());
        Assert.True(reviews.LastCancellation.IsCancellationRequested);
        Assert.False(bridge.Host.Changes.Find(withdrawn["changeId"]!.GetValue<string>())!.HoldsRequestKey);
    }

    [Fact]
    public async Task Allow_clicked_after_the_switch_to_a_stricter_mode_is_withdrawn_and_grants_nothing()
    {
        // I1: the click races the switch; the answer arrives after the mode became stricter.
        var reviews = new FakeReviews { Answer = OverrideAnswer.AllowForSession };
        await using var bridge = await Ready(AgentSetup("waive:" + Rule, SafetyMode.Ask) with { WriteApprovalPresenter = reviews, SafetyModes = null });
        Assert.Null(bridge.Host.SetSafetyMode(SafetyMode.Ask));
        reviews.BeforeAnswer = _ => Assert.Null(bridge.Host.SetSafetyMode(SafetyMode.Guarded));
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("race")));

        Assert.True(result["withdrawn"]!.GetValue<bool>(), result.ToJsonString());
        Assert.Empty(bridge.Host.Allowances.Current());
        var record = bridge.Host.Changes.Find(result["changeId"]!.GetValue<string>())!;
        Assert.DoesNotContain(record.Stages, step => step.Stage == ChangeStage.Acting);
        Assert.Empty(record.Policy!.Waivers);
    }

    [Fact]
    public async Task A_session_allowance_still_shows_the_tray_confirmation_for_a_write_that_needs_one()
    {
        var reviews = new FakeReviews { Answer = OverrideAnswer.AllowForSession };
        await using var bridge = await Ready(ClosedSetup(reviews));
        await using var client = await bridge.ConnectAsync();
        Assert.True((await Final(client, await client.CallAsync("sw_run_snippet", ClosedEditRequest("closed-allow-1"))))["ok"]!.GetValue<bool>());
        Assert.Empty(reviews.Approvals); // the first change asked once, in the override review with its write review inside

        var second = await Final(client, await client.CallAsync("sw_run_snippet", ClosedEditRequest("closed-allow-2")));
        Assert.True(second["ok"]!.GetValue<bool>(), second.ToJsonString());
        Assert.Single(reviews.Reviews); // the allowance answered the waiver
        var confirmation = Assert.Single(reviews.Approvals); // today's confirmation still asked
        Assert.Contains("session allowance", confirmation.Purpose, StringComparison.Ordinal);
        Assert.Equal(ChangePolicy.ConsentUser, second["policy"]!["consent"]!.GetValue<string>());
        Assert.Equal(ChangeWaiver.DecisionAllowance, Assert.Single(second["policy"]!["waivers"]!.AsArray())!["decision"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_stricter_mode_during_the_confirmation_of_an_allowed_change_withdraws_it_and_records_no_waiver()
    {
        // I3: the confirmation an allowance leaves follows the same withdrawal; the allowance is checked again after it.
        var reviews = new FakeReviews { Answer = OverrideAnswer.AllowForSession };
        await using var bridge = await Ready(ClosedSetup(reviews) with { SafetyModes = null });
        Assert.Null(bridge.Host.SetSafetyMode(SafetyMode.Ask));
        await using var client = await bridge.ConnectAsync();
        Assert.True((await Final(client, await client.CallAsync("sw_run_snippet", ClosedEditRequest("closed-race-1"))))["ok"]!.GetValue<bool>());
        reviews.BeforeConfirm = _ => Assert.Null(bridge.Host.SetSafetyMode(SafetyMode.Guarded));

        var result = await Final(client, await client.CallAsync("sw_run_snippet", ClosedEditRequest("closed-race-2")));
        Assert.True(result["withdrawn"]!.GetValue<bool>(), result.ToJsonString());
        Assert.Single(reviews.Approvals);
        var record = bridge.Host.Changes.Find(result["changeId"]!.GetValue<string>())!;
        Assert.Empty(record.Policy!.Waivers);
        Assert.DoesNotContain(record.Stages, step => step.Stage == ChangeStage.Acting);
    }

    [Fact]
    public async Task An_allowance_for_one_rule_leaves_a_change_that_raises_another_to_a_window_listing_both()
    {
        var reviews = new FakeReviews { Answer = OverrideAnswer.AllowForSession };
        await using var bridge = await Ready(AgentSetup("waive:" + Rule, SafetyMode.Ask) with { WriteApprovalPresenter = reviews });
        await using var client = await bridge.ConnectAsync();
        Assert.True((await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("partial-allow"))))["ok"]!.GetValue<bool>());
        reviews.Answer = OverrideAnswer.AllowOnce;

        // The allowance covers Rule, so the act runs and stops on OtherRule; the resubmission raises both.
        var stopped = await Final(client, await client.CallAsync("sw_run_snippet", AgentEditMeetingAtAct("partial-act", OtherRule)));
        Assert.Equal(WriteAdmission.WaiverFoundAtAct, stopped["reason"]!.GetValue<string>());
        Assert.Single(reviews.Reviews);
        var result = await Final(client, await client.CallAsync("sw_run_snippet",
            AgentEditMeetingAtAct("partial-act-2", OtherRule, stopped["changeId"]!.GetValue<string>())));
        Assert.True(result["ok"]!.GetValue<bool>(), result.ToJsonString());
        Assert.Equal(2, reviews.Reviews.Count);
        Assert.Equal(new[] { OtherRule, Rule }.Order(StringComparer.Ordinal), reviews.Reviews[1].Waivers.Select(waiver => waiver.RuleId).Order(StringComparer.Ordinal));
        Assert.All(result["policy"]!["waivers"]!.AsArray(), waiver => Assert.Equal(ChangeWaiver.DecisionAsked, waiver!["decision"]!.GetValue<string>()));
    }

    [Fact]
    public async Task An_observed_read_waiting_for_the_user_is_withdrawn_by_a_stricter_mode()
    {
        var reviews = new FakeReviews { Hold = true };
        await using var bridge = await Ready(ReadSetup(reviews) with { SafetyModes = null });
        Assert.Null(bridge.Host.SetSafetyMode(SafetyMode.Ask));
        await using var client = await bridge.ConnectAsync();
        var (pending, _) = await client.CallAsync("sw_run_snippet", ObservedRead());
        await reviews.OpenedAsync();
        Assert.Null(bridge.Host.SetSafetyMode(SafetyMode.Guarded));

        var ended = await Final(client, (pending, false));
        Assert.True(ended["withdrawn"]!.GetValue<bool>(), ended.ToJsonString());
        Assert.Equal((false, SafetyRefusalReasons.Withdrawn), (ended["error"]!["overridable"]!.GetValue<bool>(), ended["error"]!["reason"]!.GetValue<string>()));
        // M3: the read that never ran is in the history with its outcome.
        await FakeWorkers.Until(() => bridge.Host.ObservedReads.Recent(10).Count == 1, TimeSpan.FromSeconds(10), "the observed read history");
        Assert.Equal(("withdrawn", "ask"), (bridge.Host.ObservedReads.Recent(10)[0].Outcome, bridge.Host.ObservedReads.Recent(10)[0].Mode));
    }

    [Fact]
    public async Task A_session_that_ends_loses_its_allowances()
    {
        var reviews = new FakeReviews { Answer = OverrideAnswer.AllowForSession };
        await using var bridge = await Ready(AgentSetup("waive:" + Rule, SafetyMode.Ask) with { WriteApprovalPresenter = reviews });
        await using (var client = await bridge.ConnectAsync())
        {
            var allowed = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("session-end")));
            Assert.True(allowed["ok"]!.GetValue<bool>(), allowed.ToJsonString());
            Assert.Single(bridge.Host.Allowances.Current());
        }
        await FakeWorkers.Until(() => bridge.Host.Allowances.Current().Count == 0, TimeSpan.FromSeconds(15), "the ended session's allowance to go");
    }

    [Fact]
    public async Task Ask_without_a_tray_refuses_and_says_why()
    {
        await using var bridge = await Ready(AgentSetup("waive:" + Rule, SafetyMode.Ask));
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("no-tray")));
        Assert.Equal("preflight_failed", Code(result));
        Assert.Contains("no tray is available", result["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(Rule, result["error"]!["ruleId"]!.GetValue<string>());
        Assert.False(result["actDispatched"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Ask_runs_an_unrestricted_snippet_after_one_review_showing_its_code_purpose_and_targets()
    {
        var reviews = new FakeReviews();
        await using var bridge = await Ready(UnrestrictedSetup(reviews));
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", Unrestricted("unrestricted-ask")));

        Assert.True(result["ok"]!.GetValue<bool>(), result.ToJsonString());
        var review = Assert.Single(reviews.Reviews);
        Assert.Equal(OverrideReviewKind.Unrestricted, review.Kind);
        Assert.Equal(("ctx.SetResult(42);", "Add a sketch dimension in Ask."), (review.Code, review.Purpose));
        Assert.Equal(["Target · " + UnrestrictedTargets[0]], review.Targets);
        Assert.Equal(SafetyRules.ModeUnrestricted, Assert.Single(review.Waivers).RuleId);
        Assert.True(review.AllowsUnrestricted);
        var policy = result["policy"]!;
        Assert.Equal(("ask", ChangePolicy.ConsentUser), (policy["mode"]!.GetValue<string>(), policy["consent"]!.GetValue<string>()));
        var waiver = Assert.Single(policy["waivers"]!.AsArray())!;
        Assert.Equal((SafetyRules.ModeUnrestricted, ChangeWaiver.DecisionAsked), (waiver["ruleId"]!.GetValue<string>(), waiver["decision"]!.GetValue<string>()));
    }

    [Fact]
    public async Task A_declined_unrestricted_snippet_runs_nothing_and_an_allowance_runs_the_next_without_a_window()
    {
        var reviews = new FakeReviews { Answer = OverrideAnswer.Declined };
        await using var bridge = await Ready(UnrestrictedSetup(reviews));
        await using var client = await bridge.ConnectAsync();
        var declined = await Final(client, await client.CallAsync("sw_run_snippet", Unrestricted("unrestricted-declined")));
        Assert.Equal("not_confirmed", Code(declined));
        Assert.Equal((SafetyRules.ModeUnrestricted, SafetyRefusalReasons.Declined),
            (declined["error"]!["ruleId"]!.GetValue<string>(), declined["error"]!["reason"]!.GetValue<string>()));
        Assert.DoesNotContain(bridge.Host.Changes.Find(declined["changeId"]!.GetValue<string>())!.Stages, step => step.Stage == ChangeStage.Acting);

        reviews.Answer = OverrideAnswer.AllowForSession;
        Assert.True((await Final(client, await client.CallAsync("sw_run_snippet", Unrestricted("unrestricted-allow"))))["ok"]!.GetValue<bool>());
        var next = await Final(client, await client.CallAsync("sw_run_snippet", Unrestricted("unrestricted-next")));
        Assert.True(next["ok"]!.GetValue<bool>(), next.ToJsonString());
        Assert.Equal(2, reviews.Reviews.Count);
        Assert.Equal(ChangePolicy.ConsentAllowance, next["policy"]!["consent"]!.GetValue<string>());
    }

    [Fact]
    public async Task Ask_asks_before_an_observed_read_in_a_ledger_that_holds_no_write_slot()
    {
        var reviews = new FakeReviews { Hold = true };
        await using var bridge = await Ready(ReadSetup(reviews, ["--fake-agent-write", "ok"]));
        await using var reader = await bridge.ConnectAsync();
        await using var writer = await bridge.ConnectAsync();
        var (pending, _) = await reader.CallAsync("sw_run_snippet", ObservedRead());
        Assert.True(pending["pending"]!.GetValue<bool>(), pending.ToJsonString());
        var id = pending["id"]!.GetValue<string>();
        Assert.True(ReadReviews.IsId(id), id);
        Assert.Equal("confirming", pending["stage"]!.GetValue<string>());
        await reviews.OpenedAsync();
        Assert.Null(bridge.Host.Changes.SlotStatus);
        Assert.Empty(bridge.Host.Changes.Recent(10));

        // A write submitted while the read waits for the user is not blocked by it (SPEC/11 §6.1 item 7).
        var written = await Final(writer, await writer.CallAsync("sw_run_snippet", AgentEdit("during-read-question")));
        Assert.True(written["ok"]!.GetValue<bool>(), written.ToJsonString());

        // Another session cannot poll it.
        var (foreign, _) = await writer.CallAsync("sw_change", new { id, waitSeconds = 0 });
        Assert.Equal("not_owner", Code(foreign));

        reviews.Release(OverrideAnswer.AllowOnce);
        var read = await Final(reader, (pending, false));
        Assert.True(read["ok"]!.GetValue<bool>(), read.ToJsonString());
        Assert.Equal(("observed", id), (read["verification"]!.GetValue<string>(), read["readId"]!.GetValue<string>()));
        var waiver = Assert.Single(read["waivers"]!.AsArray())!;
        Assert.Equal((SafetyRules.ModeObservedRead, ChangeWaiver.DecisionAsked), (waiver["ruleId"]!.GetValue<string>(), waiver["decision"]!.GetValue<string>()));
        var review = Assert.Single(reviews.Reviews);
        Assert.Equal((OverrideReviewKind.ObservedRead, id, OverrideReview.CodeHash("ctx.SetResult(6);")), (review.Kind, review.Id, review.Hash));
        await FakeWorkers.Until(() => bridge.Host.ObservedReads.Recent(10).Count == 1, TimeSpan.FromSeconds(10), "the observed read history");
        Assert.Equal("ask", bridge.Host.ObservedReads.Recent(10)[0].Mode);
    }

    [Fact]
    public async Task A_declined_observed_read_ends_not_confirmed_and_an_allowance_runs_the_next_at_once()
    {
        var reviews = new FakeReviews { Answer = OverrideAnswer.Declined };
        await using var bridge = await Ready(ReadSetup(reviews));
        await using var client = await bridge.ConnectAsync();
        var declined = await Final(client, await client.CallAsync("sw_run_snippet", ObservedRead()));
        Assert.Equal("not_confirmed", Code(declined));
        Assert.True(declined["declined"]!.GetValue<bool>());
        Assert.Equal((SafetyRules.ModeObservedRead, SafetyRefusalReasons.Declined),
            (declined["error"]!["ruleId"]!.GetValue<string>(), declined["error"]!["reason"]!.GetValue<string>()));

        reviews.Answer = OverrideAnswer.AllowForSession;
        Assert.True((await Final(client, await client.CallAsync("sw_run_snippet", ObservedRead())))["ok"]!.GetValue<bool>());
        var next = await Final(client, await client.CallAsync("sw_run_snippet", ObservedRead()));
        Assert.True(next["ok"]!.GetValue<bool>(), next.ToJsonString());
        Assert.Equal(2, reviews.Reviews.Count);
        Assert.Equal(ChangeWaiver.DecisionAllowance, Assert.Single(next["waivers"]!.AsArray())!["decision"]!.GetValue<string>());
    }

    [Fact]
    public async Task An_observed_read_waiting_for_the_user_can_be_cancelled()
    {
        var reviews = new FakeReviews { Hold = true };
        await using var bridge = await Ready(ReadSetup(reviews));
        await using var client = await bridge.ConnectAsync();
        var (pending, _) = await client.CallAsync("sw_run_snippet", ObservedRead());
        var id = pending["id"]!.GetValue<string>();
        await reviews.OpenedAsync();
        var (cancelled, _) = await client.CallAsync("sw_cancel", new { id });
        Assert.True(cancelled["ok"]!.GetValue<bool>(), cancelled.ToJsonString());
        var ended = await Final(client, (pending, false));
        Assert.Equal("cancelled", Code(ended));
        Assert.True(reviews.LastCancellation.IsCancellationRequested);
    }

    [Fact]
    public async Task Ask_without_a_tray_refuses_an_observed_read()
    {
        await using var bridge = await Ready(ReadSetup(null));
        await using var client = await bridge.ConnectAsync();
        var (refused, _) = await client.CallAsync("sw_run_snippet", ObservedRead());
        Assert.Equal("preflight_failed", Code(refused));
        Assert.Equal(SafetyRules.ModeObservedRead, refused["error"]!["ruleId"]!.GetValue<string>());
        Assert.Contains("no tray", refused["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    private static BridgeSetup ClosedSetup(FakeReviews reviews)
    {
        var setup = AgentSetup("closed-waive:" + Rule, SafetyMode.Ask);
        return setup with
        {
            WorkerArgs = [.. setup.WorkerArgs, "--fake-step-restore", "--fake-step-recover", "restored"],
            WriteApprovalPresenter = reviews,
        };
    }

    private static object ClosedEditRequest(string key) => new
    {
        code = "ctx.SetResult(42);", purpose = "Edit an independent closed part.", effects = "modifies-models",
        targets = SavedTargets, writeContract = "agent-v1", recoveryPolicy = "agent-managed", requestKey = key,
    };

    private static BridgeSetup UnrestrictedSetup(FakeReviews reviews) => new()
    {
        WorkerArgs = ["--fake-attached", "4242", "--fake-unrestricted", "ok"],
        InlineWindow = TimeSpan.FromMilliseconds(200),
        SessionGrace = TimeSpan.FromSeconds(1),
        SafetyModes = new FixedMode(SafetyMode.Ask),
        WriteApprovalPresenter = reviews,
    };

    private static object Unrestricted(string key) => new
    {
        code = "ctx.SetResult(42);",
        purpose = "Add a sketch dimension in Ask.",
        effects = "unrestricted",
        targets = UnrestrictedTargets,
        requestKey = key,
    };

    private static BridgeSetup ReadSetup(FakeReviews? reviews, string[]? extra = null) => new()
    {
        WorkerArgs = ["--fake-attached", "4242", "--fake-observed-read", .. extra ?? []],
        InlineWindow = TimeSpan.FromMilliseconds(200),
        SessionGrace = TimeSpan.FromSeconds(1),
        SafetyModes = new FixedMode(SafetyMode.Ask),
        WriteApprovalPresenter = reviews,
    };

    private static object ObservedRead() => new
    {
        code = "ctx.SetResult(6);", purpose = "Count the components.", effects = "read-only", targets = new[] { AssemblyTarget },
        verification = "observed",
    };
}
