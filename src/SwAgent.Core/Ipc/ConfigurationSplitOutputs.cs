using System.Text.RegularExpressions;

namespace SwAgent.Core.Ipc;

/// <summary>Exact output leaves for the independently observed master configurations.</summary>
public static partial class ConfigurationSplitOutputs
{
    /// <summary>Default established filename format for the recipe.</summary>
    public const string DefaultFormat = "{config} {name}";

    /// <summary>One exact configuration and the new native file allocated to it.</summary>
    public sealed record Row(string Configuration, string Leaf);

    /// <summary>Resolves each one-to-one leaf before any part can be saved.</summary>
    public static IReadOnlyList<Row> Plan(string masterName, string format, IEnumerable<string> configurations)
    {
        if (string.IsNullOrWhiteSpace(masterName) || masterName != masterName.Trim() || masterName.EndsWith('.') ||
            !ClosedStepPlan.IsPartLeaf(masterName + ".SLDPRT") ||
            string.IsNullOrWhiteSpace(format) || format.Length > 200 || format.Any(ClosedPartEdit.IsUnsafeApprovalCharacter))
            throw new ArgumentException("Use an ordinary master name and output filename format.");
        if (Substitutions().Replace(format, string.Empty).IndexOfAny(['{', '}']) >= 0)
            throw new ArgumentException("Only {config} and {name} are valid filename substitutions.");
        var rows = configurations.Select(name =>
        {
            if (string.IsNullOrWhiteSpace(name) || name.Any(ClosedPartEdit.IsUnsafeApprovalCharacter))
                throw new ArgumentException("The master reported an empty or unsupported configuration name.");
            var expanded = Substitutions().Replace(format, token => token.Value == "{config}" ? name : masterName);
            var sanitized = new string(expanded.Select(character => "\\/:<>\"|?*".Contains(character) ? '_' : character).ToArray()).TrimEnd(' ', '.');
            var leaf = sanitized + ".SLDPRT";
            if (!ClosedStepPlan.IsPartLeaf(leaf))
                throw new ArgumentException("A configuration resolves to an unsupported native filename.");
            return new Row(name, leaf);
        }).OrderBy(row => row.Configuration, StringComparer.Ordinal).ToArray();
        if (rows.Length is < 1 or > 64 || rows.Select(row => row.Configuration).Distinct(StringComparer.OrdinalIgnoreCase).Count() != rows.Length ||
            rows.Select(row => row.Leaf).Distinct(StringComparer.OrdinalIgnoreCase).Count() != rows.Length)
            throw new ArgumentException("The configurations must resolve to a small collision-free set of native filenames.");
        return rows;
    }

    [GeneratedRegex("\\{(?:config|name)\\}", RegexOptions.CultureInvariant)]
    private static partial Regex Substitutions();
}
