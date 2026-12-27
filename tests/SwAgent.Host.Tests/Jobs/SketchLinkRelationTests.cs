using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Jobs;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>Sketch relations that link to geometry outside the sketch: Convert Entities, Offset Entities, Intersection Curve.</summary>
public sealed class SketchLinkRelationTests
{
    private const int Offset = (int)swConstraintType_e.swConstraintType_OFFSETEDGE;
    private const int Use = (int)swConstraintType_e.swConstraintType_USEEDGE;
    private const int Intersection = (int)swConstraintType_e.swConstraintType_INTERSECTION;

    public interface ILine : SketchLine, SketchSegment;

    /// <summary>What a test changes between two reads.</summary>
    private sealed record Model
    {
        public double Width { get; init; } = 0.02;
        public double SourceWidth { get; init; } = 0.02;
        public int[] Status { get; init; } = [3];
        public string Entity { get; init; } = "Face of src<1>";
        public bool Group { get; init; } = true;
        public bool SourceLoaded { get; init; } = true;
        public bool Lines { get; init; } = true;
        public int Type { get; init; } = Offset;
        public int GroupType { get; init; } = Offset;
    }

    [Fact]
    public void A_converted_face_is_read_the_same_twice_and_says_what_was_not_reported()
    {
        var first = Read(new Model());

        Assert.Equal(first, Read(new Model()));
        Assert.Contains(first, row => row.EndsWith(LivePartStructure.NoEntitiesMarker, StringComparison.Ordinal));
                Assert.Contains(first, row => row.StartsWith("external-references|", StringComparison.Ordinal));
    }

    [Fact]
    public void Every_change_to_a_converted_face_is_seen()
    {
        var before = Read(new Model());

        Assert.NotEqual(before, Read(new Model { Width = 0.023 }));
                Assert.NotEqual(before, Read(new Model { Entity = "Face of other<1>" }));
        Assert.NotEqual(before, Read(new Model { Group = false }));        foreach (var status in new[]
                 {
                     swExternalReferenceStatus_e.swExternalReferenceBroken, swExternalReferenceStatus_e.swExternalReferenceLocked,
                     swExternalReferenceStatus_e.swExternalReferenceDangling,
                 })
            Assert.NotEqual(before, Read(new Model { Status = [(int)status] }));
    }

    // Whether the context assembly is open is the session's state, not the part's: a private copy opened alone must compare.
    [Fact]
    public void In_context_and_out_of_context_read_the_same()
    {
        Assert.Equal(Read(new Model()),
            Read(new Model { Status = [(int)swExternalReferenceStatus_e.swExternalReferenceOutOfContext] }));
    }

    // Seen on SolidWorks 2026: with the assembly closed or the referenced part suppressed, no definition entity and no component
    // path are reported.
    [Fact]
    public void Unloading_the_referenced_part_changes_nothing()
    {
        Assert.Equal(Read(new Model()), Read(new Model { SourceLoaded = false }));
    }

    [Theory]
    [InlineData(Offset, "|source|face|")]
    [InlineData(Use, "|source|edge|")]
    public void A_source_in_the_same_part_is_recorded_and_its_change_is_seen(int type, string marker)
    {
        var model = new Model { Type = type, Status = [], Group = false };

        Assert.Contains(Read(model), row => row.Contains(marker, StringComparison.Ordinal));
        Assert.NotEqual(Read(model), Read(model with { SourceWidth = 0.023 }));
    }

    [Theory]
    [InlineData(Use)]
    [InlineData(Intersection)]
    public void A_converted_edge_or_intersection_curve_records_its_reference_status(int type)
    {
        var model = new Model { Type = type, Group = false };

        Assert.NotEqual(Read(model), Read(model with { Status = [(int)swExternalReferenceStatus_e.swExternalReferenceBroken] }));
    }

    [Theory]
    [InlineData(Offset, false)]
    [InlineData(Use, true)]
    public void A_relation_without_entities_is_refused_unless_it_is_the_group_of_an_offset_edge_relation(int groupType, bool lines)
    {
        var error = Assert.Throws<IOException>(() => Read(new Model { GroupType = groupType, Lines = lines }));

        Assert.Contains("could not be verified", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_unread_relation_is_reported_as_a_limit_only_where_there_is_one()
    {
        Assert.Single(LivePartStructure.UnreadRelationGap(string.Join(",", Read(new Model()))));
        Assert.Empty(LivePartStructure.UnreadRelationGap(string.Join(",", Read(new Model { Group = false }))));
    }

    private static string[] Read(Model state)
    {
        var line = StandIn.Create<ILine>(("get_ConstructionGeometry", _ => false), ("GetID", _ => (int[])[1, 2]),
            ("GetStartPoint2", _ => Point(0, 0)), ("GetEndPoint2", _ => Point(state.Width, 0)));
        var surface = StandIn.Create<Surface>(("Identity", _ => 4001));
        var curve = StandIn.Create<Curve>(("Identity", _ => 3001), ("GetLength3", _ => state.SourceWidth));
        var edge = StandIn.Create<Edge>(("GetCurve", _ => curve),
            ("GetCurveParams2", _ => (double[])[0, 0, 0.01, state.SourceWidth, 0, 0.01, 0, state.SourceWidth]));
        var face = StandIn.Create<Face2>(("GetSurface", _ => surface), ("GetArea", _ => state.SourceWidth * 0.01),
            ("GetEdgeCount", _ => 1), ("GetBox", _ => (double[])[0, 0, 0.01, state.SourceWidth, 0.01, 0.01]));
        var relations = new List<object>();
        if (state.Lines)
            relations.Add(Relation(state.Type, [line], state.SourceLoaded ? [state.Type == Use ? edge : face, line] : [line]));
        if (state.Group || !state.Lines)
            relations.Add(Relation(state.GroupType, [], []));
        var manager = StandIn.Create<SketchRelationManager>(("GetRelations", _ => relations.ToArray()),
            ("GetRelationsCount", _ => relations.Count));
        var sketch = StandIn.Create<Sketch>(
            ("get_RelationManager", _ => manager),
            ("get_ModelToSketchTransform", _ => StandIn.Create<MathTransform>(
                ("get_ArrayData", _ => (double[])[1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0]))),
            ("GetSketchPoints2", _ => null), ("GetSketchSegments", _ => new object[] { line }),
            ("GetSketchBlockInstances", _ => null), ("GetSketchTextSegments", _ => null));
        var feature = StandIn.Create<Feature>(("get_Name", _ => "Sketch1"), ("GetSpecificFeature2", _ => sketch),
            ("ListExternalFileReferencesCount", _ => state.Status.Length),
            ("ListExternalFileReferences2", args =>
            {
                string[] Each(string value) => [.. state.Status.Select(_ => value)];
                args[0] = Each(@"C:\work\top.SLDASM");
                args[1] = Each(state.SourceLoaded ? @"C:\work\src.SLDPRT" : "");
                args[2] = Each("Sketch1");
                args[3] = Each("Convert Face");
                args[4] = state.Status;
                args[5] = Each(state.Entity);
                args[6] = Each("fol<1>");
                args[7] = 0;
                args[8] = "";
                return null;
            }));
        var rows = new List<string>();
        LivePartStructure.ReadSketch(feature, false, rows, CancellationToken.None);
        return [.. rows];
    }

    // Intersection Curve's definition entities are never asked for: SolidWorks answers that call with a server fault.
    private static SketchRelation Relation(int type, object[] entities, object[] definition) =>
        StandIn.Create<SketchRelation>(("GetRelationType", _ => type), ("get_Suppressed", _ => false),
            ("GetEntities", _ => entities.Length == 0 ? null : entities), ("GetEntitiesCount", _ => entities.Length),
            ("GetDefinitionEntities2", _ => type == Intersection ? throw new InvalidOperationException("server fault") : definition));

    private static SketchPoint Point(double x, double y) =>
        StandIn.Create<SketchPoint>(("get_X", _ => x), ("get_Y", _ => y), ("get_Z", _ => 0.0));
}
