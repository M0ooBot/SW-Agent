using System.Globalization;
using System.Text.RegularExpressions;

namespace SwAgent.Host.Jobs;

/// <summary>Reads the bounded single-solid planar STEP B-rep profile produced by the qualified export.</summary>
internal static partial class PlanarStudyStep
{
    internal const long MaximumBytes = 512 * 1024;
    internal const double CoordinateToleranceMm = 0.0001;

    internal sealed record Face(int Axis, double Offset, double Area, double[][] Corners, int OutwardSign);

    internal static Box Read(string step)
    {
        var dataStart = step.IndexOf("\nDATA;", StringComparison.Ordinal);
        var dataEnd = step.LastIndexOf("ENDSEC;", StringComparison.Ordinal);
        Require(step.StartsWith("ISO-10303-21;", StringComparison.Ordinal) &&
            step.TrimEnd().EndsWith("END-ISO-10303-21;", StringComparison.Ordinal) && dataStart >= 0 && dataEnd > dataStart &&
            step.Contains("SwSTEP 2.0", StringComparison.Ordinal), "Unsupported STEP container.");

        var records = new Dictionary<string, string>(StringComparer.Ordinal);
        var data = step[(dataStart + "\nDATA;".Length)..dataEnd];
        foreach (var statement in data.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var row = Entity().Match(statement);
            Require(row.Success && records.TryAdd(row.Groups[1].Value, row.Groups[2].Value),
                "Invalid, repeated or unsupported STEP entity.");
        }

        var shape = One("ADVANCED_BREP_SHAPE_REPRESENTATION");
        var binding = One("SHAPE_DEFINITION_REPRESENTATION");
        Require(Refs(records[binding]) is [_, var represented] && represented == shape &&
            !records.Values.Any(record => record.Contains("REPRESENTATION_RELATIONSHIP", StringComparison.Ordinal) ||
                record.Contains("MAPPED_ITEM", StringComparison.Ordinal)), "Unsupported STEP representation or placement.");
        var shapeReferences = Refs(records[shape]);
        Require(shapeReferences.Length == 3, "Missing solid, placement or units in STEP representation.");
        var solid = shapeReferences[0];
        var placement = shapeReferences[1];
        var context = Entry(shapeReferences[2], "(");
        var unitAssignment = GlobalUnits().Matches(context);
        var lengthUnits = records.Where(row => LengthUnit().IsMatch(row.Value)).ToArray();
        Require(unitAssignment.Count == 1 && lengthUnits is [var lengthUnit] &&
            MillimetreUnit().IsMatch(lengthUnit.Value) &&
            Refs(unitAssignment[0].Groups[1].Value).Count(reference => reference == lengthUnit.Key) == 1,
            "STEP representation must declare exactly one unambiguous millimetre length unit.");
        var frame = Refs(Entry(placement, "AXIS2_PLACEMENT_3D"));
        Require(frame.Length == 3 && Coordinates(Point(frame[0]), [0, 0, 0]) &&
            Coordinates(Vector(frame[1]), [0, 0, 1]) && Coordinates(Vector(frame[2]), [1, 0, 0]),
            "STEP uses an unsupported coordinate placement.");
        Require(solid == One("MANIFOLD_SOLID_BREP"), "STEP does not identify exactly one solid.");
        var shell = Refs(Entry(solid, "MANIFOLD_SOLID_BREP")).Single();
        Require(shell == One("CLOSED_SHELL"), "STEP solid does not identify exactly one closed shell.");
        var faceIds = Refs(records[shell]);
        Require(faceIds.Length == 6 && faceIds.Distinct().Count() == 6 && All("ADVANCED_FACE").ToHashSet().SetEquals(faceIds),
            "STEP is missing rectangular solid regions or contains ambiguous/split faces.");

        var edges = new Dictionary<string, (int Count, int Sense)>(StringComparer.Ordinal);
        var cornerIds = new HashSet<string>(StringComparer.Ordinal);
        var faces = faceIds.Select(ReadFace).ToArray();
        Require(edges.Count == 12 && edges.Values.All(edge => edge == (2, 0)) && cornerIds.Count == 8,
            "STEP faces do not form a consistently oriented closed rectangular shell.");
        return Box.Measure(faces);

        Face ReadFace(string faceId)
        {
            var statement = Entry(faceId, "ADVANCED_FACE");
            var face = Refs(statement);
            Require(face.Length == 2, "STEP planar face has missing or multiple bounds.");
            var bound = Entry(face[0], "FACE_OUTER_BOUND");
            var loop = Refs(Entry(Refs(bound).Single(), "EDGE_LOOP"));
            Require(loop.Length == 4 && loop.Distinct().Count() == 4, "STEP face does not have four distinct line edges.");
            var plane = Refs(Entry(face[1], "PLANE")).Single();
            var axes = Refs(Entry(plane, "AXIS2_PLACEMENT_3D"));
            Require(axes.Length == 3, "STEP planar face lacks its supporting placement.");
            var point = Point(axes[0]);
            var direction = Vector(axes[1]);
            var axis = Axis(direction);
            Require(axis >= 0 && Axis(Vector(axes[2])) is var tangent && tangent >= 0 && tangent != axis,
                "STEP face has a noncanonical plane or invalid reference direction.");

            var boundSense = Sense(bound);
            var faceSense = Sense(statement);
            var oriented = loop.Select(id => ReadEdge(id, boundSense)).ToArray();
            Require(oriented.Select((edge, i) => edge.End == oriented[(i + 1) % oriented.Length].Start).All(closed => closed),
                "STEP face boundary is open.");
            var points = oriented.Select(edge => Vertex(edge.Start)).ToArray();
            var sideAxes = Enumerable.Range(0, 3).Where(i => i != axis).ToArray();
            var area = 1d;
            Require(points.All(vertex => Near(vertex[axis], point[axis])), "STEP boundary leaves its supporting plane.");
            foreach (var side in sideAxes)
            {
                var min = points.Min(vertex => vertex[side]);
                var max = points.Max(vertex => vertex[side]);
                Require(max - min > CoordinateToleranceMm && points.All(vertex => Near(vertex[side], min) || Near(vertex[side], max)),
                    "STEP face is not rectangular.");
                area *= max - min;
            }
            Require(points.Select(vertex => (Near(vertex[sideAxes[0]], points.Min(p => p[sideAxes[0]])),
                Near(vertex[sideAxes[1]], points.Min(p => p[sideAxes[1]])))).Distinct().Count() == 4 &&
                double.IsFinite(area), "STEP face corners are not distinct.");
            var a = sideAxes[0];
            var b = sideAxes[1];
            var first = points[1];
            var second = points[2];
            var origin = points[0];
            var signedArea = ((first[a] - origin[a]) * (second[b] - first[b]) -
                (first[b] - origin[b]) * (second[a] - first[a])) * (axis == 1 ? -1 : 1);
            Require(Near(Math.Abs(signedArea), area) &&
                (signedArea * direction[axis] > 0) == (boundSense == faceSense),
                "STEP face orientation disagrees with its boundary or supporting plane.");
            return new Face(axis, point[axis], area, points, Math.Sign(direction[axis]) * (faceSense ? 1 : -1));
        }

        (string Start, string End) ReadEdge(string id, bool boundSense)
        {
            var statement = Entry(id, "ORIENTED_EDGE");
            var edgeId = Refs(statement).Single();
            var forward = Sense(statement);
            var (count, sense) = edges.GetValueOrDefault(edgeId);
            edges[edgeId] = (count + 1, sense + (forward == boundSense ? 1 : -1));
            var curve = Entry(edgeId, "EDGE_CURVE");
            var curveSense = Sense(curve);
            var edge = Refs(curve);
            Require(edge.Length == 3 && edge[0] != edge[1], "STEP edge lacks distinct vertices or a line.");
            var line = Refs(Entry(edge[2], "LINE"));
            Require(line.Length == 2, "STEP edge lacks an exact line placement.");
            var position = Point(line[0]);
            var vector = LineVector().Match(Quoted().Replace(Entry(line[1], "VECTOR"), "''"));
            Require(vector.Success &&
                double.TryParse(vector.Groups[2].ValueSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out var magnitude) &&
                double.IsFinite(magnitude) && magnitude > 0,
                "STEP edge vector must have a positive finite magnitude.");
            var direction = Vector(vector.Groups[1].Value);
            var axis = Axis(direction);
            Require(axis >= 0, "STEP edge is not parallel to a model axis.");
            var from = Vertex(edge[0]);
            var to = Vertex(edge[1]);
            Require(!Near(from[axis], to[axis]) && Enumerable.Range(0, 3).Where(i => i != axis)
                .All(i => Near(from[i], position[i]) && Near(to[i], position[i])), "STEP vertices do not lie on the edge line.");
            Require(((to[axis] - from[axis]) * direction[axis] > 0) == curveSense,
                "STEP edge orientation disagrees with its line direction.");
            return forward ? (edge[0], edge[1]) : (edge[1], edge[0]);
        }

        double[] Vertex(string id)
        {
            cornerIds.Add(id);
            return Point(Refs(Entry(id, "VERTEX_POINT")).Single());
        }

        string Entry(string id, string? type = null)
        {
            if (!records.TryGetValue(id, out var entry) || (type is not null && !IsType(entry, type)))
                throw new IOException($"Missing or unsupported STEP entity {id} ({type}).");
            return entry;
        }

        double[] Point(string id) => Triple(Entry(id, "CARTESIAN_POINT"));
        double[] Vector(string id) => Triple(Entry(id, "DIRECTION"));
        IEnumerable<string> All(string type) => records.Where(row => IsType(row.Value, type)).Select(row => row.Key);
        string One(string type) => All(type).ToArray() is [var entity] ? entity :
            throw new IOException($"Expected exactly one STEP {type} entity.");
    }

    internal sealed record Box(double[] Min, double[] Max, Face[] Faces)
    {
        internal double Depth => Max[2] - Min[2];

        internal double[] Datum => [Min[0] + (Max[0] - Min[0]) / 2, Min[1] + (Max[1] - Min[1]) / 2, Min[2]];

        private static (int Axis, bool Far) Region(string id) => id switch
        {
            "base-cap-near" => (2, false),
            "base-cap-far" => (2, true),
            "base-side-left" => (0, true),
            "base-side-right" => (0, false),
            _ => throw new IOException($"Unsupported required region '{id}'."),
        };

        internal Face Locate(string id)
        {
            var (axis, far) = Region(id);
            var offset = far ? Max[axis] : Min[axis];
            return Faces.Where(face => face.Axis == axis && Near(face.Offset, offset)).ToArray() is [var unique] ? unique :
                throw new IOException($"Required region '{id}' is missing or ambiguous in the STEP.");
        }

        internal static Box Measure(Face[] faces)
        {
            var corners = faces.SelectMany(face => face.Corners).ToArray();
            var min = Enumerable.Range(0, 3).Select(axis => corners.Min(point => point[axis])).ToArray();
            var max = Enumerable.Range(0, 3).Select(axis => corners.Max(point => point[axis])).ToArray();
            for (var axis = 0; axis < 3; axis++)
            {
                var lo = min[axis];
                var hi = max[axis];
                var pair = faces.Where(face => face.Axis == axis).OrderBy(face => face.Offset).ToArray();
                Require(pair.Length == 2 && hi - lo > CoordinateToleranceMm && Near(pair[0].Offset, lo) && Near(pair[1].Offset, hi),
                    "Missing or ambiguous opposing rectangular STEP regions.");
                Require(pair[0].OutwardSign == -1 && pair[1].OutwardSign == 1,
                    "STEP solid faces must be oriented outward.");
                Require(pair.SelectMany(face => face.Corners).All(point => Enumerable.Range(0, 3)
                    .All(index => Near(point[index], min[index]) || Near(point[index], max[index]))),
                    "STEP faces do not share rectangular solid corners.");
            }
            return new Box(min, max, faces);
        }
    }

    internal static bool Near(double a, double b) => Math.Abs(a - b) <= CoordinateToleranceMm;

    internal static bool Coordinates(IReadOnlyList<double> a, IReadOnlyList<double> b) =>
        a.Count == 3 && b.Count == 3 && Enumerable.Range(0, 3).All(axis => Near(a[axis], b[axis]));

    internal static int Axis(double[] direction)
    {
        var axis = Array.FindIndex(direction, value => Near(Math.Abs(value), 1));
        return axis >= 0 && Enumerable.Range(0, 3).All(i => i == axis || Near(direction[i], 0)) ? axis : -1;
    }

    internal static void Require(bool condition, string detail)
    {
        if (!condition)
            throw new IOException(detail);
    }

    private static bool IsType(string statement, string type) => statement.StartsWith(type, StringComparison.Ordinal) &&
        (type == "(" || statement[type.Length..].TrimStart().StartsWith('('));

    private static bool Sense(string statement)
    {
        var match = BooleanSense().Match(Quoted().Replace(statement, "''"));
        if (!match.Success)
            throw new IOException("STEP orientation flag must be an explicit .T. or .F.");
        return match.Groups[1].Value == "T";
    }

    private static string[] Refs(string statement) =>
        References().Matches(Quoted().Replace(statement, "''")).Select(match => match.Value).ToArray();

    private static double[] Triple(string statement)
    {
        var values = CoordinatesPattern().Match(statement);
        Require(values.Success, "STEP coordinate is missing.");
        var coordinates = values.Groups[1].Value.Split(',').Select(number =>
            double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed)
                ? parsed : throw new IOException("STEP contains an invalid coordinate.")).ToArray();
        Require(coordinates.Length == 3, "STEP coordinate must have three components.");
        return coordinates;
    }

    [GeneratedRegex(@"^(#[0-9]+)\s*=\s*([\s\S]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex Entity();
    [GeneratedRegex(@"^(?:ADVANCED_FACE\s*\(\s*''\s*,\s*\(\s*#[0-9]+\s*\)\s*,\s*#[0-9]+|FACE_OUTER_BOUND\s*\(\s*''\s*,\s*#[0-9]+|EDGE_CURVE\s*\(\s*''\s*,\s*#[0-9]+\s*,\s*#[0-9]+\s*,\s*#[0-9]+|ORIENTED_EDGE\s*\(\s*''\s*,\s*\*\s*,\s*\*\s*,\s*#[0-9]+)\s*,\s*\.([TF])\.\s*\)$", RegexOptions.CultureInvariant)]
    private static partial Regex BooleanSense();
    [GeneratedRegex(@"\bGLOBAL_UNIT_ASSIGNED_CONTEXT\s*\(\s*\(\s*((?:#[0-9]+\s*,\s*)*#[0-9]+)\s*\)\s*\)", RegexOptions.CultureInvariant)]
    private static partial Regex GlobalUnits();
    [GeneratedRegex(@"\bLENGTH_UNIT\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex LengthUnit();
    [GeneratedRegex(@"^\(\s*LENGTH_UNIT\s*\(\s*\)\s*NAMED_UNIT\s*\(\s*\*\s*\)\s*SI_UNIT\s*\(\s*\.MILLI\.\s*,\s*\.METRE\.\s*\)\s*\)$", RegexOptions.CultureInvariant)]
    private static partial Regex MillimetreUnit();
    [GeneratedRegex(@"#[0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex References();
    [GeneratedRegex(@"^VECTOR\s*\(\s*''\s*,\s*(#[0-9]+)\s*,\s*([+-]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[Ee][+-]?[0-9]+)?)\s*\)$", RegexOptions.CultureInvariant)]
    private static partial Regex LineVector();
    [GeneratedRegex(@"'(?:''|[^'])*'", RegexOptions.CultureInvariant)]
    private static partial Regex Quoted();
    [GeneratedRegex(@"\(([0-9Ee+.,\s-]+)\)\s*\)$", RegexOptions.CultureInvariant)]
    private static partial Regex CoordinatesPattern();
}
