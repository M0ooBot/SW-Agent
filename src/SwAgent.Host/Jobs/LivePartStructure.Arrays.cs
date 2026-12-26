using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
#if DEBUG
using SwAgent.Internal;
#endif

namespace SwAgent.Host.Jobs;

internal sealed partial record LivePartStructure
{
    // Value counts per entity in ISketch.GetLines2, GetArcs2 and GetUserPoints2: line and layer styles first, then the geometry.
    private const int LineValues = 12, ArcValues = 16, UserPointValues = 8;

    /// <summary>
    /// The geometry rows of a 2D sketch from SolidWorks' arrays: the positions of its points; then each line's construction flag
    /// and ends, and each arc's or circle's construction flag, centre, start, end and direction, each kind sorted. A circle's
    /// radius is the distance from its centre to its start. Null when the arrays do not cover the whole sketch, which is then
    /// read object by object: a segment that is neither line nor arc, lines (or arcs and circles) that do not all have the same
    /// construction flag, a count that does not match its array, or a sketch point that is not the end, the centre or a user
    /// point of the rows.
    /// </summary>
    /// <remarks>
    /// The arrays carry no construction flag, and nothing says their order is that of the segments, which carry it. So the arrays
    /// are used only where every entity of one array has the same flag: then each row's flag is right whatever either order is,
    /// and the sorted rows hold what the object reading's sorted rows hold, and no order has to stay put.
    /// </remarks>
    /// <remarks>
    /// The sketch's point count must equal the number of distinct positions of those points. Each such position holds at least
    /// one point, so an equal count means every point is at one of them and no point is left out; two unmerged points in one
    /// place, or a point of any other kind, raise the count and the sketch is read object by object.
    /// </remarks>
    private static string[]? ReadSketchArrays(Sketch sketch, object?[] segments, Feature feature)
    {
        const short noHatch = (short)swCrossHatchFilter_e.swCrossHatchExclude;
        var flags = new (int Type, bool Construction)[segments.Length];
        for (var index = 0; index < segments.Length; index++)
        {
            if (segments[index] is not SketchSegment segment)
                return FellBack(feature, "an unidentified segment");
            var type = segment.GetType();
            if (type is not ((int)swSketchSegments_e.swSketchLINE or (int)swSketchSegments_e.swSketchARC))
                return FellBack(feature, "a segment that is neither a line nor an arc");
            flags[index] = (type, segment.ConstructionGeometry);
        }

        var lineCount = flags.Count(item => item.Type == (int)swSketchSegments_e.swSketchLINE);
        var arcCount = flags.Length - lineCount;
        var lineFlags = flags.Where(item => item.Type == (int)swSketchSegments_e.swSketchLINE).Select(item => item.Construction)
            .Distinct().ToArray();
        var arcFlags = flags.Where(item => item.Type == (int)swSketchSegments_e.swSketchARC).Select(item => item.Construction)
            .Distinct().ToArray();
        if (lineFlags.Length > 1 || arcFlags.Length > 1)
            return FellBack(feature, "segments of one kind with mixed construction flags");
        if (sketch.GetLineCount2(noHatch) != lineCount || sketch.GetArcCount() != arcCount)
            return FellBack(feature, "line and arc counts that differ from the segments");
        var userCount = sketch.GetUserPointsCount();
        if (Values(sketch.GetLines2(noHatch), lineCount * LineValues) is not { } lines ||
            Values(sketch.GetArcs2(), arcCount * ArcValues) is not { } arcs ||
            userCount < 0 || Values(sketch.GetUserPoints2(), userCount * UserPointValues) is not { } userPoints)
            return FellBack(feature, "an array that does not match its count");

        var positions = new SortedSet<string>(StringComparer.Ordinal);
        var lineRows = new string[lineCount];
        for (var index = 0; index < lineCount; index++)
        {
            var at = index * LineValues;
            var (start, end) = (Triple(lines, at + 6), Triple(lines, at + 9));
            positions.Add(start);
            positions.Add(end);
            lineRows[index] = $"ends|{lineFlags[0]}|{start}|{end}";
        }

        var arcRows = new string[arcCount];
        for (var index = 0; index < arcCount; index++)
        {
            var at = index * ArcValues;
            var (start, end, center) = (Triple(arcs, at + 6), Triple(arcs, at + 9), Triple(arcs, at + 12));
            positions.Add(center);
            // A full circle starts where it ends, and that place is not one of the sketch's points.
            if (start != end)
            {
                positions.Add(start);
                positions.Add(end);
            }

            arcRows[index] = $"curve|{arcFlags[0]}|{center}|{start}|{end}|{Number(arcs[at + 15])}";
        }

        for (var index = 0; index < userCount; index++)
            positions.Add(Triple(userPoints, index * UserPointValues + 5));
        if (sketch.GetSketchPointsCount2() != positions.Count)
            return FellBack(feature, "sketch points that are not all ends, centres or user points");

#if DEBUG
        ArrayReport?.Compare(feature, sketch, segments, positions, lines, arcs);
#endif
        return [.. positions, .. lineRows.Order(StringComparer.Ordinal), .. arcRows.Order(StringComparer.Ordinal)];

        // The rows are compared only between two reads of the live part and are never stored, and they are counted against the
        // sketch's points: a "-0" here would make two places of one shared point.
        static string Triple(double[] values, int at) => $"{Signless(values[at])}|{Signless(values[at + 1])}|{Signless(values[at + 2])}";

        static double[]? Values(object? value, int expected) => value switch
        {
            double[] values when values.Length == expected => values,
            null or Array { Length: 0 } when expected == 0 => [],
            _ => null,
        };

        static string[]? FellBack(Feature feature, string reason)
        {
#if DEBUG
            ArrayReport?.FellBack(feature.Name, reason);
#endif
            return null;
        }
    }

    private static string Signless(double value) => Number(Unsigned(Math.Round(value, 12)));

#if DEBUG
    /// <summary>Debug only, set by the comparison job: what the array reading of each sketch on this thread met.</summary>
    [ThreadStatic] internal static ArraySketchReport? ArrayReport;

    /// <summary>
    /// Debug only. Reads each sketch that the arrays covered a second time, object by object, and records every difference:
    /// every line, arc and circle the object reading holds must be in the arrays once, whatever the order, and nothing else.
    /// An array that lags behind an unrebuilt change shows here.
    /// </summary>
    internal sealed class ArraySketchReport
    {
        private const int Shown = 50;

        internal List<string> ByArray { get; } = [];
        internal SortedDictionary<string, string> ByObject { get; } = new(StringComparer.Ordinal);
        internal List<string> Differences { get; } = [];
        internal int DifferenceCount { get; private set; }

        internal void FellBack(string sketch, string reason) => ByObject[sketch] = reason;

        internal void Compare(Feature feature, Sketch sketch, object?[] segments, SortedSet<string> positions, double[] lines,
            double[] arcs)
        {
            var name = feature.Name;
            ByArray.Add(name);
            var points = sketch.GetSketchPoints2();
            try
            {
                var read = ComObjects.AsArray(points).Select(point => SignlessRow(Point(point))).Order(StringComparer.Ordinal).ToArray();
                if (!read.SequenceEqual(positions, StringComparer.Ordinal))
                    Differ($"sketch '{name}': points by object [{string.Join(", ", read.Except(positions).Take(3))}], " +
                        $"by array [{string.Join(", ", positions.Except(read).Take(3))}], {read.Length} and {positions.Count}");
            }
            finally { ReleaseItems(points); }

            var lineRows = Enumerable.Range(0, lines.Length / LineValues).Select(index => index * LineValues).ToList();
            var arcRows = Enumerable.Range(0, arcs.Length / ArcValues).Select(index => index * ArcValues).ToList();
            foreach (var segment in segments)
            {
                if (segment is SketchLine straight)
                {
                    var (start, end) = (SignlessRow(ReadPoint(straight.GetStartPoint2())), SignlessRow(ReadPoint(straight.GetEndPoint2())));
                    Take(lineRows, at => At(lines, at + 6) == start && At(lines, at + 9) == end, $"line {start} to {end}");
                }
                else if (segment is SketchArc curved)
                {
                    var center = SignlessRow(ReadPoint(curved.GetCenterPoint2()));
                    var radius = curved.GetRadius();
                    var circle = curved.IsCircle() != 0;
                    var (start, end, direction) = circle ? ("", "", 0)
                        : (SignlessRow(ReadPoint(curved.GetStartPoint2())), SignlessRow(ReadPoint(curved.GetEndPoint2())),
                            curved.GetRotationDir());
                    Take(arcRows, at => At(arcs, at + 12) == center &&
                        Math.Abs(radius - Math.Sqrt(Math.Pow(arcs[at + 6] - arcs[at + 12], 2) +
                            Math.Pow(arcs[at + 7] - arcs[at + 13], 2) + Math.Pow(arcs[at + 8] - arcs[at + 14], 2))) <= 1e-9 &&
                        (circle ? At(arcs, at + 6) == At(arcs, at + 9)
                            : At(arcs, at + 6) == start && At(arcs, at + 9) == end && (int)arcs[at + 15] == direction),
                        circle ? FormattableString.Invariant($"circle at {center} of radius {radius:R}") : $"arc {start} to {end}");
                }
                else
                {
                    Differ($"sketch '{name}': a segment the arrays took for a line or an arc is neither");
                }
            }

            foreach (var at in lineRows)
                Differ($"sketch '{name}': only the arrays hold a line {At(lines, at + 6)} to {At(lines, at + 9)}");
            foreach (var at in arcRows)
                Differ($"sketch '{name}': only the arrays hold an arc at {At(arcs, at + 12)}");

            static string At(double[] values, int at) => $"{Signless(values[at])}|{Signless(values[at + 1])}|{Signless(values[at + 2])}";
            static string SignlessRow(string row) => Unsigned([row])[0];

            void Take(List<int> rows, Predicate<int> matches, string what)
            {
                var found = rows.FindIndex(matches);
                if (found < 0)
                    Differ($"sketch '{name}': the arrays do not hold the {what}");
                else
                    rows.RemoveAt(found);
            }
        }

        private void Differ(string what)
        {
            if (++DifferenceCount <= Shown)
                Differences.Add(what);
        }
    }
#endif
}
