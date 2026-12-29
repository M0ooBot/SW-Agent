using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Jobs;
using SwAgent.Host.Tests.Support;
using SwAgent.Host.Verification;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>SPEC/12: a protected part's sketch read from SolidWorks' arrays, and object by object where they do not cover it.</summary>
public sealed class SketchArrayReadTests
{
    [Fact]
    public void The_arrays_cover_lines_arcs_circles_and_user_points_without_a_coordinate_read_per_object()
    {
        var sketch = new Fixture();

        var rows = sketch.Read(arrays: true);

        Assert.Equal(0, sketch.ObjectReads);
        Assert.Equal(rows, sketch.Read(arrays: true));
        Assert.Equal(["sketch|Sketch1"], rows[..1]);
        Assert.Equal(["0.01|0.01|0", "0.01|0|0", "0.03|0|0", "0.05|0.05|0", "0|0|0"], rows[2..7]);
        Assert.Equal(["ends|False|0|0|0|0.01|0|0", "curve|False|0.01|0|0|0.01|0.01|0|0|0|0|1",
            "curve|False|0.03|0|0|0.035|0|0|0.035|0|0|1"], rows[7..]);

        // The reader it can replace still reads each object.
        Assert.NotEqual(0, sketch.Also(() => sketch.Read(arrays: false)));
    }

    // -1e-17 is another value to the stand-in's own point count, so only the exact negative zero can share a point here.
    [Fact]
    public void A_shared_end_point_or_a_circle_seam_that_flips_the_sign_of_zero_stays_in_the_arrays()
    {
        var plain = new Fixture { LinesOnly = true };
        plain.Lines.Add((0.01, 0, 0.02, 0.02, false));
        var signed = new Fixture { LinesOnly = true };
        signed.Lines.Add((0.01, -0.0, 0.02, 0.02, false));

        Assert.Equal(plain.Read(arrays: true), signed.Read(arrays: true));
        Assert.Equal(0, signed.ObjectReads);

        var seam = new Fixture { CircleEndY = -0.0 };
        Assert.Equal(new Fixture().Read(arrays: true), seam.Read(arrays: true));
        Assert.Equal(0, seam.ObjectReads);
    }

    [Theory]
    [InlineData("coordinate")]
    [InlineData("radius")]
    [InlineData("direction")]
    [InlineData("construction")]
    [InlineData("arc construction")]
    [InlineData("user point")]
    [InlineData("added")]
    [InlineData("relation")]
    public void A_change_is_still_seen(string change)
    {
        var before = new Fixture().Read(arrays: true);
        var sketch = new Fixture();

        switch (change)
        {
            case "coordinate":
                sketch.Lines[0] = (0, 0, 0.01, 1e-9, false);
                break;
            case "radius":
                sketch.CircleRadius = 0.0051;
                break;
            case "direction":
                sketch.Direction = -1;
                break;
            case "construction":
                sketch.Lines[0] = sketch.Lines[0] with { Construction = true };
                break;
            case "arc construction":
                sketch.ArcConstruction = true;
                break;
            case "user point":
                sketch.UserPoint = (0.05, 0.0501);
                break;
            case "added":
                sketch.Lines.Add((0.02, 0.02, 0.04, 0.02, false));
                break;
            default:
                sketch.Related = true;
                break;
        }

        Assert.NotEqual(before, sketch.Read(arrays: true));
    }

    // The flags come in the order of the segments and the geometry in the arrays' own, and nothing says those agree. Here the
    // flag moves from the first entity to the second while SolidWorks lists the construction one last both times: the flags
    // listed, [false, true], and the geometry are the same before and after.
    [Theory]
    [InlineData("lines")]
    [InlineData("circles")]
    public void A_flag_moved_between_two_entities_of_one_kind_is_seen_whatever_order_the_segments_come_in(string kind)
    {
        Fixture Sketch(bool onFirst)
        {
            var sketch = new Fixture { ConstructionLast = true };
            if (kind == "lines")
            {
                sketch.Lines[0] = sketch.Lines[0] with { Construction = onFirst };
                sketch.Lines.Add((0.02, 0.02, 0.04, 0.02, !onFirst));
            }
            else
            {
                sketch.CircleConstruction = onFirst;
                sketch.SecondCircle = !onFirst;
            }

            return sketch;
        }

        var before = Sketch(onFirst: true).Read(arrays: true);
        var after = Sketch(onFirst: false).Read(arrays: true);

        Assert.NotEqual(before, after);
        // Such a sketch is read object by object.
        Assert.Equal(Sketch(onFirst: true).Read(arrays: false), before);
    }

    [Fact]
    public void The_order_of_the_arrays_does_not_matter()
    {
        var one = new Fixture();
        var other = new Fixture();
        one.Lines.Add((0.02, 0.02, 0.04, 0.02, false));
        other.Lines.Insert(0, (0.02, 0.02, 0.04, 0.02, false));

        Assert.Equal(one.Read(arrays: true), other.Read(arrays: true));
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void Only_a_saved_part_without_in_context_references_is_read_from_the_arrays(bool dirty, bool inContext, bool arrays)
    {
        using (CheaperReads.Use(CheaperRead.None))
            Assert.False(AgentWriteAct.ReadsSketchArrays(dirty, inContext));
        using var use = CheaperReads.Use(CheaperRead.SketchArrays);

        Assert.Equal(arrays, AgentWriteAct.ReadsSketchArrays(dirty, inContext));
    }

    [Theory]
    [InlineData("orphan point")]
    [InlineData("count")]
    [InlineData("short array")]
    [InlineData("3D")]
    public void A_sketch_the_arrays_do_not_cover_is_read_as_before(string reason)
    {
        var sketch = new Fixture { ExtraPoint = reason == "orphan point", LineCountOff = reason == "count",
            ShortArray = reason == "short array", Is3D = reason == "3D" };
        // A 3D sketch holds no arcs this reader accepts.
        if (sketch.Is3D)
            sketch.LinesOnly = true;

        Assert.Equal(sketch.Read(arrays: false), sketch.Read(arrays: true));
    }

    [Fact]
    public void A_difference_in_the_array_rows_is_named_by_its_field()
    {
        var before = new Fixture().Read(arrays: true);
        var sketch = new Fixture();
        sketch.Lines[0] = sketch.Lines[0] with { Construction = true };
        static string Content(string[] rows) => JsonSerializer.Serialize(new { Structure = new { Sketches = rows } });

        var difference = AgentDocuments.FirstContentDifference(Content(before), Content(sketch.Read(arrays: true)));

        Assert.Contains("(line): construction flag differs", difference, StringComparison.Ordinal);
    }

#if DEBUG
    [Fact]
    public void The_comparison_reads_a_covered_sketch_both_ways_and_names_what_differs()
    {
        var same = new Fixture();
        var other = new Fixture { ArrayNudge = 1e-6 };
        // A start no other entity shares, so the moved value still leaves every point accounted for.
        same.Lines[0] = other.Lines[0] = (0.02, 0.02, 0.01, 0, false);

        Assert.Empty(Report(same).Differences);
        var differing = Report(other);

        Assert.Equal(["Sketch1"], differing.ByArray);
        Assert.Contains(differing.Differences, difference => difference.Contains("the arrays do not hold the line", StringComparison.Ordinal));
        Assert.Contains(differing.Differences, difference => difference.Contains("only the arrays hold a line", StringComparison.Ordinal));

        static LivePartStructure.ArraySketchReport Report(Fixture sketch)
        {
            var report = LivePartStructure.ArrayReport = new();
            try
            {
                _ = sketch.Read(arrays: true);
                return report;
            }
            finally { LivePartStructure.ArrayReport = null; }
        }
    }
#endif

    // A line, an arc, a circle and a user point, in sketch coordinates.
    private sealed class Fixture
    {
        private static readonly bool[] NotSuppressed = [false];
        private static readonly int[] PointId = [0, 1];
        private static readonly double[] Identity = [1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0];

        internal List<(double X1, double Y1, double X2, double Y2, bool Construction)> Lines { get; } = [(0, 0, 0.01, 0, false)];
        internal double CircleRadius { get; set; } = 0.005;
        internal int Direction { get; set; } = 1;
        internal bool ArcConstruction { get; set; }
        internal bool CircleConstruction { get; set; }
        /// <summary>A second circle, with this construction flag.</summary>
        internal bool? SecondCircle { get; set; }
        /// <summary>SolidWorks lists the construction segments after the others; the arrays keep their order.</summary>
        internal bool ConstructionLast { get; init; }
        internal (double X, double Y) UserPoint { get; set; } = (0.05, 0.05);
        internal bool Related { get; set; }
        internal bool ExtraPoint { get; init; }
        internal bool LineCountOff { get; init; }
        internal bool ShortArray { get; init; }
        internal bool Is3D { get; init; }
        internal bool LinesOnly { get; set; }
        internal double ArrayNudge { get; init; }
        /// <summary>The Y the arrays report where the full circle ends; it starts at zero.</summary>
        internal double CircleEndY { get; init; }

        /// <summary>Coordinates read one object at a time.</summary>
        internal int ObjectReads { get; private set; }

        internal int Also(Action read)
        {
            var before = ObjectReads;
            read();
            return ObjectReads - before;
        }

        internal string[] Read(bool arrays)
        {
            var type = Is3D ? "3DProfileFeature" : "ProfileFeature";
            var feature = StandIn.Create<Feature>(("get_Name", _ => "Sketch1"), ("GetTypeName2", _ => type),
                ("IsSuppressed2", _ => NotSuppressed), ("GetSpecificFeature2", _ => Sketch()), ("GetFirstSubFeature", _ => null),
                ("GetNextFeature", _ => null));
            var model = StandIn.Create<ModelDoc2>(("FirstFeature", _ => feature));
            return LivePartStructure.Capture(model, CancellationToken.None, compareRelations: true, sketchArrays: arrays).Sketches;
        }

        private Sketch Sketch()
        {
            var points = new List<(double X, double Y)>();
            var segments = new List<object>();
            var lineData = new List<double>();
            var arcData = new List<double>();
            foreach (var line in Lines)
            {
                points.AddRange([(line.X1, line.Y1), (line.X2, line.Y2)]);
                segments.Add(StandIn.Create<ILine>(("GetStartPoint2", _ => Point(line.X1, line.Y1)),
                    ("GetEndPoint2", _ => Point(line.X2, line.Y2)), ("GetType", _ => (int)swSketchSegments_e.swSketchLINE),
                    ("get_ConstructionGeometry", _ => line.Construction)));
                lineData.AddRange([0, 0, 0, 0, 0, 0, line.X1 + ArrayNudge, line.Y1, 0, line.X2, line.Y2, 0]);
            }

            if (!LinesOnly)
            {
                Arc((0.01, 0), (0.01, 0.01), (0, 0), ArcConstruction, circle: false);
                Arc((0.03, 0), (0.03 + CircleRadius, 0), (0.03 + CircleRadius, 0), CircleConstruction, circle: true);
                if (SecondCircle is { } second)
                    Arc((0.06, 0), (0.065, 0), (0.065, 0), second, circle: true);
            }

            if (ConstructionLast)
                segments = [.. segments.OrderBy(segment => ((SketchSegment)segment).ConstructionGeometry)];

            points.Add(UserPoint);
            var user = new double[] { 0, 0, 0, 0, 0, UserPoint.X, UserPoint.Y, 0 };
            if (ExtraPoint)
                points.Add((0.07, 0.07));
            var distinct = points.Distinct().ToArray();
            var relations = Related
                ? new object[] { StandIn.Create<SketchRelation>(("GetRelationType", _ => 4), ("get_Suppressed", _ => false),
                    ("GetEntities", _ => new object[] { Point(0, 0, id: true) }), ("GetEntitiesCount", _ => 1)) }
                : [];
            var manager = StandIn.Create<SketchRelationManager>(("GetRelations", _ => relations),
                ("GetRelationsCount", _ => relations.Length));
            var lineValues = ShortArray ? lineData[..^1].ToArray() : lineData.ToArray();
            return StandIn.Create<Sketch>(("get_RelationManager", _ => manager),
                ("get_ModelToSketchTransform", _ => StandIn.Create<MathTransform>(("get_ArrayData", _ => Identity))),
                ("GetSketchPoints2", _ => distinct.Select(point => (object)Point(point.X, point.Y)).ToArray()),
                ("GetSketchPointsCount2", _ => distinct.Length), ("GetSketchSegments", _ => segments.ToArray()),
                ("GetSketchBlockInstances", _ => null), ("GetSketchTextSegments", _ => null),
                ("GetLineCount2", _ => Lines.Count + (LineCountOff ? 1 : 0)), ("GetArcCount", _ => arcData.Count / 16),
                ("GetUserPointsCount", _ => 1), ("GetLines2", _ => lineValues), ("GetArcs2", _ => arcData.ToArray()),
                ("GetUserPoints2", _ => user));

            void Arc((double X, double Y) center, (double X, double Y) start, (double X, double Y) end, bool construction, bool circle)
            {
                points.Add(center);
                if (!circle)
                    points.AddRange([start, end]);
                var radius = Math.Sqrt(Math.Pow(start.X - center.X, 2) + Math.Pow(start.Y - center.Y, 2));
                segments.Add(StandIn.Create<IArc>(("IsCircle", _ => circle ? 1 : 0), ("GetCenterPoint2", _ => Point(center.X, center.Y)),
                    ("GetRadius", _ => radius), ("GetRotationDir", _ => Direction), ("GetStartPoint2", _ => Point(start.X, start.Y)),
                    ("GetEndPoint2", _ => Point(end.X, end.Y)), ("GetType", _ => (int)swSketchSegments_e.swSketchARC),
                    ("get_ConstructionGeometry", _ => construction)));
                arcData.AddRange([0, 0, 0, 0, 0, 0, start.X, start.Y, 0, end.X, circle ? CircleEndY : end.Y, 0, center.X, center.Y, 0,
                    Direction]);
            }
        }

        private SketchPoint Point(double x, double y, bool id = false) => StandIn.Create<SketchPoint>(
            ("get_X", _ =>
            {
                ObjectReads += id ? 0 : 1;
                return x;
            }), ("get_Y", _ => y), ("get_Z", _ => 0d), ("GetID", _ => PointId));
    }

    public interface ILine : SketchSegment, SketchLine;

    public interface IArc : SketchSegment, SketchArc;
}
