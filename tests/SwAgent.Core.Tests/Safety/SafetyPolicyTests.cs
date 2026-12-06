using SwAgent.Core.Safety;
using Xunit;

namespace SwAgent.Core.Tests.Safety;

/// <summary>The SPEC/11 §1 mode policy: what each mode does with each class, and the refusal fields it implies.</summary>
public sealed class SafetyPolicyTests
{
    private static SafetyRule Rule(SafetyRuleClass @class, string? relaxedPath = null) =>
        new("test.rule", @class, "A test rule.", relaxedPath, RuleDiscovery.Preflight, []);

    public static TheoryData<SafetyRuleClass, string?, SafetyDecision, SafetyDecision, SafetyDecision> Decisions => new()
    {
        { SafetyRuleClass.Plumbing, null, SafetyDecision.Refuse, SafetyDecision.Refuse, SafetyDecision.Refuse },
        { SafetyRuleClass.Floor, null, SafetyDecision.Refuse, SafetyDecision.Refuse, SafetyDecision.Refuse },
        { SafetyRuleClass.FloorAsk, null, SafetyDecision.Ask, SafetyDecision.Ask, SafetyDecision.Ask },
        { SafetyRuleClass.Contract, null, SafetyDecision.Refuse, SafetyDecision.Refuse, SafetyDecision.Refuse },
        { SafetyRuleClass.Revision, null, SafetyDecision.Refuse, SafetyDecision.Refuse, SafetyDecision.Refuse },
        // Proof, scope and backup relax only where a relaxed path exists (SPEC/11 §1).
        { SafetyRuleClass.Proof, null, SafetyDecision.Refuse, SafetyDecision.Refuse, SafetyDecision.Refuse },
        { SafetyRuleClass.Scope, null, SafetyDecision.Refuse, SafetyDecision.Refuse, SafetyDecision.Refuse },
        { SafetyRuleClass.Backup, null, SafetyDecision.Refuse, SafetyDecision.Refuse, SafetyDecision.Refuse },
        { SafetyRuleClass.Proof, "§6.1", SafetyDecision.Refuse, SafetyDecision.Ask, SafetyDecision.Warn },
        { SafetyRuleClass.Scope, "§6.3", SafetyDecision.Refuse, SafetyDecision.Ask, SafetyDecision.Warn },
        { SafetyRuleClass.Backup, "§6.5", SafetyDecision.Refuse, SafetyDecision.Ask, SafetyDecision.Warn },
        // Approvals ask in Guarded and Ask; Auto skips them once the skip path (§6.2) exists.
        { SafetyRuleClass.Approval, null, SafetyDecision.Ask, SafetyDecision.Ask, SafetyDecision.Ask },
        { SafetyRuleClass.Approval, "§6.2", SafetyDecision.Ask, SafetyDecision.Ask, SafetyDecision.Skip },
    };

    [Theory]
    [MemberData(nameof(Decisions))]
    public void Each_mode_decides_each_class(SafetyRuleClass @class, string? relaxedPath, SafetyDecision guarded, SafetyDecision ask, SafetyDecision auto)
    {
        var rule = Rule(@class, relaxedPath);
        Assert.Equal(guarded, SafetyPolicy.Decide(rule, SafetyMode.Guarded));
        Assert.Equal(ask, SafetyPolicy.Decide(rule, SafetyMode.Ask));
        Assert.Equal(auto, SafetyPolicy.Decide(rule, SafetyMode.Auto));
    }

    [Theory]
    [InlineData(SafetyMode.Guarded)]
    [InlineData(SafetyMode.Ask)]
    [InlineData(SafetyMode.Auto)]
    public void An_unclassified_refusal_refuses_in_every_mode(SafetyMode mode) =>
        Assert.Equal(SafetyDecision.Refuse, SafetyPolicy.Decide(null, mode));

    public static TheoryData<SafetyRuleClass, string?, bool, string?, bool> Fields => new()
    {
        { SafetyRuleClass.Plumbing, null, false, SafetyRefusalReasons.Plumbing, false },
        { SafetyRuleClass.Floor, null, false, SafetyRefusalReasons.Floor, false },
        { SafetyRuleClass.FloorAsk, null, false, SafetyRefusalReasons.FloorAsk, true },
        { SafetyRuleClass.Contract, null, false, SafetyRefusalReasons.Contract, false },
        { SafetyRuleClass.Revision, null, false, SafetyRefusalReasons.Revision, false },
        { SafetyRuleClass.Proof, null, false, SafetyRefusalReasons.NoRelaxedPath, false },
        { SafetyRuleClass.Scope, null, false, SafetyRefusalReasons.NoRelaxedPath, false },
        { SafetyRuleClass.Backup, null, false, SafetyRefusalReasons.NoRelaxedPath, false },
        { SafetyRuleClass.Proof, "§6.1", true, null, true },
        { SafetyRuleClass.Scope, "§6.3", true, null, true },
        { SafetyRuleClass.Backup, "§6.5", true, null, true },
        { SafetyRuleClass.Approval, null, false, SafetyRefusalReasons.NoRelaxedPath, true },
        { SafetyRuleClass.Approval, "§6.2", true, null, true },
    };

    [Theory]
    [MemberData(nameof(Fields))]
    public void Overridable_reason_and_Ask_prospect_follow_the_decisions(SafetyRuleClass @class, string? relaxedPath,
        bool overridable, string? reason, bool proceedsInAsk)
    {
        var rule = Rule(@class, relaxedPath);
        Assert.Equal(overridable, SafetyPolicy.Overridable(rule));
        Assert.Equal(reason, SafetyPolicy.Reason(rule));
        Assert.Equal(proceedsInAsk, SafetyPolicy.ProceedsInAsk(rule));
    }

    [Fact]
    public void An_unclassified_refusal_is_not_overridable()
    {
        Assert.False(SafetyPolicy.Overridable(null));
        Assert.Equal(SafetyRefusalReasons.Unclassified, SafetyPolicy.Reason(null));
        Assert.False(SafetyPolicy.ProceedsInAsk(null));
    }

    [Fact]
    public void A_registered_rule_is_overridable_exactly_when_a_stage_built_its_relaxed_path()
    {
        // S1 seeded the registry without relaxed paths; S3 adds the observed read for the read path (SPEC/11 §4.1, §6.1); S4a the
        // STEP export scope (§6.3) and the disk observation and reparse paths (§6.7).
        string[] writeRelaxed =
        [
            SafetyRules.BackupCheckpointExternalReferences, SafetyRules.ProofExportOwnership, SafetyRules.ProofLiveTargetReferenced,
            SafetyRules.ProofPathReparse, SafetyRules.ProofWriteDiskObservation, SafetyRules.ScopeExportBatch,
            SafetyRules.ScopeExportDirtyDependency, SafetyRules.ScopeLiveTargetHidden, SafetyRules.ScopeStepEquations,
            SafetyRules.ScopeStepExternalReferences,
        ];
        foreach (var rule in SafetyRules.All)
            Assert.Equal(rule.RelaxedPath == SafetyRules.ObservedReadPath || writeRelaxed.Contains(rule.Id), SafetyPolicy.Overridable(rule));
        foreach (var id in writeRelaxed)
            Assert.Equal(SafetyDecision.Warn, SafetyPolicy.Decide(SafetyRules.Find(id), SafetyMode.Auto));
        var observed = SafetyRules.Find(SafetyRules.ModeObservedRead);
        Assert.Equal((SafetyDecision.Refuse, SafetyDecision.Ask, SafetyDecision.Warn),
            (SafetyPolicy.Decide(observed, SafetyMode.Guarded), SafetyPolicy.Decide(observed, SafetyMode.Ask), SafetyPolicy.Decide(observed, SafetyMode.Auto)));
    }

    [Fact]
    public void The_default_mode_source_is_Guarded() => Assert.Equal(SafetyMode.Guarded, GuardedSafetyModeSource.Instance.Current);
}