using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SwAgent.Host.Jobs;
using SwAgent.Host.Tests.Support;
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
    public void Verified_receipt_evidence_lists_only_added_equations_in_native_order()
    {
        var blocker = AssemblyEquationPreservation.FindBlocker(Baseline, Additions, NewMateDimensions, out var added);
        Assert.Null(blocker);
        Assert.Collection(added,
            row => Assert.Equal(new AddedAssemblyEquation(NewGlobal.Text, true), row),
            row => Assert.Equal(new AddedAssemblyEquation(NewLink.Text, false), row));
        var rows = JsonSerializer.SerializeToNode(added, AgentWritePreflight.Wire)!.AsArray();
        Assert.All(rows, row => Assert.Collection(row!.AsObject().Select(property => property.Key).Order(StringComparer.Ordinal),
            key => Assert.Equal("global", key),
            key => Assert.Equal("text", key)));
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
            Additions with { EquationSettings = linked }, NewMateDimensions, out var added);
        Assert.Empty(added);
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
            () => new HashSet<string>(StringComparer.Ordinal) { "D2@W along S2" }, out var added);
        Assert.Empty(added);
        Assert.Contains("D1@W along S2", blocker, StringComparison.Ordinal);
        Assert.Contains("D2@W along S2", blocker, StringComparison.Ordinal);
        Assert.False(Preserves(Additions with { Equations = [BaselineGlobal, BaselineLink, NewGlobal, NewLink with { Disabled = true }] }));
        Assert.False(Preserves(Additions with { Equations = [BaselineGlobal, BaselineLink, NewGlobal, NewLink with { Value = double.NaN }] }));
    }

    [Fact]
    public void Native_active_rows_remain_eligible_despite_unreliable_indexed_disabled_results()
    {
        // Match the SP5 receipt. The COM stand-in will fail if the snapshot calls the indexed Disabled getter.
        AssemblyEquation[] nativeRows = [BaselineGlobal with { Value = 5 }, BaselineLink with { Value = 5 }, NewGlobal, NewLink with { Value = 5 }];
        var status = -1;
        var manager = StandIn.Create<EquationMgr>(
            ("GetCount", _ => nativeRows.Length),
            ("GetDisabledEquationCount", _ => 0),
            ("get_Equation", args => nativeRows[(int)args[0]!].Text),
            ("get_GlobalVariable", args => nativeRows[(int)args[0]!].Global),
            ("get_Value", args =>
            {
                status = (int)args[0]!;
                return nativeRows[status].Value!.Value;
            }),
            ("get_Status", _ => status),
            ("get_AutomaticRebuild", _ => true),
            ("get_AutomaticSolveOrder", _ => true),
            ("get_AngularEquationUnits", _ => 1),
            ("get_FilePath", _ => ""),
            ("get_LinkToFile", _ => false));

        var (equations, settings) = AgentAssemblySnapshot.ReadEquations(manager, CancellationToken.None);
        Assert.Equal(nativeRows, equations);
        var before = Baseline with { Equations = nativeRows[..2], EquationSettings = settings };
        var after = before with { Equations = equations };
        Assert.Null(AssemblyEquationPreservation.FindBlocker(before, after, NewMateDimensions, out _));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void Native_disabled_inventory_must_be_proven_empty(int disabledCount)
    {
        var manager = StandIn.Create<EquationMgr>(("GetCount", _ => 4),
            ("GetDisabledEquationCount", _ => disabledCount));

        var error = Assert.Throws<IOException>(() => AgentAssemblySnapshot.ReadEquations(manager, CancellationToken.None));
        Assert.Contains("inactive equation rows", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unsuccessful_native_value_read_cannot_qualify_a_new_row()
    {
        var manager = StandIn.Create<EquationMgr>(
            ("GetCount", _ => 1),
            ("GetDisabledEquationCount", _ => 0),
            ("get_Equation", _ => NewGlobal.Text),
            ("get_GlobalVariable", _ => true),
            ("get_Value", _ => 5.0),
            ("get_Status", _ => -1),
            ("get_AutomaticRebuild", _ => true),
            ("get_AutomaticSolveOrder", _ => true),
            ("get_AngularEquationUnits", _ => 1),
            ("get_FilePath", _ => ""),
            ("get_LinkToFile", _ => false));

        var (equations, settings) = AgentAssemblySnapshot.ReadEquations(manager, CancellationToken.None);
        var row = Assert.Single(equations);
        Assert.Equal(5.0, row.Value);
        Assert.True(row.EvaluationFailed);
        var before = new AgentAssemblySnapshot("Default", [], [], [], EquationSettings: settings);
        var after = before with { Equations = equations };
        Assert.Contains("did not produce a verified finite value",
            AssemblyEquationPreservation.FindBlocker(before, after, NewMateDimensions, out var added), StringComparison.Ordinal);
        Assert.Empty(added);
    }

    [Fact]
    public void Failed_native_status_does_not_mask_existing_finite_value_changes()
    {
        var before = Baseline with { Equations = [BaselineGlobal with { EvaluationFailed = true }, BaselineLink] };
        var after = before with
        {
            Equations = [before.Equations[0] with { Value = 4.0 }, BaselineLink, NewGlobal, NewLink],
        };

        Assert.Contains("evaluated value",
            AssemblyEquationPreservation.FindBlocker(before, after, NewMateDimensions, out var added), StringComparison.Ordinal);
        Assert.Empty(added);
        Assert.False(before.EquivalentCopy(before with { Equations = after.Equations[..2] },
            AgentAssemblySnapshot.DefaultTolerance));
    }

    private static bool Preserves(AgentAssemblySnapshot candidate) =>
        AssemblyEquationPreservation.FindBlocker(Baseline, candidate, NewMateDimensions, out _) is null;

    private static HashSet<string> NewMateDimensions() => new(StringComparer.Ordinal) { "D1@W along S2" };
}
