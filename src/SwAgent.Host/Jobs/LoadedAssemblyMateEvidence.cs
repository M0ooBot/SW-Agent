using System.Globalization;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Paths;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>Matches the supported fixed extrusion face and follower plane in assembly coordinates.</summary>
internal static class LoadedAssemblyMateEvidence
{
    private const double Tolerance = 1e-7;
    private static readonly double[] Rotation = [1, 0, 0, 0, 1, 0, 0, 0, 1];

    internal sealed record Endpoint(double FixedFaceZ, double FollowerOriginZ, double FixedEntityZ, double FollowerEntityZ);

    internal static MateState Read(ModelDoc2 parent, string first, double firstDepth, string second, double secondDepth,
        double? splitFollowerDepth = null, Action<Endpoint>? observe = null)
    {
        var reads = new List<object>();
        Component2? fixedPart = null, follower = null;
        double? expectedDepth = null;
        double[]? fixedPose = null, followerPose = null;
        try
        {
            var parts = ComObjects.AsArray(((AssemblyDoc)parent).GetComponents(true));
            reads.AddRange(parts.OfType<object>());
            if (parts is not [Component2 a, Component2 b] || a.IsFixed() == b.IsFixed())
                throw Unsupported("Exactly one fixed and one floating component were not available.");
            (fixedPart, follower) = a.IsFixed() ? (a, b) : (b, a);
            var fixedPath = fixedPart.GetPathName();
            if (!PathIdentity.Comparer.Equals(fixedPath, first) && !PathIdentity.Comparer.Equals(fixedPath, second))
                throw Unsupported("The fixed component did not name either approved child.");
            var followerPath = follower.GetPathName();
            if (!PathIdentity.Comparer.Equals(followerPath, PathIdentity.Comparer.Equals(fixedPath, first) ? second : first))
                throw Unsupported("The follower did not name the other approved child.");
            var fixedDepth = PathIdentity.Comparer.Equals(fixedPath, first) ? firstDepth : secondDepth;
            expectedDepth = fixedDepth;
            fixedPose = Pose(fixedPart);
            followerPose = Pose(follower);
            var fixedFaceZ = fixedPose[11] + fixedDepth;
            var followerZ = fixedPose[11] + (splitFollowerDepth ?? fixedDepth);
            if (!Near(followerPose[11], followerZ))
                throw Unsupported("The follower origin has not moved to the expected extrusion face.");
            if (Keep(fixedPart.GetBody() as Body2) is not { } body || !HasFarFace(body, fixedDepth))
                throw Unsupported("The fixed component does not expose the expected planar extrusion face.");
            var mates = MateFeatures();
            if (mates is not [var named] || named.GetTypeName2() != "MateCoincident" || named.IsSuppressed() ||
                named.GetErrorCode2(out bool warning) != 0 || warning || Keep(named.GetSpecificFeature2() as Mate2) is not { } mate ||
                mate.GetMateEntityCount() != 2)
                throw Unsupported("The one supported coincident mate is missing, unresolved, suppressed or has diagnostics.");
            var entityPaths = new HashSet<string>(PathIdentity.Comparer);
            double fixedEntityZ = double.NaN, followerEntityZ = double.NaN;
            for (var index = 0; index < 2; index++)
            {
                var entity = Keep(mate.MateEntity(index));
                var component = Keep(entity?.ReferenceComponent);
                var entityPath = component?.GetPathName();
                var expectedZ = PathIdentity.Comparer.Equals(entityPath, fixedPath) ? fixedFaceZ : followerZ;
                if (entityPath is null || entity?.EntityParams is not double[] { Length: >= 6 } data ||
                    !Near(data[2], expectedZ) || !Near(data[3], 0) || !Near(data[4], 0) || !Near(Math.Abs(data[5]), 1))
                    throw Unsupported("A mate entity did not provide the expected coordinate and normal.");
                entityPaths.Add(entityPath);
                if (PathIdentity.Comparer.Equals(entityPath, fixedPath))
                    fixedEntityZ = data[2];
                else
                    followerEntityZ = data[2];
            }
            if (!entityPaths.SetEquals([fixedPath, followerPath]))
                throw Unsupported("The mate references do not bind both approved children.");
            observe?.Invoke(new(fixedFaceZ, followerPose[11], fixedEntityZ, followerEntityZ));
            return new(named.Name, fixedPath, fixedPose[9], fixedPose[10], fixedPose[11], followerPose[9], followerPose[10]);
        }
        catch (Exception error) when (error is COMException or InvalidComObjectException)
        {
            throw Unsupported($"Native inspection failed ({error.GetType().Name}, 0x{error.HResult:X8}).");
        }
        finally
        {
            for (var i = reads.Count - 1; i >= 0; i--)
                ComObjects.Release(reads[i]);
        }

        T? Keep<T>(T? value) where T : class
        {
            if (value is not null)
                reads.Add(value);
            return value;
        }

        double[] Pose(Component2 part)
        {
            if (Keep(part.Transform2)?.ArrayData is not double[] { Length: 16 } pose ||
                !Rotation.Zip(pose).All(pair => Near(pair.First, pair.Second)) || !Near(pose[12], 1))
                throw Unsupported($"The assembly transform for '{part.Name2}' is unavailable or outside the supported orientation.");
            return pose;
        }

        bool HasFarFace(Body2 body, double depth)
        {
            var faces = ComObjects.AsArray(body.GetFaces());
            reads.AddRange(faces.OfType<object>());
            return faces.OfType<Face2>().Any(face =>
                Keep(face.GetSurface() as Surface)?.IsPlane() == true &&
                face.GetClosestPointOn(0, 0, depth) is double[] { Length: >= 3 } point &&
                Near(point[2], depth) && face.Normal is double[] { Length: >= 3 } normal &&
                Near(normal[0], 0) && Near(normal[1], 0) && Near(Math.Abs(normal[2]), 1));
        }

        List<Feature> MateFeatures()
        {
            var mates = new List<Feature>();
            for (var feature = Keep(parent.FirstFeature() as Feature); feature is not null;
                 feature = Keep(feature.GetNextFeature() as Feature))
            {
                if (feature.GetTypeName2() != "MateGroup")
                    continue;
                for (var child = Keep(feature.GetFirstSubFeature() as Feature); child is not null;
                     child = Keep(child.GetNextSubFeature() as Feature))
                    mates.Add(child);
            }
            return mates;
        }

        IOException Unsupported(string reason)
        {
            string Code(Component2? part) => part is null ? "unavailable" :
                Describe(() => ((swComponentSuppressionState_e)part.GetSuppression()).ToString());
            var expectedFace = fixedPose is null || expectedDepth is null ? null : fixedPose[11] + expectedDepth;
            var actualFaces = Describe(() =>
            {
                if (fixedPart is null || fixedPose is null || expectedDepth is null ||
                    Keep(fixedPart.GetBody() as Body2) is not { } diagnosticBody)
                    return "unavailable";
                var faces = ComObjects.AsArray(diagnosticBody.GetFaces());
                reads.AddRange(faces.OfType<object>());
                var planes = faces.OfType<Face2>().Where(face =>
                    Keep(face.GetSurface() as Surface)?.IsPlane() == true &&
                    face.Normal is double[] { Length: >= 3 } normal &&
                    Near(normal[0], 0) && Near(normal[1], 0) && Near(Math.Abs(normal[2]), 1))
                    .Select(face => face.GetClosestPointOn(0, 0, expectedDepth.Value))
                    .OfType<double[]>().Where(point => point.Length >= 3)
                    .Select(point => Point(fixedPose, point)).Distinct().Take(6).ToArray();
                return planes.Length == 0 ? "unavailable" : string.Join(", ", planes);
            });
            var mate = Describe(() =>
            {
                var features = MateFeatures();
                if (features is not [var item])
                    return $"unavailable ({features.Count} mate features)";
                var code = item.GetErrorCode2(out var warning);
                var description = FormattableString.Invariant(
                    $"{item.GetTypeName2()}, suppressed={item.IsSuppressed()}, native error={code}, warning={warning}");
                if (Keep(item.GetSpecificFeature2() as Mate2) is not { } native)
                    return description + ", both entity coordinates unavailable";
                var count = native.GetMateEntityCount();
                if (count != 2)
                    return FormattableString.Invariant($"{description}, entity coordinates unavailable ({count} entities)");
                var coordinates = new string[2];
                for (var i = 0; i < coordinates.Length; i++)
                {
                    var entity = Keep(native.MateEntity(i));
                    var component = Keep(entity?.ReferenceComponent);
                    var componentPath = component?.GetPathName();
                    var label = componentPath is null ? $"entity {i + 1} (reference unavailable)" :
                        fixedPart is not null && PathIdentity.Comparer.Equals(componentPath, fixedPart.GetPathName()) ? "fixed face" :
                        follower is not null && PathIdentity.Comparer.Equals(componentPath, follower.GetPathName())
                            ? "follower plane" : $"entity {i + 1} (unexpected reference)";
                    coordinates[i] = $"{label} {Point(null, entity?.EntityParams as double[])}";
                }
                return $"{description}, {string.Join(", ", coordinates)}";
            });
            return new IOException($"The assembly mate did not verify. {reason} " +
                $"Expected fixed-face Z {Number(expectedFace)} m. Observed axis-normal fixed planes (m) {actualFaces}. " +
                $"Follower origin (m) {Point(null, followerPose?[9..12])}. " +
                $"Component resolution fixed={Code(fixedPart)}, follower={Code(follower)}. Native mate: {mate}.");
        }

        static string Describe(Func<string> capture)
        {
            try { return capture(); }
            catch (Exception error) when (error is COMException or InvalidComObjectException or InvalidOperationException)
            {
                return $"unavailable ({error.GetType().Name})";
            }
        }

        static string Point(double[]? transform, double[]? point)
        {
            if (point is not { Length: >= 3 })
                return "unavailable";
            return $"({Number(point[0] + (transform?[9] ?? 0))}, {Number(point[1] + (transform?[10] ?? 0))}, " +
                $"{Number(point[2] + (transform?[11] ?? 0))})";
        }

        static string Number(double? value) => value is { } number && double.IsFinite(number)
            ? number.ToString("G9", CultureInfo.InvariantCulture) : "unavailable";
    }

    private static bool Near(double left, double right) => Math.Abs(left - right) <= Tolerance;

    internal sealed record MateState(string Name, string FixedPath, double FixedX, double FixedY, double FixedZ,
        double FollowerX, double FollowerY);
}
