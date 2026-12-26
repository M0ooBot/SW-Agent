using SolidWorks.Interop.sldworks;
using SwAgent.Host.Jobs;
using SwAgent.Host.Tests.Support;
using SwAgent.Host.Verification;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>SPEC/12: one tree walk fills both halves of a part's checkpoint content, byte for byte as the two walks do.</summary>
public sealed class OneWalkContentTests
{
    [Fact]
    public void One_walk_gives_the_bytes_of_the_two_walks_with_fewer_calls()
    {
        var two = new Fixture();
        var one = new Fixture();

        var before = two.Read(CheaperRead.None);
        var after = one.Read(CheaperRead.OneWalk);

        Assert.Equal(before, after);
        Assert.Contains("D1@Sketch1", after, StringComparison.Ordinal);
        Assert.Equal((2, 1), (two.Walks, one.Walks));
        Assert.True(one.Calls < two.Calls, $"{one.Calls} calls against {two.Calls}");

        one.Depth = 0.011;
        Assert.NotEqual(before, one.Read(CheaperRead.OneWalk));
    }

    [Theory]
    [InlineData((int)CheaperRead.None)]
    [InlineData((int)CheaperRead.OneWalk)]
    public void A_refusal_names_what_the_two_walks_would_have_met_first(int reader)
    {
        // The sketch holds a block, met first by one walk; the dimension that cannot be read is met first by the two.
        var fixture = new Fixture { Blocks = true, Depth = double.NaN };

#if DEBUG
        var fellBack = AgentDocuments.OneWalkFallbacks;
#endif

        var refused = Assert.ThrowsAny<Exception>(() => fixture.Read((CheaperRead)reader));

#if DEBUG
        Assert.Equal(reader == (int)CheaperRead.OneWalk ? 1 : 0, AgentDocuments.OneWalkFallbacks - fellBack);
#endif

        Assert.Equal("A dimension of 'Boss-Extrude1' could not be read.", refused.Message);
    }

    [Fact]
    public void What_a_given_up_walk_recorded_of_the_curves_is_forgotten()
    {
        var evidence = new LivePartStructure.NativeCurveEvidence(copy: true);
        var rebased = new LivePartStructure.GeometryRow("raw", "canonical");
        evidence.Record("Sketch1", rebased, trace: null, zeroOrigin: true);

        var forget = evidence.Mark();
        evidence.Record("Sketch2", rebased, trace: null, zeroOrigin: true);
        Assert.Equal(2, evidence.Rebased);
        forget();

        Assert.Equal(1, evidence.Rebased);
        Assert.True(evidence.HasCurves);
    }

    // A sketch, and the extrusion that absorbed it and carries the depth dimension.
    private sealed class Fixture
    {
        private static readonly bool[] NotSuppressed = [false];
        private static readonly double[] Frame = [1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0];

        internal double Depth { get; set; } = 0.01;
        internal bool Blocks { get; init; }
        internal int Walks { get; private set; }
        internal int Calls { get; private set; }

        internal string Read(CheaperRead reader)
        {
            using var use = CheaperReads.Use(reader);
            var properties = StandIn.Create<CustomPropertyManager>(("GetNames", _ => null), ("get_Count", _ => 0));
            var extension = StandIn.Create<ModelDocExtension>(("get_CustomPropertyManager", _ => properties));
            var manager = StandIn.Create<SketchRelationManager>(("GetRelations", _ => null), ("GetRelationsCount", _ => 0));
            var sketch = StandIn.Create<Sketch>(("get_RelationManager", _ => manager),
                ("get_ModelToSketchTransform", _ => StandIn.Create<MathTransform>(("get_ArrayData", _ => Frame))),
                ("GetSketchPoints2", _ => null), ("GetSketchSegments", _ => null),
                ("GetSketchBlockInstances", _ => Blocks ? new object[] { new() } : null), ("GetSketchTextSegments", _ => null));
            var dimension = StandIn.Create<Dimension>(("get_FullName", _ => "D1@Sketch1@part.Part"),
                ("GetSystemValue3", _ => new[] { Depth }));
            var display = StandIn.Create<DisplayDimension>(("GetDimension", _ => dimension));
            Feature boss = null!;
            var consumed = Feature("Sketch1", "ProfileFeature", () => boss, () => null, null, sketch);
            boss = Feature("Boss-Extrude1", "Extrusion", () => null, () => consumed, display, null);
            var model = StandIn.Create<ModelDoc2>(("FirstFeature", _ =>
            {
                Walks++;
                return consumed;
            }), ("get_Extension", _ => extension));
            return AgentDocuments.ReadCheckpointContent(model, "Default", CancellationToken.None);
        }

        private Feature Feature(string name, string type, Func<Feature?> next, Func<Feature?> sub, DisplayDimension? dimension,
            Sketch? sketch)
        {
            T Count<T>(T value)
            {
                Calls++;
                return value;
            }

            return StandIn.Create<Feature>(("get_Name", _ => Count(name)), ("GetTypeName2", _ => Count(type)),
                ("IsSuppressed2", _ => Count(NotSuppressed)), ("GetSpecificFeature2", _ => Count(sketch)),
                ("GetFirstDisplayDimension", _ => Count(dimension)), ("GetNextDisplayDimension", _ => null),
                ("GetFirstSubFeature", _ => Count(sub())), ("GetNextSubFeature", _ => Count<Feature?>(null)),
                ("GetNextFeature", _ => Count(next())));
        }
    }
}
