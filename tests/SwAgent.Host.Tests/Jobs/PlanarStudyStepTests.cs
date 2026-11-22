using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class PlanarStudyStepTests
{
    [Fact]
    public void The_step_topology_and_native_regions_agree_in_the_registered_aircraft_frame()
    {
        var step = PlanarStudyStep.Read(RectangularStep());
        var datum = new StudyAircraftDatum("fixture", "firewall", StudyAircraftDatum.FirewallBox, [24, 6, 7]);
        var input = new StudyVariantInput(JobId.New(), new string('A', 64), "child.sldprt", .034, datum,
            StudyVariantInput.SupportedRegions);
        var native = StudyVariantGeometry.Measure(Sample(), datum, .034);
        var mapped = StudyVariantGeometry.Verify(step, native, input);

        Assert.Equal(34, step.Depth);
        Assert.Equal([24d, 6d, 7d], step.Datum);
        Assert.Equal([0d, 34d, 20d, -20d], mapped.Select(row => row.Locator.OffsetMm));
        Assert.All(mapped, row => Assert.Equal("Boss-Extrude1", row.FeatureName));
    }

    [Fact]
    public void The_step_must_have_exactly_one_closed_solid_and_all_unique_rectangular_regions()
    {
        var original = RectangularStep();
        Assert.Throws<IOException>(() => PlanarStudyStep.Read(original.Replace("ADVANCED_FACE", "FACE_SURFACE", StringComparison.Ordinal)));
        Assert.Throws<IOException>(() => PlanarStudyStep.Read(original.Replace(".MILLI.", "$", StringComparison.Ordinal)));
        var duplicate = original.Split('\n').First(line => line.Contains("ADVANCED_FACE", StringComparison.Ordinal));
        var extraFace = "#999=" + duplicate.Split('=')[1] + "\n";
        Assert.Throws<IOException>(() => PlanarStudyStep.Read(original.Insert(original.LastIndexOf("ENDSEC;", StringComparison.Ordinal), extraFace)));
    }

    [Fact]
    public void Reversed_faces_and_edges_malformed_flags_and_mixed_length_units_are_refused()
    {
        AssertMalformedTopology(RectangularStep());
    }

    [Theory]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("1E999")]
    [InlineData("1,2")]
    public void Step_line_requires_a_positive_finite_vector_magnitude(string magnitude)
    {
        Assert.Throws<IOException>(() => PlanarStudyStep.Read(RectangularStep(magnitude)));
    }

    [Fact]
    public void An_arbitrary_positive_vector_magnitude_keeps_the_same_line_geometry()
    {
        Assert.Equal(34, PlanarStudyStep.Read(RectangularStep("2.5E-2")).Depth);
    }

    internal static void AssertMalformedTopology(string original)
    {
        Assert.Throws<IOException>(() => PlanarStudyStep.Read(Flip("ADVANCED_FACE", original)));
        Assert.Throws<IOException>(() => PlanarStudyStep.Read(Flip("EDGE_CURVE", original)));
        Assert.Throws<IOException>(() => PlanarStudyStep.Read(ChangeSense("ORIENTED_EDGE", original, ".U.")));
        Assert.Throws<IOException>(() => PlanarStudyStep.Read(ChangeSense("FACE_OUTER_BOUND", original, "")));
        var mixed = new Regex(@"(GLOBAL_UNIT_ASSIGNED_CONTEXT\s*\(\s*\(\s*#[0-9]+)", RegexOptions.CultureInvariant)
            .Replace(original, "$1,#999", count: 1);
        mixed = mixed.Insert(mixed.LastIndexOf("ENDSEC;", StringComparison.Ordinal),
            "#999=(LENGTH_UNIT() NAMED_UNIT(*) SI_UNIT($,.METRE.));\n");
        Assert.Throws<IOException>(() => PlanarStudyStep.Read(mixed));

        static string Flip(string entity, string step)
        {
            var sense = Regex.Match(step, Regex.Escape(entity) + @"\s*\([^;]+,(\s*\.([TF])\.)", RegexOptions.CultureInvariant);
            return ChangeSense(entity, step, sense.Groups[2].Value == "T" ? ".F." : ".T.");
        }

        static string ChangeSense(string entity, string step, string replacement)
        {
            var matcher = new Regex("(" + Regex.Escape(entity) + @"\s*\([^;]+),\s*\.[TF]\.\s*\)", RegexOptions.CultureInvariant);
            Assert.Matches(matcher, step);
            return matcher.Replace(step, match => match.Groups[1].Value + (replacement == "" ? ")" : "," + replacement + ")"), count: 1);
        }
    }

    [Fact]
    public void Native_face_aliases_and_an_incorrect_datum_are_refused()
    {
        var datum = new StudyAircraftDatum("fixture", "firewall", StudyAircraftDatum.FirewallBox, [24, 6, 7]);
        Assert.Throws<IOException>(() => StudyVariantGeometry.Measure(Sample(), datum with { OriginMm = [0, 0, 0] }, .034));
        var sample = Sample();
        sample["faces"]![1]!["faceReference"] = "face-0";
        Assert.Throws<IOException>(() => StudyVariantGeometry.Measure(sample, datum, .034));
    }

    internal static JsonObject Sample()
    {
        var entries = new JsonArray();
        for (var axis = 0; axis < 3; axis++)
        {
            for (var side = 0; side < 2; side++)
            {
                var face = 2 * axis + side;
                var normal = new double[3];
                normal[axis] = 1;
                var point = new double[3];
                point[axis] = (side == 0 ? Lower[axis] : Upper[axis]) / 1000d;
                var area = axis switch { 0 => .00068, 1 => .00136, _ => .0008 };
                entries.Add(new JsonObject
                {
                    ["normal"] = new JsonArray(normal.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()),
                    ["pointMetres"] = new JsonArray(point.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()),
                    ["areaSquareMetres"] = area,
                    ["faceReference"] = $"face-{face}",
                    ["featureReference"] = "extrusion",
                    ["featureName"] = "Boss-Extrude1",
                    ["featureType"] = "Extrusion",
                });
            }
        }
        return new JsonObject { ["faces"] = entries };
    }

    private static readonly int[] Lower = [4, -4, 7];
    private static readonly int[] Upper = [44, 16, 41];

    internal static string RectangularStep(string magnitude = "1")
    {
        var entries = new StringBuilder("ISO-10303-21;\nHEADER;\nFILE_NAME('SwSTEP 2.0');\nENDSEC;\nDATA;\n");
        var seq = 0;
        var points = Enumerable.Range(0, 8).Select(MakeCorner).ToArray();
        var vertices = points.Select(point => Add($"VERTEX_POINT('',{point})")).ToArray();
        var references = new Dictionary<(int, int), string>();
        // Each loop winds outwards, using bit 0 = X, bit 1 = Y, bit 2 = Z.
        int[][] loops = [[0,4,6,2], [1,3,7,5], [0,1,5,4], [2,6,7,3], [0,2,3,1], [4,5,7,6]];
        var faces = loops.Select((loop, index) => Face(loop, index / 2, index % 2 == 1)).ToArray();
        var shell = Add($"CLOSED_SHELL('',({string.Join(',', faces)}))");
        var solid = Add($"MANIFOLD_SOLID_BREP('',{shell})");
        var origin = Add("CARTESIAN_POINT('',(0,0,0))");
        var frame = Add($"AXIS2_PLACEMENT_3D('',{origin},{Direction(2)},{Direction(0)})");
        var units = Add("( LENGTH_UNIT ( ) NAMED_UNIT ( * ) SI_UNIT ( .MILLI., .METRE. ) )");
        var context = Add($"(GEOMETRIC_REPRESENTATION_CONTEXT(3) GLOBAL_UNIT_ASSIGNED_CONTEXT(({units})))");
        var representation = Add($"ADVANCED_BREP_SHAPE_REPRESENTATION('',({solid},{frame}),{context})");
        var product = Add("PRODUCT_DEFINITION_SHAPE('','',*)");
        Add($"SHAPE_DEFINITION_REPRESENTATION({product},{representation})");
        return entries.AppendLine("ENDSEC;").AppendLine("END-ISO-10303-21;").ToString();

        string MakeCorner(int bits)
        {
            var coordinates = Enumerable.Range(0, 3).Select(axis => (bits & (1 << axis)) == 0 ? Lower[axis] : Upper[axis]);
            return Add($"CARTESIAN_POINT('',({string.Join(',', coordinates)}))");
        }

        string Direction(int axis) => Add($"DIRECTION('',({string.Join(',', Enumerable.Range(0, 3).Select(i => i == axis ? 1 : 0))}))");

        string Face(int[] loop, int axis, bool far)
        {
            var oriented = loop.Select((corner, i) => Edge(corner, loop[(i + 1) % 4])).ToArray();
            var loopRef = Add($"EDGE_LOOP('',({string.Join(',', oriented)}))");
            var bound = Add($"FACE_OUTER_BOUND('',{loopRef},.T.)");
            var planeAxes = Add($"AXIS2_PLACEMENT_3D('',{points[loop[0]]},{Direction(axis)},{Direction((axis + 1) % 3)})");
            var plane = Add($"PLANE('',{planeAxes})");
            return Add($"ADVANCED_FACE('',({bound}),{plane},{(far ? ".T." : ".F.")})");
        }

        string Edge(int from, int to)
        {
            var key = (Math.Min(from, to), Math.Max(from, to));
            if (!references.TryGetValue(key, out var edge))
            {
                var axis = (from ^ to) switch { 1 => 0, 2 => 1, _ => 2 };
                var vector = Add($"VECTOR('',{Direction(axis)},{magnitude})");
                var line = Add($"LINE('',{points[key.Item1]},{vector})");
                edge = Add($"EDGE_CURVE('',{vertices[key.Item1]},{vertices[key.Item2]},{line},.T.)");
                references.Add(key, edge);
            }
            return Add($"ORIENTED_EDGE('',*,*,{edge},{(from < to ? ".T." : ".F.")})");
        }

        string Add(string statement)
        {
            var id = "#" + (++seq).ToString(CultureInfo.InvariantCulture);
            entries.Append(id).Append('=').Append(statement).AppendLine(";");
            return id;
        }
    }
}
