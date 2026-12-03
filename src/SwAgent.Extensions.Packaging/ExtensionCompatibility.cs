using SwAgent.Core.Extensions;

namespace SwAgent.Extensions.Packaging;

internal static class ExtensionCompatibility
{
    internal const int CurrentExtensionApi = 1;

    internal static int MinimumExtensionApi(int currentApi) => Math.Max(1, currentApi - 1);

    internal static string? Compatibility(ExtensionManifest manifest, int currentApi, string bridge, SemanticVersion kit)
    {
        if (manifest.Requires is not { } requirements || requirements.ExtensionApi < MinimumExtensionApi(currentApi) ||
            requirements.ExtensionApi > currentApi)
            return $"Unsupported extension API {manifest.Requires?.ExtensionApi}. This bridge offers {MinimumExtensionApi(currentApi)} through {currentApi}.";
        if (!SemanticVersion.TryParse(bridge, out var version) || !Includes(requirements.SwAgent, version!))
            return $"Requires SW-Agent {requirements.SwAgent}; this bridge is {bridge}.";
        return Includes(requirements.Kit, kit) ? null :
            $"Requires Kit {requirements.Kit}; this bridge has {kit}.";
    }

    private static bool Includes(string? range, SemanticVersion actual)
    {
        if (range == "*")
            return true;
        var clauses = range?.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (clauses is not { Length: > 0 })
            return false;
        foreach (var clause in clauses)
        {
            var length = clause.Length >= 2 && clause[0] is '<' or '>' && clause[1] == '=' ? 2 :
                clause[0] is '<' or '>' or '=' ? 1 : 0;
            if (!SemanticVersion.TryParse(clause[length..], out var boundary))
                return false;
            var order = actual.ComparePrecedence(boundary!);
            if (clause[..length] switch
            {
                ">=" => order < 0,
                ">" => order <= 0,
                "<=" => order > 0,
                "<" => order >= 0,
                _ => order != 0,
            })
                return false;
        }
        return true;
    }

    internal static bool ValidEntry(ExtensionEntry entry) => entry is { Name.Length: > 0 and <= 150, Type.Length: > 0 and <= 512,
            Effects.Length: > 0 } && entry.Name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') &&
        !entry.Type.Any(char.IsControl) &&
        entry.Effects.All(effect => effect is "read-only" or "writes-new-files" or "modifies-models" or "edits-open-document") &&
        entry.Effects.Distinct(StringComparer.Ordinal).Count() == entry.Effects.Length &&
        (entry.NewDocument is null || entry.NewDocument.All(kind => kind is "part" or "assembly")) &&
        (entry.Preferences is null || entry.Preferences.All(name => !string.IsNullOrWhiteSpace(name) && !name.Any(char.IsControl)));
}
