using SwAgent.Host.Verification;
using Xunit;

namespace SwAgent.Host.Tests.Verification;

public sealed class ReadModelStateTests
{
    [Fact]
    public void Different_live_dimension_values_invalidate_matching_clean_stamps()
    {
        var before = new ReadModelState(148, false, "Default", Content("Extrude", 0.025));
        var after = new ReadModelState(148, false, "Default", Content("Extrude", 0.020));

        Assert.False(before.SameAs(after));
    }

    [Fact]
    public void Feature_rename_is_detected_on_an_already_dirty_document()
    {
        var before = new ReadModelState(138, true, "Default", Content("Extrude", 0.020));
        var after = new ReadModelState(138, true, "Default", Content("Renamed", 0.020));

        Assert.False(before.SameAs(after));
    }

    [Fact]
    public void Equivalent_contents_compare_by_value_across_distinct_snapshots()
    {
        var before = new ReadModelState(138, false, "Default", Content("Extrude", 0.020));
        var after = new ReadModelState(138, false, "Default", Content("Extrude", 0.020));

        Assert.True(before.SameAs(after));
    }

    private static ReadModelContent Content(string feature, double dimension) =>
        new([feature], [new("D1@" + feature, dimension)], [new("", "Description", "fixture", 30, false)]);
}
