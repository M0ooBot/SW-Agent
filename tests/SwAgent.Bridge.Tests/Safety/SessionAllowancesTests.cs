using Microsoft.Extensions.Time.Testing;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Safety;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using Xunit;

namespace SwAgent.Bridge.Tests.Safety;

/// <summary>SPEC/11 §8.3 session allowances and the §8 review gate, without a bridge.</summary>
public sealed class SessionAllowancesTests
{
    private const string Session = "session-a";
    private const string Rule = SafetyRules.ScopeStepEquations;

    [Fact]
    public void An_allowance_covers_its_rules_for_its_session_only_and_never_floor_ask_or_approval()
    {
        var allowances = new SessionAllowances(new FakeTimeProvider(DateTimeOffset.UtcNow));
        var granted = allowances.Grant(Session, "Claude Code", [Rule, SafetyRules.FloorAskDiscardUnsaved, SafetyRules.ApprovalWriteConfirmation, "not.a-rule"], "c_1");
        Assert.NotNull(granted);
        Assert.Equal([Rule], granted!.RuleIds);
        Assert.NotNull(allowances.Covering(Session, [Rule]));
        Assert.Null(allowances.Covering("session-b", [Rule]));
        Assert.Null(allowances.Covering(Session, [Rule, SafetyRules.ProofPathReparse]));
        Assert.Null(allowances.Covering(Session, [SafetyRules.FloorAskDiscardUnsaved]));
        Assert.Null(allowances.Covering(Session, []));
        Assert.False(SessionAllowances.CanCover(SafetyRules.FloorAskDiscardUnsaved));
        Assert.False(SessionAllowances.CanCover(SafetyRules.ApprovalWriteConfirmation));
        Assert.False(SessionAllowances.CanCover(SafetyRules.FloorPrivateDataRoot));
        Assert.True(SessionAllowances.CanCover(SafetyRules.ModeUnrestricted));
        Assert.True(SessionAllowances.CanCover(SafetyRules.ModeObservedRead));
        Assert.Null(allowances.Grant(Session, "Claude Code", [SafetyRules.FloorAskDiscardUnsaved], "c_2"));
    }

    [Fact]
    public void Two_allowances_of_a_session_together_cover_a_change()
    {
        var allowances = new SessionAllowances(new FakeTimeProvider(DateTimeOffset.UtcNow));
        allowances.Grant(Session, "Codex", [Rule], "c_1");
        allowances.Grant(Session, "Codex", [SafetyRules.ProofPathReparse], "c_2");
        Assert.Equal(2, allowances.Covering(Session, [Rule, SafetyRules.ProofPathReparse])!.Count);
    }

    [Fact]
    public void An_allowance_ends_after_8_hours_on_revoke_with_its_session_and_on_a_mode_change()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var allowances = new SessionAllowances(clock);
        var changes = 0;
        allowances.Changed += () => changes++;
        var first = allowances.Grant(Session, "Codex", [Rule], "c_1")!;
        Assert.Equal(SessionAllowances.Lifetime, first.ExpiresAt - first.GrantedAt);
        clock.Advance(SessionAllowances.Lifetime - TimeSpan.FromSeconds(1));
        Assert.NotNull(allowances.Covering(Session, [Rule]));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(allowances.Covering(Session, [Rule]));
        Assert.Empty(allowances.Current());

        var second = allowances.Grant(Session, "Codex", [Rule], "c_2")!;
        Assert.True(allowances.Revoke(second.Id));
        Assert.False(allowances.Revoke(second.Id));
        allowances.Grant(Session, "Codex", [Rule], "c_3");
        allowances.Grant("session-b", "Codex", [Rule], "c_4");
        allowances.RevokeSession(Session);
        Assert.Equal(["session-b"], allowances.Current().Select(allowance => allowance.SessionId));
        allowances.RevokeAll();
        Assert.Empty(allowances.Current());
        Assert.Equal(7, changes); // four grants, three removals
        var row = SessionAllowancesJson(allowances);
        Assert.Empty(row);
    }

    [Fact]
    public async Task The_gate_withdraws_an_open_review_and_one_admitted_before_a_stricter_mode()
    {
        var reviews = new FakeReviews { Hold = true };
        var gate = new OverrideReviewGate(reviews, new SessionAllowances(TimeProvider.System), TimeProvider.System, new MemoryLog());
        var session = new AgentSession(Session, CallerInfo.Windows, "1.0");
        var admitted = gate.Tightenings;
        var asking = gate.AskAsync(Review(), session, admitted, CancellationToken.None);
        await reviews.OpenedAsync();
        gate.Tighten();
        Assert.Equal(OverrideOutcome.Withdrawn, (await asking).Outcome);
        // A review that starts after the mode became stricter, for a change admitted before, is withdrawn without a window.
        Assert.Equal(OverrideOutcome.Withdrawn, (await gate.AskAsync(Review(), session, admitted, CancellationToken.None)).Outcome);
        Assert.Single(reviews.Reviews);
    }

    [Fact]
    public async Task An_answer_given_after_a_stricter_mode_is_withdrawn_and_grants_no_allowance()
    {
        var reviews = new FakeReviews { Answer = OverrideAnswer.AllowForSession };
        var allowances = new SessionAllowances(TimeProvider.System);
        var gate = new OverrideReviewGate(reviews, allowances, TimeProvider.System, new MemoryLog());
        reviews.BeforeAnswer = _ => gate.Tighten();
        var (outcome, allowance) = await gate.AskAsync(Review(), new AgentSession(Session, CallerInfo.Windows, "1.0"), gate.Tightenings, CancellationToken.None);
        Assert.Equal(OverrideOutcome.Withdrawn, outcome);
        Assert.Null(allowance);
        Assert.Empty(allowances.Current());
    }

    [Fact]
    public async Task An_observed_read_whose_mode_was_read_before_a_stricter_mode_is_withdrawn_without_a_window()
    {
        var reviews = new FakeReviews();
        var gate = new OverrideReviewGate(reviews, new SessionAllowances(TimeProvider.System), TimeProvider.System, new MemoryLog());
        var reads = new ReadReviews(gate, TimeProvider.System, new MemoryLog());
        var admitted = gate.Tightenings;
        gate.Tighten();
        var read = reads.Start(new AgentSession(Session, CallerInfo.Windows, "1.0"), Review(SafetyRules.ModeObservedRead) with { Id = "r_01JD0000000000000000000009" },
            admitted, () => throw new InvalidOperationException("The withdrawn read must not run."))!;
        await read.Settled.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Null(read.Job);
        Assert.True(read.Ended!.ToJson()["withdrawn"]!.GetValue<bool>());
        Assert.Empty(reviews.Reviews);
    }

    [Fact]
    public async Task The_gate_expires_grants_on_allow_for_session_and_needs_a_tray()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var reviews = new FakeReviews { Hold = true };
        var allowances = new SessionAllowances(clock);
        var gate = new OverrideReviewGate(reviews, allowances, clock, new MemoryLog(), TimeSpan.FromMinutes(10));
        var session = new AgentSession(Session, CallerInfo.Windows, "1.0");
        var asking = gate.AskAsync(Review(), session, gate.Tightenings, CancellationToken.None);
        await reviews.OpenedAsync();
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(OverrideOutcome.Expired, (await asking).Outcome);

        reviews.Hold = false;
        reviews.Answer = OverrideAnswer.AllowForSession;
        var (outcome, allowance) = await gate.AskAsync(Review(), session, gate.Tightenings, CancellationToken.None);
        Assert.Equal(OverrideOutcome.AllowedForSession, outcome);
        Assert.Equal([Rule], allowance!.RuleIds);
        Assert.NotNull(gate.Covering(Session, [Rule]));

        var headless = new OverrideReviewGate(null, allowances, clock, new MemoryLog());
        Assert.False(headless.CanAsk);
        Assert.Equal(OverrideOutcome.Unavailable, (await headless.AskAsync(Review(), session, 0, CancellationToken.None)).Outcome);
    }

    [Fact]
    public void A_review_lists_the_rules_an_allowance_may_cover_and_warns_for_unrestricted_snippets()
    {
        var review = Review(SafetyRules.ModeUnrestricted);
        Assert.Equal([SafetyRules.ModeUnrestricted], review.AllowableRules);
        Assert.True(review.AllowsUnrestricted);
        Assert.False(Review().AllowsUnrestricted);
        Assert.Equal(Rule, Review().RuleList);
        Assert.Equal(64, OverrideReview.CodeHash("ctx.SetResult(1);").Length);
        Assert.True(ReadReviews.IsId("r_01JD0000000000000000000000"));
        Assert.False(ReadReviews.IsId("j_01JD0000000000000000000000"));
        Assert.False(ReadReviews.IsId("r_short"));
    }

    private static System.Text.Json.Nodes.JsonArray SessionAllowancesJson(SessionAllowances allowances) => allowances.Describe(Session);

    private static OverrideReview Review(string rule = Rule) => new("c_01JD0000000000000000000000", OverrideReviewKind.Write, "Codex · session s-1",
        "Windows", "Edit the fixture.", ["Target · doc:Fixture"],
        [OverrideWaiver.From(new SafetyWaiver(rule, ["doc:Fixture"], "The fixture meets the rule."))], "Checked copy.", "Full.", "ctx.SetResult(1);",
        null, new string('a', 64));
}
