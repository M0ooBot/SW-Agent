using SolidWorks.Interop.sldworks;

namespace SwAgent.Internal;

internal static partial class KitReader
{
    private const int FaceLimit = 500;
    private const int PlaneSurface = 4001;
    private const int CylinderSurface = 4002;
    private const double ParallelTolerance = 1e-12;

    public static FaceGeometryInfo Faces(SwPath path, FaceQuery? query)
    {
        query ??= new FaceQuery();
        var axis = ValidateFaceQuery(query);
        return WithSolidBodies(path, (_, bodies, configuration, cancel) =>
        {
            var result = new List<BodyFaceInfo>();
            long total = 0;
            for (var index = 0; index < bodies.Length; index++)
            {
                cancel.ThrowIfCancellationRequested();
                var body = (Body2)bodies[index]!;
                var cylinders = new List<CylindricalFaceInfo>();
                var planes = new List<PlanarFaceInfo>();
                var others = new SortedDictionary<int, int>();
                foreach (var face in BodyFaces(body, cancel))
                {
                    var surfaceObject = face.GetSurface();
                    try
                    {
                        if (surfaceObject is not Surface surface)
                            throw InvalidFace("surface");

                        var identity = surface.Identity();
                        var category = identity switch
                        {
                            PlaneSurface => FaceSurfaceTypes.Planar,
                            CylinderSurface => FaceSurfaceTypes.Cylindrical,
                            _ => FaceSurfaceTypes.Other,
                        };
                        if ((query.Surfaces & category) == 0)
                            continue;

                        var include = total < FaceLimit;
                        switch (category)
                        {
                            case FaceSurfaceTypes.Planar:
                                if (!TryReadPlane(face, surface, query, axis, include, planes))
                                    continue;
                                break;
                            case FaceSurfaceTypes.Cylindrical:
                                if (!TryReadCylinder(face, surface, query, axis, include, cylinders))
                                    continue;
                                break;
                            case FaceSurfaceTypes.Other:
                                if (include)
                                    others[identity] = others.GetValueOrDefault(identity) + 1;
                                break;
                        }
                        total++;
                    }
                    finally
                    {
                        ComObjects.Release(surfaceObject);
                    }
                }
                if (planes.Count + cylinders.Count + others.Count > 0)
                    result.Add(new BodyFaceInfo(index, cylinders.AsReadOnly(), planes.AsReadOnly(),
                        Array.AsReadOnly(others.Select(pair => new FaceSurfaceCount(pair.Key, pair.Value)).ToArray())));
            }
            return new FaceGeometryInfo(path, configuration, bodies.Length, total, total > FaceLimit, result.AsReadOnly());
        });
    }

    // Borrow each face for one iteration, including when measurement throws or is cancelled.
    private static IEnumerable<Face2> BodyFaces(Body2 body, CancellationToken cancel)
    {
        object? current = body.GetFirstFace();
        try
        {
            while (current is not null)
            {
                cancel.ThrowIfCancellationRequested();
                if (current is not Face2 face)
                    throw InvalidFace("face list");
                yield return face;
                var next = face.GetNextFace();
                ComObjects.Release(current);
                current = next;
            }
        }
        finally
        {
            ComObjects.Release(current);
        }
    }

    private static Direction3? ValidateFaceQuery(FaceQuery query)
    {
        if (query.Surfaces == 0 || (query.Surfaces & ~FaceSurfaceTypes.All) != 0)
            throw new KitArgumentException("Select one or more supported face surface categories.", nameof(query));
        if (query.MaxAxisDistanceMetres is { } distance && (!double.IsFinite(distance) || distance < 0) ||
            query.MaxAxisAngleDegrees is { } angle && (!double.IsFinite(angle) || angle is < 0 or > 90))
            throw new KitArgumentException("Axis limits must be finite, with distance at least zero and angle between 0 and 90 degrees.", nameof(query));
        if (query.Axis is null)
        {
            if (query.MaxAxisDistanceMetres is not null || query.MaxAxisAngleDegrees is not null)
                throw new KitArgumentException("Supply an axis when using axis limits.", nameof(query));
            return null;
        }

        if (query.Axis.OriginMetres is not { } point || !double.IsFinite(point.X) || !double.IsFinite(point.Y) || !double.IsFinite(point.Z) ||
            Normalize(query.Axis.Direction) is not { } axis)
            throw new KitArgumentException("The axis needs a finite origin and a finite, nonzero direction.", nameof(query));
        return axis;
    }

    private static bool TryReadPlane(Face2 face, Surface surface, FaceQuery query, Direction3? reference,
        bool include, List<PlanarFaceInfo> planes)
    {
        if (!include && query.MaxAxisDistanceMetres is null && query.MaxAxisAngleDegrees is null)
            return true;
        var parameters = FaceNumbers(surface.PlaneParams, 6, "plane parameters");
        var normal = Normalize(VectorAt(parameters, 0)) ?? throw InvalidFace("plane normal");
        if (face.FaceInSurfaceSense())
            normal = Scale(normal, -1);

        var origin = PointAt(parameters, 3);
        var signedDistance = Finite(Dot(Vector(origin), normal), "plane offset");
        double? distance = null;
        if (reference is not null)
        {
            var sine = Math.Abs(Dot(normal, reference));
            var angle = Degrees(Math.Asin(Math.Min(1, sine)));
            distance = sine <= ParallelTolerance
                ? Finite(Math.Abs(Dot(Between(query.Axis!.OriginMetres, origin), normal)), "plane distance")
                : 0;
            if (!MatchesAxis(query, distance.Value, angle))
                return false;
        }

        if (include)
        {
            var bounds = FaceNumbers(face.GetBox(), 6, "plane bounds");
            if (bounds[0] > bounds[3] || bounds[1] > bounds[4] || bounds[2] > bounds[5])
                throw InvalidFace("plane bounds");
            planes.Add(new PlanarFaceInfo(normal, signedDistance, FaceArea(face), PointAt(bounds, 0), PointAt(bounds, 3), distance));
        }
        return true;
    }

    private static bool TryReadCylinder(Face2 face, Surface surface, FaceQuery query, Direction3? reference,
        bool include, List<CylindricalFaceInfo> cylinders)
    {
        if (!include && query.MaxAxisDistanceMetres is null && query.MaxAxisAngleDegrees is null)
            return true;
        var parameters = FaceNumbers(surface.CylinderParams, 7, "cylinder parameters");
        var axisPoint = PointAt(parameters, 0);
        var axis = Normalize(VectorAt(parameters, 3)) ?? throw InvalidFace("cylinder axis");
        var radius = Positive(parameters[6], "cylinder radius");
        double? offset = null;
        double? angle = null;
        if (reference is not null)
        {
            var cross = Cross(reference, axis);
            var sine = Length(cross);
            var delta = Between(axisPoint, query.Axis!.OriginMetres);
            offset = Finite(sine <= ParallelTolerance
                ? Length(Cross(delta, axis))
                : Math.Abs(Dot(delta, Scale(cross, 1 / sine))), "cylinder axis offset");
            angle = Degrees(Math.Atan2(sine, Math.Abs(Dot(axis, reference))));
            if (!MatchesAxis(query, offset.Value, angle.Value))
                return false;
        }

        if (include)
        {
            // U is periodic around the axis. GetUVBounds preserves a span crossing the seam.
            // V is linear along the axis. Project the evaluated trimmed endpoints to measure metres.
            var uv = FaceNumbers(face.GetUVBounds(), 4, "cylinder trim bounds");
            var span = Positive(uv[1] - uv[0], "cylinder angular span");
            Positive(uv[3] - uv[2], "cylinder axial parameter span");
            var u = uv[0] + span / 2;
            var low = FaceNumbers(surface.Evaluate(u, uv[2], 1, 0), 9, "cylinder start");
            var high = FaceNumbers(surface.Evaluate(u, uv[3], 0, 0), 6, "cylinder end");
            var radians = Positive(span * (Length(VectorAt(low, 3)) / radius), "cylinder angular extent");
            if (radians > Math.Tau + 1e-8)
                throw InvalidFace("cylinder angular extent");
            var axial = Between(PointAt(high, 0), PointAt(low, 0));
            var length = Positive(Math.Abs(Dot(axial, axis)), "cylinder axial length");
            var sample = PointAt(low, 0);
            var radial = Cross(axis, Cross(Between(sample, axisPoint), axis));
            var direction = Normalize(radial) ?? throw InvalidFace("cylinder radial direction");
            var normal = Normalize(VectorAt(low, 6)) ?? throw InvalidFace("cylinder surface normal");
            var alignment = Dot(direction, normal);
            if (Math.Abs(alignment) < 1 - 1e-8)
                throw InvalidFace("cylinder normal alignment");
            var concave = face.FaceInSurfaceSense() ? alignment > 0 : alignment < 0;
            cylinders.Add(new CylindricalFaceInfo(radius, axisPoint, axis, Degrees(Math.Min(radians, Math.Tau)), length,
                FaceArea(face), concave, offset, angle));
        }
        return true;
    }

    private static bool MatchesAxis(FaceQuery query, double offset, double angle) =>
        offset <= (query.MaxAxisDistanceMetres ?? double.PositiveInfinity) && angle <= (query.MaxAxisAngleDegrees ?? 90);

    private static double FaceArea(Face2 face) => Positive(face.GetArea(), "face area");
    private static double Degrees(double radians) => radians * (180 / Math.PI);
    private static InvalidOperationException InvalidFace(string field) => new($"SolidWorks returned invalid {field} for a solid face.");
    private static double Finite(double value, string field) => double.IsFinite(value) ? value : throw InvalidFace(field);
    private static double Positive(double value, string field) => double.IsFinite(value) && value > 0 ? value : throw InvalidFace(field);

    private static double[] FaceNumbers(object? value, int length, string field) =>
        value is double[] data && data.Length == length && data.All(double.IsFinite) ? data : throw InvalidFace(field);

    private static PointMetres PointAt(double[] data, int index) => new(data[index], data[index + 1], data[index + 2]);
    private static Direction3 VectorAt(double[] data, int index) => new(data[index], data[index + 1], data[index + 2]);
    private static Direction3 Vector(PointMetres point) => new(point.X, point.Y, point.Z);
    private static Direction3 Between(PointMetres a, PointMetres b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    private static Direction3 Scale(Direction3 v, double scale) => new(v.X * scale, v.Y * scale, v.Z * scale);
    private static double Dot(Direction3 a, Direction3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    private static Direction3 Cross(Direction3 a, Direction3 b) =>
        new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
    private static double Length(Direction3 v) => double.Hypot(double.Hypot(v.X, v.Y), v.Z);

    private static Direction3? Normalize(Direction3? v)
    {
        if (v is null || !double.IsFinite(v.X) || !double.IsFinite(v.Y) || !double.IsFinite(v.Z))
            return null;
        var scale = Math.Max(Math.Abs(v.X), Math.Max(Math.Abs(v.Y), Math.Abs(v.Z)));
        if (scale == 0)
            return null;
        var scaled = new Direction3(v.X / scale, v.Y / scale, v.Z / scale);
        return Scale(scaled, 1 / Length(scaled));
    }
}
