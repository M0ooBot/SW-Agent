using SolidWorks.Interop.sldworks;

namespace SwAgent.Host.Jobs;

internal sealed record AddedAssemblyEquation(string Text, bool Global);

internal static class AssemblyEquationPreservation
{
    internal static string? FindBlocker(AgentAssemblySnapshot before, AgentAssemblySnapshot after,
        Func<IReadOnlySet<string>> newMateDimensions, out AddedAssemblyEquation[] verifiedAdditions)
    {
        verifiedAdditions = [];
        if (before.EquationSettings is not { LinkToFile: false, DisabledCount: 0 } settings ||
            !string.IsNullOrEmpty(settings.FilePath))
            return "The baseline equation manager is missing, linked, has a file path, or has disabled rows.";
        if (settings != after.EquationSettings)
            return "The equation manager settings changed.";
        if (before.Equations.Length >= after.Equations.Length)
            return $"The equation row count did not grow ({before.Equations.Length} before and {after.Equations.Length} after).";

        var equationsByName = new Dictionary<string, AssemblyEquation>(StringComparer.OrdinalIgnoreCase);
        var globals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var added = new List<(AssemblyEquation Row, string Name, string Expression)>();
        int previous = 0;
        foreach (var row in after.Equations)
        {
            if (!TryAssignment(row.Text, out var name, out var expression))
                return $"An equation has no verified assignment: {Describe(row)}.";
            if (!equationsByName.TryAdd(name, row))
                return $"The equation name '{EvidenceText(name)}' occurs more than once.";
            if (row.Global && name.Contains('@'))
                return $"A global equation has a qualified name: {Describe(row)}.";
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
        {
            var expected = before.Equations[previous];
            if (!TryAssignment(expected.Text, out var oldName, out _) ||
                !equationsByName.TryGetValue(oldName, out var current))
                return $"Existing equation {previous + 1} is missing or renamed.";
            var changes = new List<string>();
            if (expected.Text != current.Text) changes.Add("text");
            if (expected.Global != current.Global) changes.Add("equation kind");
            if (!Nullable.Equals(expected.Value, current.Value)) changes.Add("evaluated value");
            if (expected.Disabled != current.Disabled) changes.Add("enabled state");
            if (expected.EvaluationFailed != current.EvaluationFailed) changes.Add("evaluation status");
            return changes.Count == 0
                ? $"Existing equation {previous + 1} moved."
                : $"Existing equation {previous + 1} changed: {string.Join(", ", changes)}.";
        }

        IReadOnlySet<string>? dimensions = null;
        foreach (var (row, name, expression) in added)
        {
            if (row.Disabled || row.EvaluationFailed || row.Value is not { } value || !double.IsFinite(value))
                return $"A newly added equation is disabled or did not produce a verified finite value: {Describe(row)}.";
            if (row.Global)
            {
                if (!IsLocalExpression(expression, globals))
                    return $"A new global equation does not use verified local operands: {Describe(row)}.";
                globals.Add(name);
            }
            else
            {
                if (!globals.Contains(Unquote(expression)))
                    return $"A new dimension equation does not link to a verified local global: {Describe(row)}.";
                dimensions ??= newMateDimensions();
                if (!dimensions.Contains(name))
                {
                    var eligible = dimensions.Order(StringComparer.Ordinal).Take(8).Select(EvidenceText);
                    return $"The new equation '{EvidenceText(name)}' did not match a dimension of a created mate. " +
                        $"Verified local names ({dimensions.Count}): {string.Join(", ", eligible)}.";
                }
            }
        }
        verifiedAdditions = added.Select(item => new AddedAssemblyEquation(item.Row.Text, item.Row.Global)).ToArray();
        return null;
    }

    private static string Describe(AssemblyEquation row)
    {
        var name = TryAssignment(row.Text, out var lhs, out _) ? EvidenceText(lhs) : "unrecognized assignment";
        return $"{name} (global {row.Global}, disabled {row.Disabled})";
    }

    private static string EvidenceText(string text)
    {
        const int maxLength = 160;
        return text.Length <= maxLength ? text : text[..maxLength] + "...";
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
                    throw new IOException($"A native dimension on new mate '{EvidenceText(mate.Name)}' has no unique local name.");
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
