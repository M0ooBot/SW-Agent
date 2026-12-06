using SolidWorks.Interop.sldworks;

namespace SwAgent.Host.Jobs;

internal static class AssemblyEquationPreservation
{
    internal static bool IsAdditive(AgentAssemblySnapshot before, AgentAssemblySnapshot after,
        Func<IReadOnlySet<string>> newMateDimensions)
    {
        if (before.EquationSettings is not { LinkToFile: false, DisabledCount: 0 } settings ||
            !string.IsNullOrEmpty(settings.FilePath) || settings != after.EquationSettings || before.Equations.Length >= after.Equations.Length)
            return false;

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var globals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var added = new List<(AssemblyEquation Row, string Name, string Expression)>();
        int previous = 0;
        foreach (var row in after.Equations)
        {
            if (!TryAssignment(row.Text, out var name, out var expression) || !names.Add(name))
                return false;
            if (row.Global && name.Contains('@'))
                return false;
            if (previous < before.Equations.Length && row == before.Equations[previous])
            {
                if (row.Global)
                    globals.Add(name);
                previous++;
            }
            else
                added.Add((row, name, expression));
        }
        if (previous != before.Equations.Length)
            return false;

        IReadOnlySet<string>? dimensions = null;
        foreach (var (row, name, expression) in added)
        {
            if (row.Disabled || row.Value is not { } value || !double.IsFinite(value))
                return false;
            if (row.Global)
            {
                if (!IsLocalExpression(expression, globals))
                    return false;
                globals.Add(name);
            }
            else if (!globals.Contains(Unquote(expression)) ||
                     !(dimensions ??= newMateDimensions()).Contains(name))
                return false;
        }
        return true;
    }

    internal static IReadOnlySet<string> ReadNewMateDimensions(ModelDoc2 model, AgentAssemblySnapshot after,
        AssemblyMate[] created, CancellationToken cancel)
    {
        using var reads = new AssemblyReads();
        var extension = reads.Keep(model.Extension);
        var dimensions = new HashSet<string>(StringComparer.Ordinal);
        var uniqueMateNames = after.Mates.GroupBy(mate => mate.Name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var mate in created)
        {
            cancel.ThrowIfCancellationRequested();
            if (mate.Dimensions.Length == 0 || mate.Name.Contains('@') || !uniqueMateNames.Contains(mate.Name) ||
                after.Features?.Any(feature => string.Equals(feature.Name, mate.Name, StringComparison.OrdinalIgnoreCase)) == true)
                continue;
            if (AgentAssemblySnapshot.Resolve(extension, mate.Identity, reads) is not Feature feature ||
                feature.Name != mate.Name || feature.GetTypeName2() != mate.Type)
                throw new IOException($"The new mate '{mate.Name}' could not be resolved for equation verification.");

            var local = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var display = reads.Keep(feature.GetFirstDisplayDimension() as DisplayDimension); display is not null;
                display = reads.Keep(feature.GetNextDisplayDimension(display) as DisplayDimension))
            {
                cancel.ThrowIfCancellationRequested();
                var dimension = reads.Keep(display.GetDimension2(0));
                var fullName = dimension?.FullName;
                var first = fullName?.IndexOf('@') ?? -1;
                var last = fullName?.LastIndexOf('@') ?? -1;
                if (fullName is null || first <= 0 || last <= first || last == fullName.Length - 1 ||
                    fullName[(first + 1)..last] != mate.Name || !local.Add(fullName[..last]) ||
                    local.Count > mate.Dimensions.Length)
                    throw new IOException($"A dimension on new mate '{mate.Name}' has no unique local name.");
            }
            if (local.Count != mate.Dimensions.Length)
                throw new IOException($"The dimensions on new mate '{mate.Name}' changed during equation verification.");
            dimensions.UnionWith(local);
        }
        return dimensions;
    }

    private static bool TryAssignment(string text, out string name, out string expression)
    {
        name = expression = "";
        text = text.Trim();
        int end = text.StartsWith('"') ? text.IndexOf('"', 1) : -1;
        if (end <= 1)
            return false;
        var assignment = text[(end + 1)..].TrimStart();
        if (!assignment.StartsWith('='))
            return false;
        name = text[1..end];
        expression = assignment[1..].Trim();
        return name == name.Trim() && !name.Any(char.IsControl) && expression.Length != 0;
    }

    private static string Unquote(string text) =>
        text.Length > 2 && text[0] == '"' && text[^1] == '"' ? text[1..^1] : "";

    private static bool IsLocalExpression(string expression, HashSet<string> globals)
    {
        for (int i = 0; i < expression.Length; i++)
        {
            var symbol = expression[i];
            if (symbol == '"')
            {
                int end = expression.IndexOf('"', i + 1);
                if (end < 0 || !globals.Contains(expression[(i + 1)..end]))
                    return false;
                i = end;
            }
            else if (char.IsAsciiLetter(symbol))
            {
                int start = i;
                while (i + 1 < expression.Length && char.IsAsciiLetter(expression[i + 1]))
                    i++;
                // SolidWorks uses these tokens for local arithmetic, constants and explicit units.
                if (expression[start..(i + 1)].ToLowerInvariant() is not
                    ("e" or "pi" or "sqr" or "sin" or "cos" or "tan" or "atn" or "iif" or
                     "mm" or "cm" or "m" or "in" or "ft" or "deg" or "rad"))
                    return false;
            }
            else if (!char.IsAsciiDigit(symbol) && !" \t+-*/^().,=<>".Contains(symbol))
                return false;
        }
        return true;
    }
}
