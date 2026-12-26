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
    /// The geometry rows of a 2D sketch from SolidWorks' arrays: the positions of its points; then, in SolidWorks' own order and
    /// never sorted, each segment's kind and construction flag, each line's ends, and each arc's or circle's centre, start, end and
    /// direction. A circle's radius is the distance from its centre to its start. Null when the arrays do not cover the whole
    /// sketch, which is then read object by object: a segment that is neither line nor arc, a count that does not match its
    /// array, or a sketch point that is not the end, the centre or a user point of the rows.
    /// </summary>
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
                return FellBack("an unidentified segment");
            var type = segment.GetType();
            if (type is not ((int)swSketchSegments_e.swSketchLINE or (int)swSketchSegments_e.swSketchARC))
                return FellBack("a segment that is neither a line nor an arc");
            flags[index] = (type, segment.ConstructionGeometry);
        }

        var lineCount = flags.Count(item => item.Type == (int)swSketchSegments_e.swSketchLINE);
        var arcCount = flags.Length - lineCount;
        if (sketch.GetLineCount2(noHatch) != lineCount || sketch.GetArcCount() != arcCount)
            return FellBack("line and arc counts that differ from the segments");
        var userCount = sketch.GetUserPointsCount();
        if (Values(sketch.GetLines2(noHatch), lineCount * LineValues) is not { } lines ||
            Values(sketch.GetArcs2(), arcCount * ArcValues) is not { } arcs ||
            userCount < 0 || Values(sketch.GetUserPoints2(), userCount * UserPointValues) is not { } userPoints)
            return FellBack("an array that does not match its count");

        var positions = new SortedSet<string>(StringComparer.Ordinal);
        var lineRows = new string[lineCount];
        for (var index = 0; index < lineCount; index++)
        {
            var at = index * LineValues;
            var (start, end) = (Triple(lines, at + 6), Triple(lines, at + 9));
            positions.Add(start);
            positions.Add(end);
            lineRows[index] = $"ends|{start}|{end}";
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

            arcRows[index] = $"curve|{center}|{start}|{end}|{Number(arcs[at + 15])}";
        }

        for (var index = 0; index < userCount; index++)
            positions.Add(Triple(userPoints, index * UserPointValues + 5));
        if (sketch.GetSketchPointsCount2() != positions.Count)
            return FellBack("sketch points that are not all ends, centres or user points");

#if DEBUG
        ArrayReport?.Compare(feature, sketch, segments, positions, lines, arcs);
#endif
        return [.. positions, .. flags.Select(item => $"entity|{item.Type}|{item.Construction}"), .. lineRows, .. arcRows];

        static string Triple(double[] values, int at) => $"{Number(values[at])}|{Number(values[at + 1])}|{Number(values[at + 2])}";

        static double[]? Values(object? value, int expected) => value switch
        {
            double[] values when values.Length == expected => values,
            null or Array { Length: 0 } when expected == 0 => [],
            _ => null,
        };

        static string[]? FellBack(string reason)
        {
#if DEBUG
            ArrayReport?.FellBack(reason);
#endif
            return null;
        }
    }

#if DEBUG
    /// <summary>Debug only, set by the comparison job: what the array reading of each sketch on this thread met.</summary>
    [ThreadStatic] internal static ArraySketchReport? ArrayReport;

    /// <summary>
    /// Debug only. Reads each sketch that the arrays covered a second time, object by object, and records every difference.
    /// The k-th line of the arrays must be the k-th line among the segments, and the arcs likewise: then equal flags and equal
    /// arrays mean equal flag and geometry pairs, which is at least what the sorted rows of the object reading compare.
    /// </summary>
    internal sealed class ArraySketchReport
    {
        private const int Shown = 50;

        internal int ByArray { get; private set; }
        internal SortedDictionary<string, int> Fallbacks { get; } = new(StringComparer.Ordinal);
        internal List<string> Differences { get; } = [];
        internal int DifferenceCount { get; private set; }

        internal void FellBack(string reason) => Fallbacks[reason] = Fallbacks.GetValueOrDefault(reason) + 1;

        internal void Compare(Feature feature, Sketch sketch, object?[] segments, SortedSet<string> positions, double[] lines,
            double[] arcs)
        {
            ByArray++;
            var name = feature.Name;
            var points = sketch.GetSketchPoints2();
            try
            {
                var read = ComObjects.AsArray(points).Select(Point).Order(StringComparer.Ordinal).ToArray();
                if (!read.SequenceEqual(positions, StringComparer.Ordinal))
                    Differ($"sketch '{name}': points by object [{string.Join(", ", read.Except(positions).Take(3))}], " +
                        $"by array [{string.Join(", ", positions.Except(read).Take(3))}], {read.Length} and {positions.Count}");
            }
            finally { ReleaseItems(points); }

            int line = 0, arc = 0;
            foreach (var segment in segments)
            {
                if (segment is SketchLine straight)
                {
                    var at = line++ * LineValues;
                    Same($"line {line} start", ReadPoint(straight.GetStartPoint2()), lines, at + 6);
                    Same($"line {line} end", ReadPoint(straight.GetEndPoint2()), lines, at + 9);
                }
                else if (segment is SketchArc curved)
                {
                    var at = arc++ * ArcValues;
                    Same($"arc {arc} centre", ReadPoint(curved.GetCenterPoint2()), arcs, at + 12);
                    var radius = curved.GetRadius();
                    var derived = Math.Sqrt(Math.Pow(arcs[at + 6] - arcs[at + 12], 2) + Math.Pow(arcs[at + 7] - arcs[at + 13], 2) +
                        Math.Pow(arcs[at + 8] - arcs[at + 14], 2));
                    if (!(Math.Abs(radius - derived) <= 1e-9))
                        Differ(FormattableString.Invariant($"sketch '{name}': arc {arc} radius {radius:R}, from the array {derived:R}"));
                    if (curved.IsCircle() != 0)
                        continue;
                    Same($"arc {arc} start", ReadPoint(curved.GetStartPoint2()), arcs, at + 6);
                    Same($"arc {arc} end", ReadPoint(curved.GetEndPoint2()), arcs, at + 9);
                    if (curved.GetRotationDir() != (int)arcs[at + 15])
                        Differ($"sketch '{name}': arc {arc} direction");
                }
                else
                {
                    Differ($"sketch '{name}': a segment the arrays took for a line or an arc is neither");
                }
            }

            void Same(string what, string read, double[] values, int at)
            {
                var listed = $"{Number(values[at])}|{Number(values[at + 1])}|{Number(values[at + 2])}";
                if (read != listed)
                    Differ($"sketch '{name}': {what} is {read} by object and {listed} by array");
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
