using SwAgent.Host.Jobs;
using SwAgent.Host.Verification;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>
/// SPEC/11 §6.4: the health check of a part edited in place fails only on a change (a sketch left open, a moved rollback bar, a new
/// rebuild error), never on a state the user left on purpose (#25); and a referencing assembly may turn dirty and change its stamp
/// but must keep its feature tree and properties.
/// </summary>
public sealed class LoadedPartEditTests
{
    private static LoadedPartEdit.Health Health(bool sketch = false, int rolledBack = 0, params string[] errors) =>
        new("holder.SLDASM", sketch, rolledBack, errors);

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

    private static ReadModelState State(int stamp, bool dirty, string[] features, string? configuration = "Default") =>
        new(stamp, dirty, configuration, new ReadModelContent(features, [new("D1@Distance1", stamp * 0.001)], []));

    [Fact]
    public void A_referencing_assembly_may_turn_dirty_with_a_new_stamp_and_solved_values()
    {
        string[] tree = ["Origin", "plate-1", "peg-1", "Mates", "PLANE1"];
        Assert.True(LoadedPartEdit.ParentPreserved(State(108, false, tree), State(140, true, tree)));
    }

    [Fact]
    public void A_referencing_assembly_that_gained_or_lost_a_feature_or_changed_configuration_is_not_preserved()
    {
        string[] tree = ["Origin", "plate-1", "peg-1", "Mates"];
        Assert.False(LoadedPartEdit.ParentPreserved(State(108, false, tree), State(140, true, [.. tree, "Mate2"])));
        Assert.False(LoadedPartEdit.ParentPreserved(State(108, false, tree), State(140, true, tree[..3])));
        Assert.False(LoadedPartEdit.ParentPreserved(State(108, false, tree), State(140, true, tree, "Other")));
        Assert.False(LoadedPartEdit.ParentPreserved(State(108, false, tree) with { Content = null }, State(140, true, tree)));
    }
}
