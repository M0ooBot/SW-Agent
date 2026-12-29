using SwAgent.Core.Ipc;
using SwAgent.Core.Safety;
using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>
/// SPEC/11 §6.4: the health check of a part edited in place fails only on a change (a sketch left open, a moved rollback bar, a new
/// rebuild error), never on a state the user left on purpose (#25); and a referencing assembly may turn dirty and change its stamp
/// but must keep its structure: its tree in order with suppression, driving dimensions, components' referenced configuration, fixed
/// and suppression state, configuration and properties.
/// </summary>
public sealed class LoadedPartEditTests
{
    private static LoadedPartEdit.Health Health(bool sketch = false, int rolledBack = 0, params string[] errors) =>
        new("holder.SLDASM", sketch, rolledBack, errors);

    private const string Part = @"C:\m\bracket.SLDPRT";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_drawing_that_shows_the_part_is_refused_by_name_and_nothing_else_offers_to_allow_it(bool unrestricted)
    {
        var refusal = Assert.Throws<IOException>(() => LoadedPartEdit.RefuseDrawingHolders(Part,
            [@"C:\m\holder.SLDASM", @"C:\m\bracket.slddrw"], () => throw new InvalidOperationException("no need to read"), unrestricted));

        Assert.StartsWith(@"live-edit: The drawing 'C:\m\bracket.slddrw' is open and shows 'C:\m\bracket.SLDPRT'.", refusal.Message,
            StringComparison.Ordinal);
        Assert.Contains("nothing was changed", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Ask the user to close the drawing, saving it first if needed", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(unrestricted, refusal.Message.Contains("unrestricted", StringComparison.Ordinal));
        Assert.Equal(SafetyRules.ProofLiveTargetReferenced, SafetyRules.RuleOf(refusal));
        Assert.True(SafetyRules.HasNoRelaxedPath(refusal));
    }

    [Fact]
    public void A_drawing_never_saved_is_known_by_its_type_and_other_holders_are_left_to_the_route()
    {
        AgentDocumentState[] open =
        [
            new("document:drawing", "", "Draw1 - Sheet1", null, true, 1, 3, true),
            new("document:assembly", "", "Assem1", "Default", true, 1, 2, true),
        ];
        var refusal = Assert.Throws<IOException>(() =>
            LoadedPartEdit.RefuseDrawingHolders(Part, ["Assem1", "Draw1 - Sheet1"], () => open, unrestrictedOffered: false));
        Assert.Contains("The drawing 'Draw1 - Sheet1' is open", refusal.Message, StringComparison.Ordinal);

        LoadedPartEdit.RefuseDrawingHolders(Part, ["Assem1"], () => open, unrestrictedOffered: true);
        LoadedPartEdit.RefuseDrawingHolders(Part, [@"C:\m\holder.SLDASM"], () => [], unrestrictedOffered: true);
    }

    [Fact]
    public void A_rollback_bar_the_user_left_up_and_an_old_error_are_not_changes()
    {
        Assert.Empty(LoadedPartEdit.HealthChanges(Health(rolledBack: 1), Health(rolledBack: 1)));
        Assert.Empty(LoadedPartEdit.HealthChanges(Health(errors: "Mate1"), Health(errors: "Mate1")));
        Assert.Empty(LoadedPartEdit.HealthChanges(Health(sketch: true), Health(sketch: true)));
        // An error that went away is not a failure either.
        Assert.Empty(LoadedPartEdit.HealthChanges(Health(errors: "Mate1"), Health()));
    }

    [Fact]
    public void A_sketch_left_in_edit_a_moved_bar_and_a_new_error_fail_naming_the_document()
    {
        var changes = LoadedPartEdit.HealthChanges(Health(rolledBack: 1, errors: "Mate1"), Health(sketch: true, rolledBack: 0, "Mate1", "Distance2"));
        Assert.Equal(3, changes.Length);
        Assert.All(changes, change => Assert.Contains("'holder.SLDASM'", change, StringComparison.Ordinal));
        Assert.Contains(changes, change => change.Contains("sketch edit", StringComparison.Ordinal));
        Assert.Contains(changes, change => change.Contains("rollback bar", StringComparison.Ordinal));
        Assert.Contains(changes, change => change.Contains("'Distance2'", StringComparison.Ordinal) && !change.Contains("'Mate1'", StringComparison.Ordinal));
    }

    private static LoadedPartEdit.ParentSnapshot Parent(double mateDistance = 0.01, double referenceValue = 0.04, string configuration = "Default",
        bool mateSuppressed = false, string pegConfiguration = "Default", bool pegFixed = false, bool swapped = false) => new(configuration,
        swapped
            ? [new("Origin", "OriginProfileFeature", 0, false), new("MateGroup", "MateGroup", 0, false), new("Distance1", "MateDistanceDim", 1, mateSuppressed), new("plate-1", "Reference", 0, false), new("peg-1", "Reference", 0, false)]
            : [new("Origin", "OriginProfileFeature", 0, false), new("plate-1", "Reference", 0, false), new("peg-1", "Reference", 0, false), new("MateGroup", "MateGroup", 0, false), new("Distance1", "MateDistanceDim", 1, mateSuppressed)],
        [new("D1@Distance1", mateDistance)],
        [new("peg-1", pegConfiguration, pegFixed, 2), new("plate-1", "Default", true, 2)],
        [new("", "Note", referenceValue.ToString(System.Globalization.CultureInfo.InvariantCulture), 30, false)],
        "unit system=4\n");

    [Fact]
    public void A_referencing_assembly_keeps_its_structure_when_only_driven_values_follow_the_part()
    {
        // Driven and reference dimensions are not part of the snapshot, so a rebuild that moves them changes nothing it compares.
        Assert.Empty(Parent().Differences(Parent()));
    }

    [Fact]
    public void A_changed_driving_mate_value_is_not_preserved()
    {
        var differences = Parent(mateDistance: 0.01).Differences(Parent(mateDistance: 0.015));
        Assert.Contains("a driving dimension", Assert.Single(differences), StringComparison.Ordinal);
    }

    [Fact]
    public void Suppression_tree_order_component_configuration_fixed_state_configuration_and_properties_are_compared()
    {
        Assert.Contains("suppression", Assert.Single(Parent().Differences(Parent(mateSuppressed: true))), StringComparison.Ordinal);
        Assert.Contains("order", Assert.Single(Parent().Differences(Parent(swapped: true))), StringComparison.Ordinal);
        Assert.Contains("referenced configuration", Assert.Single(Parent().Differences(Parent(pegConfiguration: "Long"))), StringComparison.Ordinal);
        Assert.Contains("fixed", Assert.Single(Parent().Differences(Parent(pegFixed: true))), StringComparison.Ordinal);
        Assert.Contains("active configuration", Assert.Single(Parent().Differences(Parent(configuration: "Other"))), StringComparison.Ordinal);
        Assert.Contains("custom properties", Assert.Single(Parent().Differences(Parent(referenceValue: 0.05))), StringComparison.Ordinal);
    }

    [Fact]
    public void A_hidden_in_place_edit_finds_sketch_and_in_context_editor_calls_by_name()
    {
        Assert.Equal(["EditSketch", "SketchManager"], HiddenModelEdits.Find(
            "var m = ctx.Document; m.Extension.SelectByID2(\"Sketch1\", \"SKETCH\", 0, 0, 0, false, 0, null, 0); m.EditSketch(); m.SketchManager.CreateLine(0,0,0,1,1,0); m.EditSketch();"));
        Assert.Equal(["EditPart2"], HiddenModelEdits.Find("((AssemblyDoc)ctx.Sw.ActiveDoc).EditPart2(true, false, ref err);"));
        // Kit.Batch and dimension edits name none of them; a string or comment that mentions one is not a call.
        Assert.Empty(HiddenModelEdits.Find("using (var b = Kit.Batch(ctx.Document)) { b.SetDimension(\"D1@Boss-Extrude1\", 0.015); } // no EditSketch here"));
        Assert.Empty(HiddenModelEdits.Find("ctx.SetResult(\"EditSketch\");"));
        Assert.Empty(HiddenModelEdits.Find(null));
    }
}
