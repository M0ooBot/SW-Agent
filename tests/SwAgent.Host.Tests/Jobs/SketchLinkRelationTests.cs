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

    public interface ILine : SketchLine, SketchSegment;

    /// <summary>What a test changes between two reads.</summary>
    private sealed record Model
    {
        public double Width { get; init; } = 0.02;
        public int Segments { get; init; } = 2;
        public int Relations { get; init; } = 2;
        public bool Group { get; init; } = true;
        public int GroupType { get; init; } = Offset;
        public int[] Status { get; init; } = [3];
    }

    [Fact]
    public void A_converted_face_is_read_the_same_twice_and_says_what_was_not_reported()
    {
        var first = Read(new Model());

        Assert.Equal(first, Read(new Model()));
        Assert.Contains(first, row => row.EndsWith(LivePartStructure.NoEntitiesMarker, StringComparison.Ordinal));    }

    [Fact]
    public void A_moved_source_a_deleted_segment_and_a_deleted_relation_are_seen()
    {
        var before = Read(new Model());

        // The converted segments follow their source.
        Assert.NotEqual(before, Read(new Model { Width = 0.023 }));
        Assert.NotEqual(before, Read(new Model { Segments = 1 }));
        Assert.NotEqual(before, Read(new Model { Relations = 1 }));
        Assert.NotEqual(before, Read(new Model { Group = false }));
    }

    [Theory]
    [InlineData(swExternalReferenceStatus_e.swExternalReferenceBroken)]
    [InlineData(swExternalReferenceStatus_e.swExternalReferenceLocked)]
    public void A_broken_or_locked_external_reference_is_seen(swExternalReferenceStatus_e status)
    {
        Assert.NotEqual(Read(new Model()), Read(new Model { Status = [(int)status] }));
    }

    // In and out of context follow which documents are open, and a suppressed source can leave a reference dangling.
    [Theory]
    [InlineData(swExternalReferenceStatus_e.swExternalReferenceOutOfContext)]
    [InlineData(swExternalReferenceStatus_e.swExternalReferenceDangling)]
    public void Other_states_of_an_external_reference_change_nothing(swExternalReferenceStatus_e status)
    {
        Assert.Equal(Read(new Model()), Read(new Model { Status = [(int)status] }));
    }

    [Theory]
    [InlineData(Offset, 0)]
    [InlineData(Use, 2)]
    [InlineData((int)swConstraintType_e.swConstraintType_INTERSECTION, 2)]
    [InlineData((int)swConstraintType_e.swConstraintType_COINCIDENT, 2)]
    public void A_relation_without_entities_is_refused_unless_it_is_the_group_of_an_offset_edge_relation(int groupType, int relations)
    {
        var error = Assert.Throws<IOException>(() => Read(new Model { GroupType = groupType, Relations = relations }));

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
        ILine Line(int id) => StandIn.Create<ILine>(("get_ConstructionGeometry", _ => false), ("GetID", _ => (int[])[1, id]),
            ("GetStartPoint2", _ => Point(0, id * 0.01)), ("GetEndPoint2", _ => Point(state.Width, id * 0.01)));
        var lines = Enumerable.Range(1, state.Segments).Select(Line).ToArray();
        var relations = lines.Take(state.Relations).Select(line => Relation(Offset, [line])).ToList();
        if (state.Group)
            relations.Add(Relation(state.GroupType, []));
        var manager = StandIn.Create<SketchRelationManager>(("GetRelations", _ => relations.ToArray()),
            ("GetRelationsCount", _ => relations.Count));
        var sketch = StandIn.Create<Sketch>(
            ("get_RelationManager", _ => manager),
            ("get_ModelToSketchTransform", _ => StandIn.Create<MathTransform>(
                ("get_ArrayData", _ => (double[])[1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0]))),
            ("GetSketchPoints2", _ => null), ("GetSketchSegments", _ => lines.Cast<object>().ToArray()),
            ("GetSketchBlockInstances", _ => null), ("GetSketchTextSegments", _ => null));
        var feature = StandIn.Create<Feature>(("get_Name", _ => "Sketch1"), ("GetSpecificFeature2", _ => sketch),
            ("ListExternalFileReferencesCount", _ => state.Status.Length),
            ("ListExternalFileReferences2", args =>
            {
                args[4] = state.Status;
                (args[7], args[8]) = (0, "");
                return null;
            }));
        var rows = new List<string>();
        LivePartStructure.ReadSketch(feature, false, rows, CancellationToken.None);
        return [.. rows];
    }

    private static SketchRelation Relation(int type, object[] entities) =>
        StandIn.Create<SketchRelation>(("GetRelationType", _ => type), ("get_Suppressed", _ => false),
            ("GetEntities", _ => entities.Length == 0 ? null : entities), ("GetEntitiesCount", _ => entities.Length));

    private static SketchPoint Point(double x, double y) =>
        StandIn.Create<SketchPoint>(("get_X", _ => x), ("get_Y", _ => y), ("get_Z", _ => 0.0));
}
