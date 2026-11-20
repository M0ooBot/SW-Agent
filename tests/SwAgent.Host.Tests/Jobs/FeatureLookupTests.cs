using SolidWorks.Interop.sldworks;
using SwAgent.Host.Jobs;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class FeatureLookupTests
{
    [Fact]
    public void A_child_sibling_cycle_does_not_hide_a_later_top_level_feature()
    {
        Feature childA = null!;
        var childB = StandIn.Create<Feature>(("get_Name", _ => "Child B"), ("GetFirstSubFeature", _ => null),
            ("GetNextSubFeature", _ => childA));
        childA = StandIn.Create<Feature>(("get_Name", _ => "Child A"), ("GetFirstSubFeature", _ => null),
            ("GetNextSubFeature", _ => childB));
        var wanted = StandIn.Create<Feature>(("get_Name", _ => "Wanted"));
        var first = StandIn.Create<Feature>(("get_Name", _ => "First"), ("GetFirstSubFeature", _ => childA),
            ("GetNextFeature", _ => wanted));
        var document = StandIn.Create<ModelDoc2>(("FirstFeature", _ => first));

        Assert.Same(wanted, FeatureLookup.Walk(document, "Wanted", TestContext.Current.CancellationToken, limit: 4));
    }

    [Fact]
    public void An_exhausted_budget_is_distinct_from_a_completed_search_with_no_match()
    {
        var second = StandIn.Create<Feature>(("get_Name", _ => "Second"), ("GetFirstSubFeature", _ => null),
            ("GetNextFeature", _ => null));
        var first = StandIn.Create<Feature>(("get_Name", _ => "First"), ("GetFirstSubFeature", _ => null),
            ("GetNextFeature", _ => second));
        var document = StandIn.Create<ModelDoc2>(("FirstFeature", _ => first));
        var cancel = TestContext.Current.CancellationToken;

        var error = Assert.Throws<InvalidOperationException>(() => FeatureLookup.Walk(document, "Missing", cancel, limit: 1));
        Assert.Contains("traversal limit", error.Message, StringComparison.Ordinal);
        Assert.Null(FeatureLookup.Walk(document, "Missing", cancel, limit: 2));
    }
}
