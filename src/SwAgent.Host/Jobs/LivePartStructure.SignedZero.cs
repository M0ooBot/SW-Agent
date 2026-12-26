using System.Text.RegularExpressions;

namespace SwAgent.Host.Jobs;

/// <summary>
/// Negative zero. SolidWorks can report a coordinate as zero, or as a value a hair below zero, one time and as zero or a
/// hair above it the next (a forced rebuild is enough). The first prints "-0" and the second "0", so two readings of an
/// unchanged part differ as text while they are equal as numbers. Every comparison reads both as "0".
/// </summary>
/// <remarks>The rows that are captured keep their sign, so that <c>LivePartState.NativeContentSha256</c>, which is written
/// to backup manifests, stays byte for byte what earlier versions wrote. Comparisons normalise here instead.</remarks>
internal sealed partial record LivePartStructure
{
    internal static double Unsigned(double value) => value == 0 ? 0 : value;

    /// <summary>The same structure with every "-0" field read as "0". A real difference, however small, stays.</summary>
    internal LivePartStructure Unsigned() => this with { Sketches = Unsigned(Sketches) };

    /// <summary>Sketch rows with every "-0" field read as "0", in the order rows without a sign would have been given.</summary>
    internal static string[] Unsigned(string[] rows)
    {
        string[]? changed = null;
        for (var index = 0; index < rows.Length; index++)
        {
            // A sketch's name is the user's text.
            if (rows[index].StartsWith("sketch|", StringComparison.Ordinal) ||
                !rows[index].Contains("-0", StringComparison.Ordinal))
                continue;
            var row = SignedZeroField().Replace(rows[index], "0");
            if (row != rows[index])
                (changed ??= [.. rows])[index] = row;
        }

        if (changed is null)
            return rows;
        // Rows of one kind are recorded in text order, and "-0" sorts before "0".
        for (int start = 0, end; start < changed.Length; start = end)
        {
            var kind = Kind(changed[start]);
            for (end = start + 1; end < changed.Length && Kind(changed[end]) == kind; end++) { }
            Array.Sort(changed, start, end - start, StringComparer.Ordinal);
        }

        return changed;

        static string Kind(string row)
        {
            var head = row.AsSpan(0, Math.Max(0, row.IndexOf('|')));
            return head switch
            {
                "sketch" or "plane" => row,
                "relation" => "relation",
                "ends" => "ends",
                "curve" => "curve",
                _ => double.TryParse(head, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture,
                    out _) ? "point" : "segment",
            };
        }
    }

    // A whole field, between the separators of a row.
    [GeneratedRegex(@"(?<![^|;])-0(?![^|;])")]
    private static partial Regex SignedZeroField();
}
