using System.Globalization;

namespace SwAgent.Bridge.Tray;

internal readonly record struct DiffLine(char Prefix, string Text);

/// <summary>Unified diff hunks with three non-changing lines of context.</summary>
internal static class ReviewDiff
{
    private const int Context = 3;
    private const int MaxCells = 1_000_000;

    public static IEnumerable<DiffLine> Lines(string previous, string current, string file)
    {
        var before = Split(previous);
        var after = Split(current);
        var edits = Edits(before, after);
        if (!edits.Any(edit => edit.Prefix != ' '))
            yield break;

        yield return new DiffLine('\0', "--- installed/" + file);
        yield return new DiffLine('\0', "+++ pending/" + file);
        var oldLine = 1;
        var newLine = 1;
        var next = 0;
        while (next < edits.Count)
        {
            var change = next;
            while (change < edits.Count && edits[change].Prefix == ' ')
                change++;
            if (change == edits.Count)
                yield break;
            var start = Math.Max(next, change - Context);
            for (; next < start; next++)
            {
                oldLine++;
                newLine++;
            }
            var end = change + 1;
            while (end < edits.Count)
            {
                var gap = end;
                while (end < edits.Count && edits[end].Prefix == ' ')
                    end++;
                if (end == edits.Count || end - gap > 2 * Context)
                {
                    end = gap;
                    break;
                }
                end++;
            }
            end = Math.Min(edits.Count, end + Context);
            var oldCount = 0;
            var newCount = 0;
            for (var index = start; index < end; index++)
            {
                if (edits[index].Prefix != '+')
                    oldCount++;
                if (edits[index].Prefix != '-')
                    newCount++;
            }
            var oldStart = oldCount == 0 ? oldLine - 1 : oldLine;
            var newStart = newCount == 0 ? newLine - 1 : newLine;
            yield return new DiffLine('\0', string.Create(CultureInfo.InvariantCulture,
                $"@@ -{oldStart},{oldCount} +{newStart},{newCount} @@"));
            for (; next < end; next++)
                yield return edits[next];
            oldLine += oldCount;
            newLine += newCount;
        }
    }

    private static string[] Split(string text) => text.Length == 0 ? [] : text.ReplaceLineEndings("\n").Split('\n');

    private static List<DiffLine> Edits(string[] before, string[] after)
    {
        var prefix = 0;
        while (prefix < Math.Min(before.Length, after.Length) && before[prefix] == after[prefix])
            prefix++;
        var oldEnd = before.Length;
        var newEnd = after.Length;
        while (oldEnd > prefix && newEnd > prefix && before[oldEnd - 1] == after[newEnd - 1])
        {
            oldEnd--;
            newEnd--;
        }

        var edits = new List<DiffLine>();
        edits.AddRange(before.Take(prefix).Select(line => new DiffLine(' ', line)));
        var oldCount = oldEnd - prefix;
        var newCount = newEnd - prefix;
        if ((long)(oldCount + 1) * (newCount + 1) > MaxCells)
        {
            edits.AddRange(before[prefix..oldEnd].Select(line => new DiffLine('-', line)));
            edits.AddRange(after[prefix..newEnd].Select(line => new DiffLine('+', line)));
        }
        else
        {
            var lengths = new int[oldCount + 1, newCount + 1];
            for (var i = oldCount - 1; i >= 0; i--)
            for (var j = newCount - 1; j >= 0; j--)
                lengths[i, j] = before[prefix + i] == after[prefix + j] ? 1 + lengths[i + 1, j + 1]
                    : Math.Max(lengths[i + 1, j], lengths[i, j + 1]);

            var oldIndex = 0;
            var newIndex = 0;
            while (oldIndex < oldCount || newIndex < newCount)
            {
                if (oldIndex < oldCount && newIndex < newCount && before[prefix + oldIndex] == after[prefix + newIndex])
                {
                    edits.Add(new DiffLine(' ', before[prefix + oldIndex++]));
                    newIndex++;
                }
                else if (oldIndex < oldCount && (newIndex == newCount || lengths[oldIndex + 1, newIndex] >= lengths[oldIndex, newIndex + 1]))
                    edits.Add(new DiffLine('-', before[prefix + oldIndex++]));
                else
                    edits.Add(new DiffLine('+', after[prefix + newIndex++]));
            }
        }
        edits.AddRange(before.Skip(oldEnd).Select(line => new DiffLine(' ', line)));
        return edits;
    }
}
