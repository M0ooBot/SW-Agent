#if DEBUG
using SwAgent.Host.Jobs;
using Xunit;
using static SwAgent.Host.Jobs.AgentAcceptanceFixture;

namespace SwAgent.Host.Tests.Jobs;

public sealed class StyleAssemblyControlPolygonTests
{
    private static readonly double[][] Controls = [[-.06, .005, 0], [-.05, .018, 0], [-.04, .009, 0]];
    private static readonly StylePolygonEdge First = new("0:1", true, Controls[0], Controls[1]);
    private static readonly StylePolygonEdge Second = new("1:2", true, Controls[1], Controls[2]);

    [Fact]
    public void MatchesTheCompleteNativeChainRegardlessOfReturnOrder()
    {
        var reversed = Second with { Start = Second.End, End = Second.Start };
        Assert.True(AgentAcceptanceFixture.StyleControlPolygonMatches(Controls, [reversed, First]));
    }

    [Fact]
    public void SketchEndpointsRejectControlsTransformedThroughANonidentityFrame()
    {
        // Illustrative offset and rotation of the sketch plane in model space.
        double[][] model = Controls.Select(point => new[] { point[1] + .2, .1, point[0] + .3 }).ToArray();
        Assert.True(AgentAcceptanceFixture.StyleControlsMatchCurveEndpoints(Controls, Controls[0], Controls[2]));
        Assert.False(AgentAcceptanceFixture.StyleControlsMatchCurveEndpoints(model, Controls[0], Controls[2]));
        Assert.False(AgentAcceptanceFixture.StyleControlsMatchCurveEndpoints(Controls, model[0], model[2]));
        Assert.False(AgentAcceptanceFixture.StyleControlPolygonMatches(model, [First, Second]));
    }

    [Fact]
    public void RejectsAdditionalCoincidentGeometry()
    {
        var extra = First with { Id = "8:9" };
        Assert.False(AgentAcceptanceFixture.StyleControlPolygonMatches(Controls, [First, Second, extra]));
    }

    [Fact]
    public void RejectsAnUnrelatedLineEvenWhenCountAndIdentityMatch()
    {
        var unrelated = Second with { End = [-.04, .0091, 0] };
        Assert.False(AgentAcceptanceFixture.StyleControlPolygonMatches(Controls, [First, unrelated]));
    }

    [Fact]
    public void RejectsMissingOrReusedNativeIdentity()
    {
        Assert.False(AgentAcceptanceFixture.StyleControlPolygonMatches(Controls, [First, First]));
        Assert.False(AgentAcceptanceFixture.StyleControlPolygonMatches(Controls, [First, Second with { Id = null }]));
    }

    [Fact]
    public void RejectsAnOrdinaryLineWithCoincidentEndpoints()
    {
        Assert.False(AgentAcceptanceFixture.StyleControlPolygonMatches(Controls, [First, Second with { Construction = false }]));
    }

    [Fact]
    public void RejectsUnreadableCoordinatesAndDegenerateControls()
    {
        Assert.False(AgentAcceptanceFixture.StyleControlPolygonMatches(Controls, [First, Second with { End = [double.NaN, 0, 0] }]));
        Assert.False(AgentAcceptanceFixture.StyleControlPolygonMatches([Controls[0], Controls[0]], [First]));
    }
}
#endif
