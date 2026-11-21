using System.Globalization;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>Records sketch geometry that a dimension or final solid comparison would miss.</summary>
internal sealed record LivePartStructure(string[] Features, string[] Sketches)
{
    internal bool SameAs(LivePartStructure other) =>
        Features.SequenceEqual(other.Features, StringComparer.Ordinal) &&
        Sketches.SequenceEqual(other.Sketches, StringComparer.Ordinal);

    internal static LivePartStructure Capture(ModelDoc2 model, CancellationToken cancel, bool requireUnconstrained = false,
        bool compareRelations = false, string? alsoUnsuppressedIn = null)
    {
        var features = new List<string>();
        var sketches = new List<string>();
        Walk(model.FirstFeature(), nesting: 0);
        return new([.. features], [.. sketches]);

        void Walk(object? current, int nesting)
        {
            while (current is not null)
            {
                object? next;
                try
                {
                    cancel.ThrowIfCancellationRequested();
                    if (current is not Feature feature || nesting >= 64 || features.Count >= 4096)
                        throw new IOException("The live write cannot establish a bounded feature and sketch structure.");
                    var type = feature.GetTypeName2();
                    var suppressed = Suppression(feature.IsSuppressed2((int)swInConfigurationOpts_e.swThisConfiguration, null))
                        ?? feature.IsSuppressed();
                    features.Add($"{nesting}|{feature.Name}|{type}");
                    if (suppressed || (alsoUnsuppressedIn is not null &&
                        Suppression(feature.IsSuppressed2((int)swInConfigurationOpts_e.swSpecifyConfiguration,
                            new[] { alsoUnsuppressedIn })) != false))
                        throw new IOException($"The live replay profile cannot verify suppressed feature '{feature.Name}'.");
                    if (type is "ProfileFeature" or "3DProfileFeature")
                        ReadSketch(feature, type == "3DProfileFeature");
                    Walk(feature.GetFirstSubFeature(), nesting + 1);
                    next = nesting == 0 ? feature.GetNextFeature() : feature.GetNextSubFeature();
                }
                finally { ComObjects.Release(current); }
                current = next;
            }
        }

        static bool? Suppression(object? value) => value switch
        {
            bool[] { Length: 1 } flags => flags[0],
            object[] { Length: 1 } boxed when boxed[0] is bool flag => flag,
            _ => null,
        };

        void ReadSketch(Feature feature, bool is3D)
        {
            var details = feature.GetSpecificFeature2();
            try
            {
                if (details is not Sketch sketch)
                    throw new IOException($"Sketch '{feature.Name}' cannot be verified.");
                if (requireUnconstrained)
                {
                    var relations = sketch.RelationManager;
                    try
                    {
                        if (relations is null || relations.GetRelationsCount((int)swSketchRelationFilterType_e.swAll) != 0)
                            throw new IOException($"The untitled recovery candidate cannot verify constraints in sketch '{feature.Name}'.");
                    }
                    finally { ComObjects.Release(relations); }
                }
                sketches.Add($"sketch|{feature.Name}");
                if (!is3D)
                {
                    var transform = sketch.ModelToSketchTransform;
                    try
                    {
                        if (transform?.ArrayData is not double[] { Length: 16 } coordinates)
                            throw new IOException($"The plane of sketch '{feature.Name}' cannot be verified.");
                        sketches.Add("plane|" + string.Join("|", coordinates.Select(Number)));
                    }
                    finally { ComObjects.Release(transform); }
                }
                var points = sketch.GetSketchPoints2();
                var segments = sketch.GetSketchSegments();
                var blocks = sketch.GetSketchBlockInstances();
                var text = sketch.GetSketchTextSegments();
                try
                {
                    if (blocks is Array { Length: > 0 } || text is Array { Length: > 0 })
                        throw new IOException($"Sketch '{feature.Name}' contains blocks or text whose live geometry cannot be verified.");
                    sketches.AddRange(ComObjects.AsArray(points).Select(Point).Order(StringComparer.Ordinal));
                    sketches.AddRange(ComObjects.AsArray(segments).Select(segment => Segment(segment, is3D)).Order(StringComparer.Ordinal));
                    if (compareRelations)
                        sketches.AddRange(ReadRelations(sketch, is3D, cancel));
                }
                finally
                {
                    ReleaseItems(points);
                    ReleaseItems(segments);
                    ReleaseItems(blocks);
                    ReleaseItems(text);
                }
            }
            finally { ComObjects.Release(details); }
        }
    }

    private static string[] ReadRelations(Sketch sketch, bool is3D, CancellationToken cancel)
    {
        var manager = sketch.RelationManager;
        object? values = null;
        try
        {
            const int all = (int)swSketchRelationFilterType_e.swAll;
            values = manager?.GetRelations(all);
            var relations = ComObjects.AsArray(values);
            if (manager is null || relations.Length != manager.GetRelationsCount(all))
                throw new IOException("The complete sketch relation inventory could not be read.");
            return relations.Select(Relation).Order(StringComparer.Ordinal).ToArray();
        }
        finally
        {
            ReleaseItems(values);
            ComObjects.Release(manager);
        }

        string Relation(object? value)
        {
            cancel.ThrowIfCancellationRequested();
            if (value is not SketchRelation relation)
                throw new IOException("The sketch contains an unrecognized relation.");
            var entities = relation.GetEntities();
            try
            {
                var items = ComObjects.AsArray(entities);
                if (items.Length == 0 || items.Length != relation.GetEntitiesCount())
                    throw new IOException("A sketch relation's entities could not be verified.");
                return $"relation|{relation.GetRelationType()}|{relation.Suppressed}|" +
                    string.Join(";", items.Select(entity => entity switch
                    {
                        SketchPoint point => "point|" + Id(point.GetID()) + "|" + Point(point),
                        SketchSegment segment => "segment|" + Id(segment.GetID()) + "|" + Segment(segment, is3D),
                        _ => throw new IOException("A sketch relation refers to geometry outside the supported sketch."),
                    }));
            }
            finally { ReleaseItems(entities); }
        }
    }

    private static string Id(object? value) => value is int[] { Length: 2 } pair
        ? FormattableString.Invariant($"{pair[0]}|{pair[1]}")
        : throw new IOException("A sketch relation's entity has no stable local identifier.");

    private static string Segment(object? value, bool is3D)
    {
        if (value is not SketchSegment segment)
            throw new IOException("The sketch contains an unidentified segment.");
        var construction = segment.ConstructionGeometry;
        return value switch
        {
            SketchLine line => $"line|{construction}|{ReadPoint(line.GetStartPoint2())}|{ReadPoint(line.GetEndPoint2())}",
            SketchArc arc when !is3D => arc.IsCircle() != 0
                ? $"circle|{construction}|{ReadPoint(arc.GetCenterPoint2())}|{Number(arc.GetRadius())}"
                : $"arc|{construction}|{ReadPoint(arc.GetCenterPoint2())}|{Number(arc.GetRadius())}|{arc.GetRotationDir()}|" +
                  $"{ReadPoint(arc.GetStartPoint2())}|{ReadPoint(arc.GetEndPoint2())}",
            _ => throw new IOException("The sketch includes a segment type whose live geometry cannot be verified."),
        };
    }

    private static string ReadPoint(object? point)
    {
        try { return Point(point); }
        finally { ComObjects.Release(point); }
    }

    private static string Point(object? point) => point is SketchPoint coordinate
        ? $"{Number(coordinate.X)}|{Number(coordinate.Y)}|{Number(coordinate.Z)}"
        : throw new IOException("A sketch point could not be verified.");

    private static string Number(double value) => double.IsFinite(value)
        ? Math.Round(value, 12).ToString("R", CultureInfo.InvariantCulture)
        : throw new IOException("A sketch coordinate is invalid.");

    private static void ReleaseItems(object? values)
    {
        foreach (var item in ComObjects.AsArray(values))
            ComObjects.Release(item);
    }
}
