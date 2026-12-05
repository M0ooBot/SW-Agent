#if DEBUG
using SolidWorks.Interop.sldworks;

namespace SwAgent.Host.Jobs;

internal sealed partial record LivePartStructure
{
    [ThreadStatic] private static List<FixtureRawRange>? _fixtureRanges;
    [ThreadStatic] private static Action<FixtureRawRange>? _observeFixtureRange;
    [ThreadStatic] private static int? _fixtureSketchId;
    [ThreadStatic] private static List<FixtureSketchProfile>? _fixtureSketchProfiles;

    internal sealed record FixtureSketchProfile(int FeatureId, string Name, int EquationDrivenCurves, int Arcs);

    private static void RecordFixtureSketchId(Feature feature)
    {
        if (_fixtureRanges is not null)
            _fixtureSketchId = feature.GetID();
    }

    private static void RecordFixtureSketchProfile(Feature feature, GeometryRow[] rows)
    {
        if (_fixtureSketchProfiles is not { } profiles)
            return;

        // Count segment rows, before adding any relation references to the Exact sketch block.
        var equations = rows.Count(row => row.CanonicalRow.StartsWith("spline|", StringComparison.Ordinal) &&
            row.CanonicalRow.Contains("|equation|", StringComparison.Ordinal));
        var arcs = rows.Count(row => row.CanonicalRow.StartsWith("arc|", StringComparison.Ordinal));
        profiles.Add(new(feature.GetID(), feature.Name, equations, arcs));
    }

    internal static (string Content, FixtureSketchProfile[] Profiles) MeasureFixtureSketchProfiles(Func<string> capture)
    {
        if (_fixtureSketchProfiles is not null)
            throw new InvalidOperationException("A fixture is already measuring sketch profiles on this worker STA.");
        var profiles = new List<FixtureSketchProfile>();
        _fixtureSketchProfiles = profiles;
        try { return (capture(), [.. profiles]); }
        finally { _fixtureSketchProfiles = null; }
    }

    private static void RecordFixtureRange(string sketch, SketchSegment segment, string range, double start, double end)
    {
        if (_fixtureRanges is not { } ranges)
            return;
        if (_fixtureSketchId is not int featureId || segment.GetID() is not int[] { Length: 2 } id)
            throw new IOException($"Sketch '{sketch}' has no stable native fixture segment identity.");
        var observed = new FixtureRawRange(sketch, featureId, id[0], id[1], range,
            BitConverter.DoubleToInt64Bits(start), BitConverter.DoubleToInt64Bits(end));
        ranges.Add(observed);
        _observeFixtureRange?.Invoke(observed);
    }

    internal sealed record FixtureRawRange(string Sketch, int FeatureId, int SegmentId0, int SegmentId1, string Range,
        long StartBits, long EndBits)
    {
        public double Start => BitConverter.Int64BitsToDouble(StartBits);
        public double End => BitConverter.Int64BitsToDouble(EndBits);
    }

    internal static (string Content, FixtureRawRange[] Ranges) MeasureFixtureRanges(Func<string> capture,
        Action<FixtureRawRange[]>? retainObservedRanges = null, Action<FixtureRawRange>? observeRange = null)
    {
        if (_fixtureRanges is not null)
            throw new InvalidOperationException("A fixture is already measuring curve ranges on this worker STA.");
        var ranges = new List<FixtureRawRange>();
        _fixtureRanges = ranges;
        _observeFixtureRange = observeRange;
        try
        {
            var content = capture();
            var distinct = ranges.GroupBy(row => (row.Sketch, row.FeatureId, row.SegmentId0, row.SegmentId1, row.Range))
                .Select(group => group.Distinct().Single())
                .OrderBy(row => row.Sketch, StringComparer.Ordinal).ThenBy(row => row.FeatureId)
                .ThenBy(row => row.SegmentId0).ThenBy(row => row.SegmentId1).ThenBy(row => row.Range, StringComparer.Ordinal);
            return (content, [.. distinct]);
        }
        finally
        {
            _fixtureRanges = null;
            _observeFixtureRange = null;
            retainObservedRanges?.Invoke([.. ranges.Distinct()]);
        }
    }
}
#endif
