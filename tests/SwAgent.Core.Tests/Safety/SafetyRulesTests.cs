using System.Reflection;
using SwAgent.Core.Safety;
using Xunit;

namespace SwAgent.Core.Tests.Safety;

/// <summary>The SPEC/11 §2.1 registry: every classified rule once, with a class and a short user-facing summary.</summary>
public sealed class SafetyRulesTests
{
    private static readonly SafetyRuleClass[] NeverRelaxed =
        [SafetyRuleClass.Plumbing, SafetyRuleClass.Floor, SafetyRuleClass.FloorAsk, SafetyRuleClass.Contract, SafetyRuleClass.Revision];

    [Fact]
    public void Every_rule_has_a_unique_well_formed_id_a_class_and_a_short_summary()
    {
        Assert.NotEmpty(SafetyRules.All);
        Assert.Equal(SafetyRules.All.Count, SafetyRules.All.Select(rule => rule.Id).Distinct(StringComparer.Ordinal).Count());
        foreach (var rule in SafetyRules.All)
        {
            Assert.True(SafetyRules.IsWellFormedId(rule.Id), rule.Id);
            Assert.True(Enum.IsDefined(rule.Class), rule.Id);
            Assert.True(Enum.IsDefined(rule.DiscoveredAt), rule.Id);
            Assert.False(string.IsNullOrWhiteSpace(rule.Summary), rule.Id);
            Assert.True(rule.Summary.Length <= SafetyRules.MaxSummaryLength, $"{rule.Id}: {rule.Summary.Length} characters");
            Assert.DoesNotContain('\n', rule.Summary);
            Assert.NotNull(rule.Issues);
            Assert.Same(rule, SafetyRules.Find(rule.Id));
        }
    }

    [Fact]
    public void An_id_is_grouped_by_its_class()
    {
        foreach (var rule in SafetyRules.All.Where(rule => !rule.Id.StartsWith("mode.", StringComparison.Ordinal)))
            Assert.StartsWith(rule.Class.ToWire() + ".", rule.Id, StringComparison.Ordinal);
    }

    [Fact]
    public void A_mode_rule_gates_a_relaxed_route_and_relaxes_like_one()
    {
        // A mode.* id names a whole route only a relaxed mode runs (SPEC/11 §6.1, §7.1): it always has that route as its relaxed path.
        // The observed read (S3) relaxes like the proof rules it covers; the unrestricted snippet (S2) has the mode class of its own,
        // which only Auto runs until Ask can ask.
        var modes = SafetyRules.All.Where(rule => rule.Id.StartsWith("mode.", StringComparison.Ordinal)).ToArray();
        Assert.Contains(modes, rule => rule.Id == SafetyRules.ModeObservedRead);
        Assert.Contains(modes, rule => rule.Id == SafetyRules.ModeUnrestricted);
        foreach (var rule in modes)
        {
            Assert.True(rule.Class is SafetyRuleClass.Proof or SafetyRuleClass.Scope or SafetyRuleClass.Backup or SafetyRuleClass.Mode, rule.Id);
            Assert.NotNull(rule.RelaxedPath);
        }
    }

    [Fact]
    public void The_observed_read_is_the_relaxed_path_of_the_read_rules_it_covers()
    {
        // SPEC/11 §4.1: every proof and scope rule of the read path relaxes through the observed read; the save floor never does.
        string[] covered =
        [
            SafetyRules.ModeObservedRead, SafetyRules.ProofReadEmbeddedOwnership, SafetyRules.ProofReadOccurrenceEvidence,
            SafetyRules.ProofReadLightweightOccurrence, SafetyRules.ProofReadEmbeddedDependency, SafetyRules.ProofReadDependencyInventory,
            SafetyRules.ProofReadDependencyUnresolved, SafetyRules.ProofReadDependencyConfiguration, SafetyRules.ProofReadDependencyMalformed,
            SafetyRules.ProofReadBaselineChanged, SafetyRules.ProofReadDiskObservation, SafetyRules.ProofReadUncheckedDocument,
            SafetyRules.ScopeReadClosedTarget, SafetyRules.ScopeReadDrawing, SafetyRules.ScopeReadLoadedInvisibly,
        ];
        Assert.Equal(covered.Order(StringComparer.Ordinal),
            SafetyRules.All.Where(rule => rule.RelaxedPath == SafetyRules.ObservedReadPath).Select(rule => rule.Id).Order(StringComparer.Ordinal));
        Assert.Null(SafetyRules.Find(SafetyRules.FloorReadSaved)!.RelaxedPath);
        // Reading a lightweight component's file resolves it in every mode; returning a failed verification's value with its findings
        // (§4.1) is not built yet.
        Assert.Null(SafetyRules.Find(SafetyRules.ScopeReadLightweight)!.RelaxedPath);
        Assert.Null(SafetyRules.Find(SafetyRules.ProofReadVerifyFindings)!.RelaxedPath);
    }

    [Fact]
    public void Plumbing_floor_contract_and_revision_rules_never_declare_a_relaxed_path()
    {
        foreach (var rule in SafetyRules.All.Where(rule => NeverRelaxed.Contains(rule.Class)))
            Assert.True(rule.RelaxedPath is null, $"{rule.Id} declares relaxed path '{rule.RelaxedPath}'.");
    }

    [Fact]
    public void Every_rule_id_constant_is_registered_and_every_registered_rule_has_a_constant()
    {
        var constants = typeof(SafetyRules).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field is { IsLiteral: true } && field.FieldType == typeof(string) && !field.Name.EndsWith("Key", StringComparison.Ordinal))
            .Select(field => (string)field.GetRawConstantValue()!)
            .Where(SafetyRules.IsWellFormedId)
            .ToHashSet(StringComparer.Ordinal);
        Assert.Equal(SafetyRules.All.Select(rule => rule.Id).Order(StringComparer.Ordinal), constants.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(SafetyRules.FloorPrivateDataRoot, SafetyRuleClass.Floor)]
    [InlineData(SafetyRules.FloorAskDiscardUnsaved, SafetyRuleClass.FloorAsk)]
    [InlineData(SafetyRules.ContractVerifiedOnly, SafetyRuleClass.Contract)]
    [InlineData(SafetyRules.RevisionUnverified, SafetyRuleClass.Revision)]
    [InlineData(SafetyRules.ProofReadEmbeddedOwnership, SafetyRuleClass.Proof)]
    [InlineData(SafetyRules.ScopeStepEquations, SafetyRuleClass.Scope)]
    [InlineData(SafetyRules.BackupCheckpointUnverifiableGeometry, SafetyRuleClass.Backup)]
    [InlineData(SafetyRules.ApprovalWriteConfirmation, SafetyRuleClass.Approval)]
    [InlineData(SafetyRules.PlumbingScopeDrift, SafetyRuleClass.Plumbing)]
    [InlineData(SafetyRules.ModeUnrestricted, SafetyRuleClass.Mode)]
    public void Spec_rules_are_seeded_in_their_class(string id, SafetyRuleClass expected) =>
        Assert.Equal(expected, SafetyRules.Find(id)!.Class);

    [Fact]
    public void Act_time_rules_say_so()
    {
        foreach (var id in new[] { SafetyRules.BackupCheckpointUnverifiableGeometry, SafetyRules.ProofCleanupUnproven })
            Assert.Equal(RuleDiscovery.Act, SafetyRules.Find(id)!.DiscoveredAt);
        // SPEC/11 §2.3 item 3, §6.3 item 1: the STEP scope rules are probed in preflight now, in every mode.
        foreach (var id in new[] { SafetyRules.ScopeStepEquations, SafetyRules.ScopeStepExternalReferences })
            Assert.Equal(RuleDiscovery.Preflight, SafetyRules.Find(id)!.DiscoveredAt);
    }

    [Fact]
    public void Unclassified_and_unknown_ids_are_not_rules()
    {
        Assert.Null(SafetyRules.Find(SafetyRules.Unclassified));
        Assert.Null(SafetyRules.Find("proof.not-a-rule"));
        Assert.Null(SafetyRules.Find(null));
        Assert.False(SafetyRules.IsWellFormedId("Floor.Private"));
        Assert.False(SafetyRules.IsWellFormedId("floor"));
        Assert.False(SafetyRules.IsWellFormedId("floor..x"));
        Assert.False(SafetyRules.IsWellFormedId(new string('a', 90) + ".bcdefg"));
    }

    [Fact]
    public void Attach_keeps_the_exception_and_its_type_and_RuleOf_reads_it_through_wrappers()
    {
        var refusal = new IOException("refused");
        Assert.Same(refusal, SafetyRules.Attach(refusal, SafetyRules.FloorPathIdentity));
        Assert.Equal(SafetyRules.FloorPathIdentity, SafetyRules.RuleOf(refusal));
        Assert.Equal(SafetyRules.FloorPathIdentity, SafetyRules.RuleOf(new InvalidOperationException("outer", refusal)));
        Assert.Equal(SafetyRules.FloorPathIdentity, SafetyRules.RuleOf(new AggregateException(refusal)));
        Assert.Null(SafetyRules.RuleOf(new IOException("plain")));
        Assert.Null(SafetyRules.RuleOf(null));

        // The nearest rule wins: a wrapper that classifies itself overrides what it wraps.
        var outer = SafetyRules.Attach(new IOException("outer", refusal), SafetyRules.ProofReadDiskObservation);
        Assert.Equal(SafetyRules.ProofReadDiskObservation, SafetyRules.RuleOf(outer));
    }
}
