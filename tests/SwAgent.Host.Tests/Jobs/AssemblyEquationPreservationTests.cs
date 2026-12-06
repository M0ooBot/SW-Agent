using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class AssemblyEquationPreservationTests
{
    private static readonly AssemblyEquation BaselineGlobal = new(""" "P Face Z"= 0 """, true, 0);
    private static readonly AssemblyEquation BaselineLink = new(""" "D1@P along S1"= "P Face Z" """, false, 0);
    private static readonly AssemblyEquation NewGlobal = new(""" "W Face Z"= 5 """, true, 5);
    private static readonly AssemblyEquation NewLink = new(""" "D1@W along S2"= "W Face Z" """, false, .005);

    private static readonly AgentAssemblySnapshot Baseline = new("Default", [], [], [BaselineGlobal, BaselineLink],
        EquationSettings: new(true, true, 0, "", false));
    private static readonly AgentAssemblySnapshot Additions = Baseline with
    {
        Equations = [BaselineGlobal, NewGlobal, BaselineLink, NewLink],
    };

    [Fact]
    public void Local_global_and_new_mate_link_preserve_baseline_rows_and_order()
    {
        Assert.True(Preserves(Additions));
        Assert.False(Baseline.EquivalentCopy(Additions, AgentAssemblySnapshot.DefaultTolerance));
        Assert.True(Preserves(Additions with
        {
            Equations = [BaselineGlobal, BaselineLink, NewGlobal with { Text = """ "W Face Z"= "P Face Z" + 5mm """ }, NewLink],
        }));
    }

    [Fact]
    public void Changes_to_existing_equations_order_or_settings_do_not_preserve_baseline()
    {
        Assert.False(Preserves(Additions with { Equations = [BaselineLink, BaselineGlobal, NewGlobal, NewLink] }));
        Assert.False(Preserves(Additions with { Equations = [BaselineGlobal, NewGlobal, NewLink] }));
        Assert.False(Preserves(Additions with { Equations = [BaselineGlobal with { Value = 2 }, BaselineLink, NewGlobal, NewLink] }));
        Assert.False(Preserves(Additions with { Equations = [BaselineGlobal with { Disabled = true }, BaselineLink, NewGlobal, NewLink] }));
        Assert.False(Preserves(Additions with { Equations = [BaselineGlobal with { Text = """ "Renamed"=0 """ }, BaselineLink, NewGlobal, NewLink] }));
        Assert.False(Preserves(Additions with { EquationSettings = Baseline.EquationSettings! with { AutomaticSolveOrder = false } }));
        var linked = Baseline.EquationSettings! with { FilePath = "master.txt", LinkToFile = true };
        var blocker = AssemblyEquationPreservation.FindBlocker(Baseline with { EquationSettings = linked },
            Additions with { EquationSettings = linked }, NewMateDimensions);
        Assert.Contains("baseline equation manager", blocker, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\"p face z\"= 5", true)]
    [InlineData("\"W Face Z\"= \"D1@ExistingPart@Assembly\"", true)]
    [InlineData("\"W Face Z\"= \"Unbound global\"", true)]
    [InlineData("\"W Face Z\"= P.sldprt!Length", true)]
    [InlineData("\"W Face Z\"= UnknownFunction(5)", true)]
    [InlineData("\"W Face Z\"= \"W Face Z\" + 1", true)]
    [InlineData("\"D1@P along S1\"= \"W Face Z\"", false)]
    [InlineData("\"D2@W along S2\"= \"W Face Z\"", false)]
    [InlineData("\"D1@W along S2@W.Part\"= \"W Face Z\"", false)]
    [InlineData("\"D1@W along S2\"= \"W Face Z@W.Part\"", false)]
    public void Duplicate_names_and_non_local_links_are_rejected(string equation, bool global)
    {
        var row = new AssemblyEquation(equation, global, 5);
        var rows = global ? new[] { BaselineGlobal, BaselineLink, row } : [BaselineGlobal, BaselineLink, NewGlobal, row];
        Assert.False(Preserves(Additions with { Equations = rows }));
    }

    [Fact]
    public void A_local_link_requires_native_evidence_and_an_enabled_finite_row()
    {
        var blocker = AssemblyEquationPreservation.FindBlocker(Baseline, Additions,
            () => new HashSet<string>(StringComparer.Ordinal) { "D2@W along S2" });
        Assert.Contains("D1@W along S2", blocker, StringComparison.Ordinal);
        Assert.Contains("D2@W along S2", blocker, StringComparison.Ordinal);
        Assert.False(Preserves(Additions with { Equations = [BaselineGlobal, BaselineLink, NewGlobal, NewLink with { Disabled = true }] }));
        Assert.False(Preserves(Additions with { Equations = [BaselineGlobal, BaselineLink, NewGlobal, NewLink with { Value = double.NaN }] }));
    }

#if DEBUG
    [Theory]
    [InlineData("u2a-07fe0a82", "u2a-07fe0a82", true)]
    [InlineData("u2a-07fe0a82", null, false)]
    [InlineData("u2a-07fe0a82", "u2a-08fe0a82", false)]
    [InlineData("u2a-07fe0a8Z", "u2a-07fe0a8Z", false)]
    public void Raw_equation_evidence_requires_the_exact_disposable_profile(string instance, string? optIn, bool expected)
    {
        var root = Path.Combine(@"C:\SwAgentSpikes", instance, "p", "AppData", "Local", "SwAgentData-" + instance);
        Assert.Equal(expected, AgentWriteAct.MatchesAssemblyEquationEvidenceFixture(instance, root, optIn));
        Assert.False(AgentWriteAct.MatchesAssemblyEquationEvidenceFixture(instance, root + "-other", optIn));
    }
#endif

    private static bool Preserves(AgentAssemblySnapshot candidate) =>
        AssemblyEquationPreservation.FindBlocker(Baseline, candidate, NewMateDimensions) is null;

    private static HashSet<string> NewMateDimensions() => new(StringComparer.Ordinal) { "D1@W along S2" };
}
