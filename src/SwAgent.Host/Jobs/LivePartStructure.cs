using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Connection;
using SwAgent.Internal;
using SwAgent.Host.Journal;
using SwAgent.Host.Verification;

namespace SwAgent.Host.Jobs;

/// <summary>How a structure capture treats a 2D Equation Driven Curve.</summary>
internal enum SplineRecord
{
    /// <summary>Every spline is refused without calling a spline API.</summary>
    Refused,

    /// <summary>The definition and the exact native B-spline, with a canonical range when it spans its whole clamped knot support.</summary>
    Exact,
}

/// <summary>Records sketch geometry that a dimension or final solid comparison would miss.</summary>
internal sealed partial record LivePartStructure(string[] Features, string[] Sketches)
{
    /// <summary>Ends the row of a relation for which SolidWorks reports no entities: its type is all that is compared.</summary>
    internal const string NoEntitiesMarker = "|entities-not-reported";

    /// <summary>What a result says when a comparison held such a relation.</summary>
    internal static string[] UnreadRelationGap(string content) => !content.Contains(NoEntitiesMarker, StringComparison.Ordinal) ? [] :
    [
        "SolidWorks reports no entities for a face conversion relation in a sketch, so that relation was compared by its type only. " +
            "The converted segments, their links, the source faces or edges and the external reference status were compared.",
    ];

    /// <summary>Ends the feature row of a suppressed feature.</summary>
    internal const string SuppressedMarker = "|suppressed";

    internal bool SameAs(LivePartStructure other) =>
        Features.SequenceEqual(other.Features, StringComparer.Ordinal) &&
        Unsigned(Sketches).SequenceEqual(Unsigned(other.Sketches), StringComparer.Ordinal);

    /// <remarks>Unless <paramref name="splines"/> opts in, every spline is refused. Owned cleanup, first-save set
    /// proofs and protected assembly edit part reads opt in. The reopened copy comparison passes <paramref name="evidence"/> with
    /// <see cref="SplineRecord.Exact"/> to test for full-support rebasing.</remarks>
    /// <remarks>Unless <paramref name="recordSuppressed"/> opts in, a suppressed feature is refused. With it, as the checkpoint
    /// reader asks, the feature's row carries <see cref="SuppressedMarker"/> and its sketches are read like any other, so a changed
    /// suppression differs; the state must be readable. A feature below the rollback bar is not reported as suppressed (experiment 2b) and is read as
    /// before. Routes that replay an edit do not
    /// opt in.</remarks>
    internal static LivePartStructure Capture(ModelDoc2 model, CancellationToken cancel, bool requireUnconstrained = false,
        bool compareRelations = false, string? alsoUnsuppressedIn = null, SplineRecord splines = SplineRecord.Refused,
        NativeCurveEvidence? evidence = null, bool recordSuppressed = false, bool sketchArrays = false, Func<Feature, string>? visited = null)
    {
        using var reads = JobCommandScope.Reads();
        if (evidence is not null && splines != SplineRecord.Exact)
            throw new InvalidOperationException("Only an exact Equation Driven Curve capture reads native curve evidence.");
        var features = new List<string>();
        var sketches = new List<string>();
        var rawSketches = evidence is not null ? new List<string>() : null;
        var tiltedCopySketches = evidence is { ReopenedCopy: true } ? new List<string>() : null;
        var suppressedSeen = false;
        using var visits = new FeatureVisits<(string[] Sketch, string[] Raw, string[] TiltedCopy)>();
        Walk(model.FirstFeature(), nesting: 0);
        if (rawSketches is not null)
            evidence!.RawStructure = new([.. features], [.. rawSketches]);
        if (tiltedCopySketches is not null && evidence!.HasTiltedCopyRebase)
            evidence.TiltedCopyStructure = new([.. features], [.. tiltedCopySketches]);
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
                    var name = visited?.Invoke(feature);
                    var type = feature.GetTypeName2();
                    var state = Suppression(feature.IsSuppressed2((int)swInConfigurationOpts_e.swThisConfiguration, null));
                    var suppressed = state ?? feature.IsSuppressed();
                    if (!recordSuppressed && (suppressed || (alsoUnsuppressedIn is not null &&
                        Suppression(feature.IsSuppressed2((int)swInConfigurationOpts_e.swSpecifyConfiguration,
                            new[] { alsoUnsuppressedIn })) != false)))
                        throw new IOException($"The live replay profile cannot verify suppressed feature '{feature.Name}'.");
                    if (suppressed && state is null)
                        throw new IOException($"The suppression state of feature '{feature.Name}' cannot be read.");
                    suppressedSeen |= suppressed;
                    features.Add($"{nesting}|{name ?? feature.Name}|{type}{(suppressed ? SuppressedMarker : "")}");
                    if (type is "ProfileFeature" or "3DProfileFeature")
                    {
                        try
                        {
                            ReadSketchOnce(feature, type == "3DProfileFeature");
                        }
                        // An unverifiable sketch met before any suppressed feature keeps its waivable rule. Met after one, it
                        // carries none: there is no weaker backup for a part with a suppressed feature.
                        catch (IOException error) when (suppressedSeen && IsUnverifiableGeometry(error))
                        {
                            throw new IOException(error.Message + " The part has suppressed features, so it needs a complete comparison.");
                        }
                    }
                    Walk(feature.GetFirstSubFeature(), nesting + 1);
                    next = nesting == 0 ? feature.GetNextFeature() : feature.GetNextSubFeature();
                }
                finally { ComObjects.Release(current); }
                current = next;
            }
        }

        // A consumed sketch is met twice and read once; its rows are recorded at each visit, as before.
        void ReadSketchOnce(Feature feature, bool is3D)
        {
            if (visits.TryGet(feature, out var earlier))
            {
                sketches.AddRange(earlier.Sketch);
                rawSketches?.AddRange(earlier.Raw);
                tiltedCopySketches?.AddRange(earlier.TiltedCopy);
                return;
            }
            var (first, raw, tilted) = (sketches.Count, rawSketches?.Count ?? 0, tiltedCopySketches?.Count ?? 0);
            ReadSketch(feature, is3D, sketches, cancel, requireUnconstrained, compareRelations, splines, evidence, rawSketches,
                tiltedCopySketches, sketchArrays);
            visits.Add(feature, ([.. sketches.Skip(first)], [.. rawSketches?.Skip(raw) ?? []], [.. tiltedCopySketches?.Skip(tilted) ?? []]));
        }

        static bool? Suppression(object? value) => value switch
        {
            bool[] { Length: 1 } flags => flags[0],
            object[] { Length: 1 } boxed when boxed[0] is bool flag => flag,
            _ => null,
        };

    }

    internal static void ReadSketch(Feature feature, bool is3D, List<string> sketches, CancellationToken cancel,
        bool requireUnconstrained = false, bool compareRelations = true, SplineRecord splines = SplineRecord.Refused,
        NativeCurveEvidence? evidence = null, List<string>? rawSketches = null, List<string>? tiltedCopySketches = null,
        bool sketchArrays = false)
    {
        var details = feature.GetSpecificFeature2();
#if DEBUG
        var priorFixtureSketchId = _fixtureSketchId;
#endif
        try
        {
            if (details is not Sketch sketch)
                throw new IOException($"Sketch '{feature.Name}' cannot be verified.");
#if DEBUG
            RecordFixtureSketchId(feature);
#endif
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
            Add($"sketch|{feature.Name}");
            var modelSpace = false;
            if (!is3D)
            {
                var transform = sketch.ModelToSketchTransform;
                try
                {
                    if (transform?.ArrayData is not double[] { Length: 16 } coordinates)
                        throw new IOException($"The plane of sketch '{feature.Name}' cannot be verified.");
                    Add("plane|" + string.Join("|", coordinates.Select(Number)));
                    modelSpace = coordinates is [1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0];
                }
                finally { ComObjects.Release(transform); }
            }
            var arrays = sketchArrays && !is3D;
#if DEBUG
            if (sketchArrays && is3D)
                ArrayReport?.FellBack(feature.Name, "a 3D sketch");
#endif
            var points = arrays ? null : sketch.GetSketchPoints2();
            var segments = sketch.GetSketchSegments();
            var blocks = sketch.GetSketchBlockInstances();
            var text = sketch.GetSketchTextSegments();
            try
            {
                if (blocks is Array { Length: > 0 } || text is Array { Length: > 0 })
                    throw Unverifiable($"Sketch '{feature.Name}' contains blocks or text whose live geometry cannot be verified.");
                if (arrays && ReadSketchArrays(sketch, ComObjects.AsArray(segments), feature) is { } fromArrays)
                {
                    foreach (var row in fromArrays)
                        Add(row);
                }
                else
                {
                    if (arrays)
                        points = sketch.GetSketchPoints2();
                    foreach (var point in ComObjects.AsArray(points).Select(Point).Order(StringComparer.Ordinal))
                        Add(point);
                    var segmentRows = ComObjects.AsArray(segments)
                        .Select(segment => SegmentRow(segment, is3D, modelSpace, feature.Name, splines, evidence)).ToArray();
                    AddRows(segmentRows);
#if DEBUG
                    RecordFixtureSketchProfile(feature, segmentRows);
#endif
                }
                if (compareRelations)
                    AddRows(ReadRelations(feature, sketch, is3D, modelSpace, splines, evidence, cancel));
            }
            finally
            {
                ReleaseItems(points);
                ReleaseItems(segments);
                ReleaseItems(blocks);
                ReleaseItems(text);
            }
        }
        finally
        {
#if DEBUG
            _fixtureSketchId = priorFixtureSketchId;
#endif
            ComObjects.Release(details);
        }

        void Add(string row)
        {
            sketches.Add(row);
            rawSketches?.Add(row);
            tiltedCopySketches?.Add(row);
        }

        void AddRows(GeometryRow[] rows)
        {
            sketches.AddRange(rows.Select(row => row.CanonicalRow).Order(StringComparer.Ordinal));
            rawSketches?.AddRange(rows.Select(row => row.Raw).Order(StringComparer.Ordinal));
            tiltedCopySketches?.AddRange(rows.Select(row => row.TiltedCopyRow).Order(StringComparer.Ordinal));
        }
    }

    internal readonly record struct GeometryRow(string Raw, string? Canonical = null, string? TiltedCopy = null)
    {
        internal string CanonicalRow => Canonical ?? Raw;
        internal string TiltedCopyRow => TiltedCopy ?? CanonicalRow;
    }

    private static GeometryRow[] ReadRelations(Feature feature, Sketch sketch, bool is3D, bool modelSpace, SplineRecord splines,
        NativeCurveEvidence? evidence, CancellationToken cancel)
    {
        var name = feature.Name;
        var linked = false;
        bool? external = null;
        var manager = sketch.RelationManager;
        object? values = null;
        try
        {
            const int all = (int)swSketchRelationFilterType_e.swAll;
            values = manager?.GetRelations(all);
            var relations = ComObjects.AsArray(values);
            if (manager is null || relations.Length != manager.GetRelationsCount(all))
                throw new IOException($"The complete relation inventory of sketch '{name}' could not be read.");
            var rows = relations.Select(Relation).ToList();
            if (linked && ExternalReferenceRow(feature, name) is { } references)
                rows.Add(new(references));
            return [.. rows];
        }
        finally
        {
            ReleaseItems(values);
            ComObjects.Release(manager);
        }

        GeometryRow Relation(object? value)
        {
            cancel.ThrowIfCancellationRequested();
            if (value is not SketchRelation relation)
                throw new IOException($"Sketch '{name}' contains an unrecognized relation.");
            var type = relation.GetRelationType();
            linked |= type is UseEdge or OffsetEdge or IntersectionCurve;
            var entities = relation.GetEntities();
            try
            {
                var items = ComObjects.AsArray(entities);
                // Converting a whole face makes one relation for each segment and one more that SolidWorks reports no
                // entities for. Its type is recorded; its segments, their source and status are read through the others.
                if (items.Length == 0 && type == OffsetEdge && relation.GetEntitiesCount() == 0 && HasOffsetEdgeEntities())
                    return new($"relation|{type}|{relation.Suppressed}{NoEntitiesMarker}");
                if (items.Length == 0 || items.Length != relation.GetEntitiesCount())
                    throw new IOException($"The entities of a {RelationName(type)} relation in sketch '{name}' could not be verified.");
                var prefix = $"relation|{type}|{relation.Suppressed}|";
                GeometryRow[] rows = [.. items.Select((entity, index) => entity switch
                {
                    SketchPoint point => new GeometryRow("point|" + Id(point.GetID(), type, name) + "|" + Point(point)),
                    SketchSegment segment => PrefixSegment(segment),
                    _ => throw new IOException($"A {RelationName(type)} relation in sketch '{name}' refers to " +
                        $"{EntityName(relation, index)} geometry outside the supported sketch."),
                })];
                // Only for a sketch with no external reference, whose sources are in this part. SolidWorks reports none for a
                // source in another part that is unloaded or suppressed, so reading it would differ with no change to this part.
                // Intersection Curve is left out: SolidWorks 2026 answers GetDefinitionEntities2 for it with a server fault.
                var source = type is UseEdge or OffsetEdge && !(external ??= feature.ListExternalFileReferencesCount() > 0)
                    ? LinkSource(relation) : "";
                return new(prefix + string.Join(";", rows.Select(row => row.Raw)) + source,
                    rows.Any(row => row.Canonical is not null) ? prefix + string.Join(";", rows.Select(row => row.CanonicalRow)) + source : null,
                    rows.Any(row => row.TiltedCopy is not null)
                        ? prefix + string.Join(";", rows.Select(row => row.TiltedCopyRow)) + source : null);

                GeometryRow PrefixSegment(SketchSegment segment)
                {
                    var entityPrefix = "segment|" + Id(segment.GetID(), type, name) + "|";
                    var row = SegmentRow(segment, is3D, modelSpace, name, splines, evidence);
                    return new(entityPrefix + row.Raw, row.Canonical is null ? null : entityPrefix + row.Canonical,
                        row.TiltedCopy is null ? null : entityPrefix + row.TiltedCopy);
                }
            }
            finally { ReleaseItems(entities); }
        }

        bool HasOffsetEdgeEntities() => ComObjects.AsArray(values)
            .Any(value => value is SketchRelation other && other.GetRelationType() == OffsetEdge && other.GetEntitiesCount() > 0);
    }

    private const int UseEdge = (int)swConstraintType_e.swConstraintType_USEEDGE;
    private const int OffsetEdge = (int)swConstraintType_e.swConstraintType_OFFSETEDGE;
    private const int IntersectionCurve = (int)swConstraintType_e.swConstraintType_INTERSECTION;

    /// <summary>The model faces and edges a converted or offset relation was made from. Its sketch entities are rows already.</summary>
    private static string LinkSource(SketchRelation relation)
    {
        var definition = relation.GetDefinitionEntities2();
        try
        {
            var sources = ComObjects.AsArray(definition).Select(entity => entity switch
            {
                Face2 face => FaceSource(face),
                Edge edge => EdgeSource(edge),
                SketchPoint or SketchSegment => null,
                null => "none",
                _ => "other",
            }).OfType<string>().Order(StringComparer.Ordinal).ToArray();
            return sources.Length == 0 ? "" : "|source|" + string.Join(";", sources);
        }
        finally { ReleaseItems(definition); }
    }

    // Not its edges: every relation of a converted face names the same face, so reading them here would cost the number of
    // relations times the number of edges. Area, edge count and box tell one face from another at a few calls each.
    private static string FaceSource(Face2 face)
    {
        var surface = face.GetSurface();
        try
        {
            if (surface is not Surface geometry || face.GetBox() is not double[] { Length: 6 } box)
                throw new IOException("The source face of a sketch relation could not be verified.");
            // A micrometre for the box: SolidWorks documents it as approximate.
            return FormattableString.Invariant($"face|{geometry.Identity()}|{SourceNumber(face.GetArea())}|{face.GetEdgeCount()}|") +
                string.Join("|", box.Select(value => SourceNumber(Math.Round(value, 6))));
        }
        finally { ComObjects.Release(surface); }
    }

    private static string EdgeSource(Edge edge)
    {
        var curve = edge.GetCurve();
        try
        {
            // Start point, end point, start and end parameter.
            if (curve is not Curve geometry || edge.GetCurveParams2() is not double[] { Length: >= 8 } ends)
                throw new IOException("The source edge of a sketch relation could not be verified.");
            return FormattableString.Invariant($"edge|{geometry.Identity()}|") +
                string.Join("|", ends.Take(6).Append(geometry.GetLength3(ends[6], ends[7])).Select(SourceNumber));
        }
        finally { ComObjects.Release(curve); }
    }

    // Model geometry SolidWorks recomputes: rounded to a nanometre, and no negative zero.
    private static string SourceNumber(double value) => double.IsFinite(value)
        ? (Math.Round(value, 9) + 0.0).ToString("R", CultureInfo.InvariantCulture)
        : throw new IOException("The source of a sketch relation could not be verified.");

    /// <summary>What the sketch's external references are and whether each is linked, locked, broken or dangling; null when it has
    /// none. In context and out of context read the same: which documents are open is not the part's content.</summary>
    private static string? ExternalReferenceRow(Feature feature, string name)
    {
        var count = feature.ListExternalFileReferencesCount();
        if (count == 0)
            return null;
        feature.ListExternalFileReferences2(out var models, out var components, out var features, out var data, out var status,
            out var entities, out var featureComponents, out var option, out var configuration);
        // The referenced component's path is left out: SolidWorks reports it empty while that part is not loaded.
        object?[][] columns = [.. new[] { models, features, data, status, entities, featureComponents }.Select(ComObjects.AsArray)];
        _ = components;
        if (columns.Any(column => column.Length != count))
            throw new IOException($"The external references of sketch '{name}' could not be verified.");
        var rows = Enumerable.Range(0, count).Select(index => JsonSerializer.Serialize(new[]
        {
            // The file name only: a private copy of the assembly and its parts keeps it, not the folder.
            Path.GetFileName(columns[0][index] as string),
            columns[1][index] as string,
            columns[2][index] as string,
            columns[3][index] switch
            {
                (int)swExternalReferenceStatus_e.swExternalReferenceOutOfContext => "linked",
                (int)swExternalReferenceStatus_e.swExternalReferenceInContext => "linked",
                int other => other.ToString(CultureInfo.InvariantCulture),
                _ => throw new IOException($"The external reference status of sketch '{name}' could not be verified."),
            },
            columns[4][index] as string,
            columns[5][index] as string,
        }, Plain)).Order(StringComparer.Ordinal);
        return FormattableString.Invariant($"external-references|{option}|{configuration}|") + string.Join(";", rows);
    }

    private static readonly JsonSerializerOptions Plain = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal static string RelationName(int type) => Enum.IsDefined((swConstraintType_e)type)
        ? ((swConstraintType_e)type).ToString()["swConstraintType_".Length..].ToLowerInvariant()
        : FormattableString.Invariant($"type {type}");

    private static string EntityName(SketchRelation relation, int index)
    {
        object?[] types;
        try { types = ComObjects.AsArray(relation.GetEntitiesType()); }
        catch (Exception error) when (IsComFailure(error))
        {
            return "unidentified";
        }
        return index < types.Length && types[index] is int type && Enum.IsDefined((swSketchRelationEntityTypes_e)type)
            ? ((swSketchRelationEntityTypes_e)type).ToString()["swSketchRelationEntityType_".Length..].ToLowerInvariant()
            : "unidentified";
    }

    private static string Id(object? value, int relation, string sketch) => value is int[] { Length: 2 } pair
        ? FormattableString.Invariant($"{pair[0]}|{pair[1]}")
        : throw new IOException($"An entity of a {RelationName(relation)} relation in sketch '{sketch}' has no stable local identifier.");

    // Marks sketch content the structural comparison cannot verify (blocks, text, unsupported segments, splines other than a
    // complete Equation Driven Curve). The shared reader stays rule-free: only a checkpoint capture classifies it (SPEC/11 §4.2).
    private const string UnverifiableKey = "swagent.unverifiable-geometry";

    private static IOException Unverifiable(string message)
    {
        var error = new IOException(message);
        error.Data[UnverifiableKey] = true;
        return error;
    }

    /// <summary>Whether a structural read failed on geometry the comparison cannot verify, rather than on a read.</summary>
    internal static bool IsUnverifiableGeometry(Exception error) => error.Data[UnverifiableKey] is true;

    internal static string Segment(object? value, bool is3D, string sketch, SplineRecord splines)
    {
        var row = SegmentRow(value, is3D, modelSpace: true, sketch, splines, evidence: null);
        return row.CanonicalRow;
    }

    private static GeometryRow SegmentRow(object? value, bool is3D, bool modelSpace, string sketch, SplineRecord splines,
        NativeCurveEvidence? evidence)
    {
        if (value is not SketchSegment segment)
            throw new IOException($"Sketch '{sketch}' contains an unidentified segment.");
        var construction = segment.ConstructionGeometry;
        return value switch
        {
            SketchLine line => new($"line|{construction}|{ReadPoint(line.GetStartPoint2())}|{ReadPoint(line.GetEndPoint2())}"),
            SketchArc arc when !is3D => arc.IsCircle() != 0
                ? new($"circle|{construction}|{ReadPoint(arc.GetCenterPoint2())}|{Number(arc.GetRadius())}")
                : new($"arc|{construction}|{ReadPoint(arc.GetCenterPoint2())}|{Number(arc.GetRadius())}|{arc.GetRotationDir()}|" +
                    $"{ReadPoint(arc.GetStartPoint2())}|{ReadPoint(arc.GetEndPoint2())}"),
            // Routes that did not opt in never call the spline APIs: they refuse every spline as before.
            SketchSpline spline when splines != SplineRecord.Refused && !is3D =>
                Spline(spline, segment, construction, modelSpace, sketch, evidence),
            _ => throw Unverifiable($"Sketch '{sketch}' includes {SegmentName(segment, is3D)} segment whose live geometry " +
                "cannot be verified."),
        };
    }

    private static string SegmentName(SketchSegment segment, bool is3D)
    {
        int type;
        try { type = segment.GetType(); }
        catch (Exception error) when (IsComFailure(error))
        {
            return is3D ? "a 3D unidentified" : "an unidentified";
        }
        var name = (swSketchSegments_e)type switch
        {
            swSketchSegments_e.swSketchLINE => "line",
            swSketchSegments_e.swSketchARC => "arc",
            swSketchSegments_e.swSketchELLIPSE => "ellipse",
            swSketchSegments_e.swSketchSPLINE => "spline",
            swSketchSegments_e.swSketchTEXT => "text",
            swSketchSegments_e.swSketchPARABOLA => "parabola",
            _ => FormattableString.Invariant($"type {type}"),
        };
        return is3D ? "a 3D " + name : (name[0] is 'a' or 'e' ? "an " : "a ") + name;
    }

    /// <summary>Only an Equation Driven Curve has a complete readable definition: its equation, range, placement
    /// and end locks, compared together with the exact native B-spline SolidWorks solved from them.</summary>
    /// <remarks>Every value is read through typed interop or checked by type before use. A COM, cast or array marshaling
    /// failure becomes an <see cref="IOException"/> naming only the sketch and the stage, never equation text or values.</remarks>
    private static GeometryRow Spline(SketchSpline spline, SketchSegment segment, bool construction, bool modelSpace, string sketch,
        NativeCurveEvidence? evidence)
    {
        object? points = null, curve = null;
        var stage = "the definition";
        try
        {
            if (spline.IsStyleSpline || !spline.GetEquationParameters2(out var x, out var y, out var z, out var start,
                    out var end, out var angleRange, out var rotation, out var xOffset, out var yOffset, out var lockStart,
                    out var lockEnd))
                throw Unverifiable($"Sketch '{sketch}' includes a spline that is not an Equation Driven Curve. " +
                    "Only an equation-driven spline has a definition that can be verified.");
#if DEBUG
            RecordFixtureRange(sketch, segment, "equation", start, end);
#endif
            stage = "the points";
            points = spline.GetPoints2();
            double[][] coordinates = [.. ComObjects.AsArray(points).Select(PointCoordinates)];
            string[] ends = [.. coordinates.Select(point => string.Join("|", point.Select(Number)))];
            stage = "the handle count";
            var handles = spline.GetSplineHandleCount();
            stage = "the native curve";
            curve = segment.GetCurve();
            var native = NativeCurve(curve, sketch, segment, modelSpace, evidence, coordinates);
            return new(SplineRow(native.Raw), native.Canonical is null ? null : SplineRow(native.Canonical),
                native.TiltedCopy is null ? null : SplineRow(native.TiltedCopy));

            string SplineRow(string nativeCurve) => EquationSpline(construction,
                new(x, y, z, start, end, angleRange, rotation, xOffset, yOffset, lockStart, lockEnd),
                ends, handles, nativeCurve, sketch);
        }
        catch (Exception error) when (IsComFailure(error))
        {
            throw new IOException($"SolidWorks could not report {stage} of an equation-driven spline in sketch '{sketch}' " +
                $"({Failure(error)}).", error);
        }
        finally
        {
            ReleaseItems(points);
            ComObjects.Release(curve);
        }
    }

    private static GeometryRow NativeCurve(object? value, string sketch, SketchSegment segment, bool modelSpace,
        NativeCurveEvidence? evidence, IReadOnlyList<double[]?> sketchEnds)
    {
        if (value is not Curve curve || !curve.GetEndParams(out var start, out var end, out var closed, out var periodic))
            throw new IOException($"The native curve of an equation-driven spline in sketch '{sketch}' could not be read.");
#if DEBUG
        RecordFixtureRange(sketch, segment, "native", start, end);
#endif
        // Native data only: no conversion to cubic, non-rational or non-periodic form.
        var data = curve.GetBCurveParams5(WantCubicIn: false, WantNRational: false, ForceNonPeriodic: false, IsClosed: closed);
        object? controls = null, knots = null;
        try
        {
            if (data is null || !data.GetControlPoints(out controls) || !data.GetKnotPoints(out knots))
                throw new IOException($"The native B-spline of an equation-driven spline in sketch '{sketch}' could not be read.");
            BSplineShape shape = new(curve.Identity(), start, end, closed, periodic, data.Dimension, data.Order, data.Periodic,
                data.ControlPointsCount, data.KnotPointsCount);
            var raw = BSpline(shape, controls, knots, sketch);
            var trace = evidence is { CollectTrace: true } ? Trace(curve, start, end, sketch) : null;
            var atStart = trace?.Samples[0] ?? Evaluate(curve, start, sketch);
            var atEnd = trace?.Samples[^1] ?? Evaluate(curve, end, sketch);
            var support = FullSupportOrigin(shape, controls, knots, sketchEnds, atStart, atEnd, modelSpace,
                reopenedCopy: evidence is { ReopenedCopy: true });
            var resolved = support is { } range
                ? BSpline(shape with { Start = range.First, End = range.Last }, controls, knots, sketch)
                : null;
            var row = new GeometryRow(raw, modelSpace ? resolved : null, modelSpace ? null : resolved);
            evidence?.Record(sketch, row, trace, zeroOrigin: support is { ZeroOrigin: true });
            return row;
        }
        finally { ComObjects.Release(data); }
    }

    /// <summary>The number of points <see cref="Trace"/> evaluates, both ends included.</summary>
    internal const int TraceSamples = 33;

    /// <summary>The native length and <see cref="TraceSamples"/> evenly spaced Cartesian points of a curve across its own
    /// native parameter range, as SolidWorks evaluates them.</summary>
    private static NativeTrace Trace(Curve curve, double start, double end, string sketch)
    {
        var length = curve.GetLength3(start, end);
        var samples = new double[TraceSamples][];
        for (var index = 0; index < TraceSamples; index++)
        {
            var parameter = index == TraceSamples - 1 ? end : start + (end - start) * index / (TraceSamples - 1);
            samples[index] = Evaluate(curve, parameter, sketch);
        }
        if (!double.IsFinite(length) || !(length > 0))
            throw new IOException($"The native length of an equation-driven spline in sketch '{sketch}' could not be read.");
        return new(length, samples);
    }

    private static double[] Evaluate(Curve curve, double parameter, string sketch) =>
        curve.Evaluate2(parameter, 0) is double[] { Length: >= 3 } point &&
            double.IsFinite(point[0]) && double.IsFinite(point[1]) && double.IsFinite(point[2])
            ? [point[0], point[1], point[2]]
            : throw new IOException($"The native curve of an equation-driven spline in sketch '{sketch}' could not be evaluated.");

    /// <summary>A refused COM call or an unexpected late-bound result, as opposed to a lost SolidWorks or a programming
    /// error. A disconnect keeps propagating so the worker sees it; RPC_E_SERVERFAULT is still counted for the job.</summary>
    internal static bool IsComFailure(Exception error)
    {
        ComErrors.NoteServerFault(error);
        return error is COMException com ? !ComErrors.IsDisconnect(com.HResult) :
            error is InvalidComObjectException or InvalidCastException or SafeArrayTypeMismatchException or
                SafeArrayRankMismatchException;
    }

    private static string Failure(Exception error) => error is COMException com
        ? "HRESULT " + ComErrors.Hex(com.HResult)
        : error.GetType().Name;

    internal readonly record struct EquationDefinition(string? X, string? Y, string? Z, double RangeStart, double RangeEnd,
        bool AngleRange, double Rotation, double XOffset, double YOffset, bool LockStart, bool LockEnd);

    internal readonly record struct BSplineShape(int Identity, double Start, double End, bool Closed, bool Periodic,
        int Dimension, int Order, int PeriodicData, int ControlPoints, int Knots);

    // Expressions are JSON-encoded with both row separators escaped, so the text is one field that cannot imitate another.
    private static readonly JsonSerializerOptions EquationText = new() { Encoder = JavaScriptEncoder.Create(Separators()) };

    private static TextEncoderSettings Separators()
    {
        var settings = new TextEncoderSettings(System.Text.Unicode.UnicodeRanges.BasicLatin);
        settings.ForbidCharacters('|', ';');
        return settings;
    }

    /// <summary>One spline row: <c>spline|construction|equation|[x,y,z]|range start|range end|angle range|rotation|x offset|
    /// y offset|start lock|end lock|points|...|handles|count|</c> followed by the <see cref="BSpline"/> fields.</summary>
    internal static string EquationSpline(bool construction, EquationDefinition equation, string[] points, int handles,
        string nativeCurve, string sketch)
    {
        if ((string.IsNullOrWhiteSpace(equation.X) && string.IsNullOrWhiteSpace(equation.Y)) || handles < 0)
            throw Unverifiable($"The definition of an equation-driven spline in sketch '{sketch}' is incomplete.");
        return $"spline|{construction}|equation|{JsonSerializer.Serialize(new[] { equation.X, equation.Y, equation.Z }, EquationText)}|" +
            $"{Number(equation.RangeStart)}|{Number(equation.RangeEnd)}|{equation.AngleRange}|{Number(equation.Rotation)}|" +
            $"{Number(equation.XOffset)}|{Number(equation.YOffset)}|{equation.LockStart}|{equation.LockEnd}|" +
            $"points|{string.Join(";", points)}|handles|{handles}|{nativeCurve}";
    }

    /// <summary>The native B-spline row: <c>bspline|curve type|start|end|closed|dimension|order|control count|knot
    /// count|controls|hash|knots|hash</c>, with the raw trim parameters, control points and knots.</summary>
    internal static string BSpline(BSplineShape shape, object? controls, object? knots, string sketch)
    {
        // A sketch curve lives in model space: three coordinates, plus a weight when rational.
        if (shape.Dimension is not (3 or 4) || shape.Order < 2 || shape.ControlPoints < shape.Order ||
            shape.Periodic || shape.PeriodicData != 0 || shape.Knots != shape.ControlPoints + shape.Order ||
            controls is not double[] points || points.Length != shape.ControlPoints * shape.Dimension || !points.All(double.IsFinite) ||
            knots is not double[] vector || vector.Length != shape.Knots || !vector.All(double.IsFinite) ||
            vector.Zip(vector.Skip(1)).Any(pair => pair.First > pair.Second) || !(vector[0] < vector[^1]) ||
            !double.IsFinite(shape.Start) || !double.IsFinite(shape.End) || !(shape.Start < shape.End))
            throw Unverifiable($"The native B-spline of an equation-driven spline in sketch '{sketch}' is not a complete " +
                "non-periodic definition that can be verified.");
        return FormattableString.Invariant($"bspline|{shape.Identity}|") +
            $"{Number(shape.Start)}|{Number(shape.End)}|{shape.Closed}|" +
            FormattableString.Invariant($"{shape.Dimension}|{shape.Order}|{shape.ControlPoints}|{shape.Knots}|") +
            $"controls|{Hash(points)}|knots|{Hash(vector)}";

        static string Hash(double[] values)
        {
            var bytes = new byte[values.Length * sizeof(double)];
            for (var index = 0; index < values.Length; index++)
                System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(index * sizeof(double)),
                    BitConverter.DoubleToInt64Bits(values[index]));
            return Convert.ToHexStringLower(SHA256.HashData(bytes));
        }
    }

    internal readonly record struct FullSupportRange(double First, double Last, bool ZeroOrigin);

    /// <summary>Uses the actual knot values for an Equation Driven Curve spanning its whole clamped knot support.
    /// SolidWorks reports that range in either absolute or zero-origin form. Other ranges stay raw.</summary>
    /// <remarks>
    /// Every condition must hold. Values are compared at the row's declared precision (<see cref="Number"/>) unless
    /// stated otherwise:
    /// <list type="bullet">
    /// <item>the identity model-to-sketch transform for live canonicalization. The reopened-copy proof also permits
    /// its existing zero-origin candidate on other planes, subject to the same endpoint checks and full trace;</item>
    /// <item>an open, non-periodic, non-rational curve with three coordinates per control point and consistent counts;</item>
    /// <item>finite, nondecreasing knots whose first and last <c>order</c> knots are bitwise equal and whose next knot in
    /// from each end differs (an exact clamped multiplicity);</item>
    /// <item>a first knot that is not zero, so the absolute and the zero-origin forms differ;</item>
    /// <item>a range of <c>[first knot, last knot]</c> or <c>[0, last knot - first knot]</c>;</item>
    /// <item>exactly two sketch end points, in order, on the first and last control points;</item>
    /// <item>the curve evaluated at its own reported start and end on the same first and last control points, so both
    /// ends of the reported range are the ends of the full clamped curve.</item>
    /// </list>
    /// A partial trim, a shifted or reversed range of the same span, or any other origin stays raw. The canonical row
    /// preserves the curve type, closure, counts, exact hashes of the control points and knots, equation definition and
    /// sketch end points. For a reopened copy requiring rebasing, native length and sampled points must also match.
    /// Sketch endpoints are compared directly with model-space control points. The separate tilted-copy candidate
    /// never enters live content or an approved content hash.
    /// </remarks>
    internal static FullSupportRange? FullSupportOrigin(BSplineShape shape, object? controls, object? knots,
        IReadOnlyList<double[]?> sketchEnds, double[]? atStart, double[]? atEnd, bool modelSpace = true,
        bool reopenedCopy = false)
    {
        if ((!modelSpace && !reopenedCopy) || shape.Closed || shape.Periodic || shape.PeriodicData != 0 || shape.Dimension != 3 || shape.Order < 2 ||
            shape.ControlPoints < shape.Order || shape.Knots != shape.ControlPoints + shape.Order ||
            controls is not double[] points || points.Length != shape.ControlPoints * 3 || !points.All(double.IsFinite) ||
            knots is not double[] vector || vector.Length != shape.Knots || !vector.All(double.IsFinite) ||
            !double.IsFinite(shape.Start) || !double.IsFinite(shape.End))
            return null;
        for (var index = 1; index < vector.Length; index++)
        {
            if (vector[index] < vector[index - 1])
                return null;
        }
        double first = vector[0], last = vector[^1];
        if (!(first < last) || Same(first, 0))
            return null;
        for (var index = 0; index < shape.Order; index++)
        {
            if (BitConverter.DoubleToInt64Bits(vector[index]) != BitConverter.DoubleToInt64Bits(first) ||
                BitConverter.DoubleToInt64Bits(vector[^(index + 1)]) != BitConverter.DoubleToInt64Bits(last))
                return null;
        }
        if (vector[shape.Order] == first || vector[^(shape.Order + 1)] == last)
            return null;
        var absolute = modelSpace && AtKnot(shape.Start, first) && AtKnot(shape.End, last);
        var zeroOrigin = !absolute && Same(shape.Start, 0) && Same(shape.End, last - first);
        if (!absolute && !zeroOrigin)
            return null;
        if (sketchEnds is not [var from, var to] ||
            !On(from, points.AsSpan(0, 3)) || !On(to, points.AsSpan(points.Length - 3, 3)) ||
            !On(atStart, points.AsSpan(0, 3)) || !On(atEnd, points.AsSpan(points.Length - 3, 3)))
            return null;
        return new(first, last, zeroOrigin);

        // Absolute end parameters can land one ULP across a row rounding boundary.
        static bool AtKnot(double parameter, double knot) =>
            Same(parameter, knot) || parameter == Math.BitDecrement(knot) || parameter == Math.BitIncrement(knot);

        static bool On(double[]? point, ReadOnlySpan<double> control) =>
            point is { Length: 3 } && double.IsFinite(point[0]) && double.IsFinite(point[1]) && double.IsFinite(point[2]) &&
            Same(point[0], control[0]) && Same(point[1], control[1]) && Same(point[2], control[2]);
    }

    /// <summary>Equal at the row's declared precision: the same recorded <see cref="Number"/>.</summary>
    private static bool Same(double left, double right) =>
        double.IsFinite(left) && double.IsFinite(right) && Unsigned(Math.Round(left, 12)) == Unsigned(Math.Round(right, 12));

    /// <summary>A curve's native length and evaluated Cartesian points across its own native parameter range.</summary>
    internal sealed record NativeTrace(double Length, double[][] Samples);

    /// <summary>The first difference between two native traces at the row's declared precision, with only its size, or
    /// null when they are equal.</summary>
    internal static string? TraceDifference(NativeTrace live, NativeTrace copy)
    {
        if (!Same(live.Length, copy.Length))
            return FormattableString.Invariant($"native length differs by {Math.Abs(live.Length - copy.Length):G3}");
        if (live.Samples.Length != copy.Samples.Length)
            return "a different number of native samples";
        for (var index = 0; index < live.Samples.Length; index++)
        {
            double[] before = live.Samples[index], after = copy.Samples[index];
            if (before.Length != 3 || after.Length != 3)
                return FormattableString.Invariant($"native sample {index} is incomplete");
            if (!Same(before[0], after[0]) || !Same(before[1], after[1]) || !Same(before[2], after[2]))
                return FormattableString.Invariant($"native sample {index} differs by ") +
                    Math.Sqrt(Math.Pow(before[0] - after[0], 2) + Math.Pow(before[1] - after[1], 2) +
                        Math.Pow(before[2] - after[2], 2)).ToString("G3", CultureInfo.InvariantCulture);
        }
        return null;
    }

    /// <summary>What the owned checkpoint's reopened copy comparison reads beside the exact rows: the native trace of each
    /// Equation Driven Curve, keyed by sketch and native row, and for the copy the curves whose zero-origin full-support
    /// reading <see cref="FullSupportOrigin"/> recorded at the absolute support.</summary>
    internal sealed class NativeCurveEvidence(bool copy, bool collectTrace = true, bool useTiltedCopyRule = false)
    {
        private readonly Dictionary<string, NativeTrace> _traces = new(StringComparer.Ordinal);
        private readonly HashSet<string> _rebased = new(StringComparer.Ordinal);
        private bool _unstable;

        internal bool ReopenedCopy { get; } = copy;
        internal bool CollectTrace { get; } = collectTrace;
        internal bool HasTiltedCopyRebase { get; private set; }

        internal bool HasCurves { get; private set; }

        internal LivePartStructure? RawStructure { get; set; }
        internal LivePartStructure? TiltedCopyStructure { get; set; }

        /// <summary>Restores what has been recorded as of now, for a walk whose readings are thrown away.</summary>
        internal Action Mark()
        {
            var (traces, rebased) = (new Dictionary<string, NativeTrace>(_traces, StringComparer.Ordinal), _rebased.ToArray());
            var (unstable, curves, tilted) = (_unstable, HasCurves, HasTiltedCopyRebase);
            var (raw, copy) = (RawStructure, TiltedCopyStructure);
            return () =>
            {
                _traces.Clear();
                foreach (var (key, trace) in traces)
                    _traces.Add(key, trace);
                _rebased.Clear();
                _rebased.UnionWith(rebased);
                (_unstable, HasCurves, HasTiltedCopyRebase) = (unstable, curves, tilted);
                (RawStructure, TiltedCopyStructure) = (raw, copy);
            };
        }

        /// <summary>The number of distinct curves whose copy reading was rebased.</summary>
        internal int Rebased => _rebased.Count;

        internal void Record(string sketch, GeometryRow row, NativeTrace? trace, bool zeroOrigin)
        {
            HasCurves = true;
            HasTiltedCopyRebase |= row.TiltedCopy is not null;
            var rebased = ReopenedCopy && zeroOrigin && (row.Canonical is not null || useTiltedCopyRule);
            if (trace is null && !rebased)
                return;
            var key = sketch + "\n" + (useTiltedCopyRule ? row.TiltedCopyRow : row.CanonicalRow);
            if (rebased)
                _rebased.Add(key);
            if (trace is null)
                return;
            // Relations can refer to the same curve. Every reading must trace the same curve.
            if (_traces.TryGetValue(key, out var earlier))
                _unstable |= TraceDifference(earlier, trace) is not null;
            else
                _traces.Add(key, trace);
        }

        /// <summary>Null when both reads hold the same curves with the same native length and points; otherwise the
        /// first difference, with only its size.</summary>
        internal static string? Difference(NativeCurveEvidence live, NativeCurveEvidence copy)
        {
            if (live._unstable || copy._unstable)
                return "a curve traced differently when it was read again";
            foreach (var (key, trace) in live._traces.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                if (!copy._traces.TryGetValue(key, out var other))
                    return "a curve read only in the live part";
                if (TraceDifference(trace, other) is { } difference)
                    return difference;
            }
            return copy._traces.Keys.Any(key => !live._traces.ContainsKey(key)) ? "a curve read only in the copy" : null;
        }
    }


    private static string ReadPoint(object? point)
    {
        try { return Point(point); }
        finally { ComObjects.Release(point); }
    }

    private static string Point(object? point) => point is SketchPoint coordinate
        ? $"{Number(coordinate.X)}|{Number(coordinate.Y)}|{Number(coordinate.Z)}"
        : throw new IOException("A sketch point could not be verified.");

    private static double[] PointCoordinates(object? point) => point is SketchPoint coordinate
        ? [coordinate.X, coordinate.Y, coordinate.Z]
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
