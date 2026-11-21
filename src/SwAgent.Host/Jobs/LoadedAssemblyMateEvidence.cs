using SolidWorks.Interop.sldworks;
using SwAgent.Core.Paths;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>Matches the supported fixed extrusion face and follower plane in assembly coordinates.</summary>
internal static class LoadedAssemblyMateEvidence
{
    private const double Tolerance = 1e-7;
    private static readonly double[] Rotation = [1, 0, 0, 0, 1, 0, 0, 0, 1];

    internal static MateState Read(ModelDoc2 parent, string first, double firstDepth, string second, double secondDepth)
    {
        var reads = new List<object>();
        try
        {
            var parts = ComObjects.AsArray(((AssemblyDoc)parent).GetComponents(true));
            reads.AddRange(parts.OfType<object>());
            if (parts is not [Component2 a, Component2 b] || a.IsFixed() == b.IsFixed())
                throw Unsupported();
            var (fixedPart, follower) = a.IsFixed() ? (a, b) : (b, a);
            var fixedPath = fixedPart.GetPathName();
            if (!PathIdentity.Comparer.Equals(fixedPath, first) && !PathIdentity.Comparer.Equals(fixedPath, second))
                throw Unsupported();
            var followerPath = follower.GetPathName();
            if (!PathIdentity.Comparer.Equals(followerPath, PathIdentity.Comparer.Equals(fixedPath, first) ? second : first))
                throw Unsupported();
            var fixedDepth = PathIdentity.Comparer.Equals(fixedPath, first) ? firstDepth : secondDepth;
            var fixedPose = Pose(fixedPart);
            var followerPose = Pose(follower);
            var fixedFaceZ = fixedPose[11] + fixedDepth;
            if (!Near(followerPose[11], fixedFaceZ) || Keep(fixedPart.GetBody() as Body2) is not { } body ||
                !HasFarFace(body, fixedDepth))
                throw Unsupported();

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
            if (mates is not [var named] || named.GetTypeName2() != "MateCoincident" || named.IsSuppressed() ||
                named.GetErrorCode2(out bool warning) != 0 || warning || Keep(named.GetSpecificFeature2() as Mate2) is not { } mate ||
                mate.GetMateEntityCount() != 2)
                throw Unsupported();
            var entityPaths = new HashSet<string>(PathIdentity.Comparer);
            for (var index = 0; index < 2; index++)
            {
                var entity = Keep(mate.MateEntity(index));
                var component = Keep(entity?.ReferenceComponent);
                if (component is null || entity?.EntityParams is not double[] { Length: >= 6 } data ||
                    !Near(data[2], fixedFaceZ) || !Near(data[3], 0) || !Near(data[4], 0) || !Near(Math.Abs(data[5]), 1))
                    throw Unsupported();
                entityPaths.Add(component.GetPathName());
            }
            if (!entityPaths.SetEquals([fixedPath, followerPath]))
                throw Unsupported();
            return new(named.Name, fixedPath, fixedPose[9], fixedPose[10], fixedPose[11], followerPose[9], followerPose[10]);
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
                throw Unsupported();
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
    }

    private static IOException Unsupported() => new("The assembly does not expose the verified fixed-face and follower-plane mate geometry.");
    private static bool Near(double left, double right) => Math.Abs(left - right) <= Tolerance;

    internal sealed record MateState(string Name, string FixedPath, double FixedX, double FixedY, double FixedZ,
        double FollowerX, double FollowerY);
}
