#if DEBUG
using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class R3HeavySketchProfileTests
{
    [Fact]
    public void Absorbed_sketch_visits_count_once_by_native_feature_identity()
    {
        // SP5 e3seededturn70c71b05368542, baseline W.sldprt, Exact digest df8345eb98a16077.
        // The top-level and absorbed Tooth Space Sketch blocks both contain two equation
        // segments and three arcs. The native range records identify FeatureId 35.
        var toothSpace = new LivePartStructure.FixtureSketchProfile(35, "Tooth Space Sketch", 2, 3);

        Assert.Equal((2, 3), AgentAcceptanceFixture.CountR3SketchProfiles([toothSpace, toothSpace]));
    }

    [Fact]
    public void Identical_counts_from_different_native_sketches_are_preserved()
    {
        // Two distinct tooth profiles, each with the same segment counts, can each be
        // visited twice. The old row count in the SP5 heavy run was eight splines and twelve arcs.
        var first = new LivePartStructure.FixtureSketchProfile(35, "Heel Section Sketch", 2, 3);
        var second = first with { FeatureId = 36, Name = "Toe Section Sketch" };

        Assert.Equal((4, 6), AgentAcceptanceFixture.CountR3SketchProfiles([first, second, first, second]));
        Assert.Throws<IOException>(() => AgentAcceptanceFixture.CountR3SketchProfiles(
            [first, first with { EquationDrivenCurves = 3 }]));
    }
}
#endif
