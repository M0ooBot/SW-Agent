using System.Text.Json.Nodes;
using SwAgent.Core.Ipc;
using static SwAgent.Host.Jobs.PlanarStudyStep;

namespace SwAgent.Host.Jobs;

/// <summary>Compares native face evidence with independently decoded STEP geometry.</summary>
internal static class StudyVariantGeometry
{
    internal sealed record NativeFace(int Axis, double Offset, double Area, string FaceReference,
        string FeatureReference, string FeatureName, string FeatureType);

    internal sealed record NativeBox(double[] Min, double[] Max, NativeFace[] Faces)
    {
        internal double[] Datum => [Min[0] + (Max[0] - Min[0]) / 2, Min[1] + (Max[1] - Min[1]) / 2, Min[2]];
    }

    internal static NativeBox Measure(JsonObject sample, StudyAircraftDatum datum, double depthMetres)
    {
        var rows = sample["faces"]?.AsArray() ?? throw new IOException("The native part has no planar face evidence.");
        Require(rows.Count == 6, "The native part contains missing or ambiguous planar regions for this profile.");
        var faces = rows.Select(row =>
        {
            var face = row?.AsObject() ?? throw new IOException("Missing native face evidence.");
            var normal = ReadVector(face, "normal");
            var point = ReadVector(face, "pointMetres");
            var axis = Axis(normal);
            var faceReference = ReadText(face, "faceReference");
            var featureReference = ReadText(face, "featureReference");
            var featureName = ReadText(face, "featureName");
            var featureType = ReadText(face, "featureType");
            var area = face["areaSquareMetres"]?.GetValue<double>() * 1e6;
            Require(axis >= 0 && area is > 0 && double.IsFinite(area.Value) && featureName == "Boss-Extrude1" &&
                featureType == "Extrusion", "A native face does not match the measured driving extrusion.");
            return new NativeFace(axis, point[axis] * 1000, area!.Value, faceReference, featureReference, featureName, featureType);
        }).ToArray();
        Require(faces.Select(face => face.FaceReference).Distinct().Count() == 6,
            "Face persistent references are missing or aliased.");
        var min = new double[3];
        var max = new double[3];
        for (var axis = 0; axis < 3; axis++)
        {
            var pair = faces.Where(face => face.Axis == axis).OrderBy(face => face.Offset).ToArray();
            Require(pair.Length == 2 && pair[1].Offset - pair[0].Offset > CoordinateToleranceMm,
                "Missing or ambiguous opposed native regions.");
            min[axis] = pair[0].Offset;
            max[axis] = pair[1].Offset;
        }
        var box = new NativeBox(min, max, faces);
        Require(Coordinates(box.Datum, datum.OriginMm), "The declared aircraft datum does not match the native firewall centre.");
        Require(Near(max[2] - min[2], depthMetres * 1000), "The driving dimension does not match the native extrusion depth.");
        foreach (var face in faces)
        {
            var area = Enumerable.Range(0, 3).Where(axis => axis != face.Axis).Aggregate(1d, (value, axis) => value * (max[axis] - min[axis]));
            Require(AreaMatches(face.Area, area), "The native face trim does not match its rectangular region.");
        }
        return box;
    }

    internal static void RequireFixedAnchor(NativeBox baseline, NativeBox variant)
    {
        Require(Near(baseline.Min[0], variant.Min[0]) && Near(baseline.Min[1], variant.Min[1]) &&
            Near(baseline.Min[2], variant.Min[2]) && Near(baseline.Max[0], variant.Max[0]) &&
            Near(baseline.Max[1], variant.Max[1]) &&
            baseline.Faces.Where(face => face.Axis == 2 && Near(face.Offset, baseline.Min[2])).Single().FeatureReference ==
            variant.Faces.Where(face => face.Axis == 2 && Near(face.Offset, variant.Min[2])).Single().FeatureReference,
            "The fixed aircraft anchor or principal axes changed during rebuild.");
    }

    internal static StudyGeometryRegion[] Verify(Box exported, NativeBox native, StudyVariantInput input)
    {
        Require(Near(exported.Depth, input.DimensionMetres * 1000) && Coordinates(exported.Datum, input.Datum.OriginMm) &&
            Coordinates(exported.Min, native.Min) && Coordinates(exported.Max, native.Max),
            "The exported STEP disagrees with the rebuilt dimensions or fixed datum.");
        // Check the entire closed solid before resolving the requested region subset.
        foreach (var face in exported.Faces)
            _ = MatchNative(face, native, "closed-solid plane");
        return input.RequiredRegions.Select(id =>
        {
            var face = exported.Locate(id);
            var source = MatchNative(face, native, id);
            var normal = new double[3];
            normal[face.Axis] = 1;
            var offset = face.Offset - input.Datum.OriginMm[face.Axis];
            return new StudyGeometryRegion(id, new StudyPlanarLocator(normal, offset, face.Area),
                source.FaceReference, source.FeatureReference, source.FeatureName, source.FeatureType);
        }).ToArray();
    }

    private static NativeFace MatchNative(Face face, NativeBox native, string region) =>
        native.Faces.Where(match => face.Axis == match.Axis && Near(face.Offset, match.Offset) &&
            AreaMatches(face.Area, match.Area)).ToArray() is [var unique] ? unique :
            throw new IOException($"Required region '{region}' is missing or ambiguous against the exact native geometry.");

    private static bool AreaMatches(double a, double b) => Math.Abs(a - b) <= Math.Max(0.001, b * 1e-5);

    private static double[] ReadVector(JsonObject row, string name)
    {
        var values = row[name]?.AsArray().Select(node => node?.GetValue<double>() ?? double.NaN).ToArray();
        return values is { Length: 3 } && values.All(double.IsFinite) ? values :
            throw new IOException($"The native face is missing '{name}'.");
    }

    private static string ReadText(JsonObject row, string name) =>
        row[name]?.GetValue<string>() is { Length: > 0 } value ? value : throw new IOException($"Missing native {name}.");
}
