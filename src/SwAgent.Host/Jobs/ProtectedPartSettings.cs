using System.Globalization;
using System.Text;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Internal;
using SwAgent.Host.Journal;

namespace SwAgent.Host.Jobs;

/// <summary>
/// The part state a live assembly edit protects beyond the content read (issue #64, third review; SPEC/11 §6.4 item 6): the document's
/// unit preferences, the material of every configuration and the part's appearance. A change to these leaves the content read the
/// same and can leave the save flag clear (a unit-system change does, live 2026-12-06), so they are read with the content and compared
/// as part of it. Each setting is one <c>key=value</c> line, in a fixed order, so two reads compare as strings.
/// </summary>
internal static class ProtectedPartSettings
{
    // The document unit preferences (Tools > Options > Document Properties > Units).
    private static readonly (string Name, swUserPreferenceIntegerValue_e Id)[] Units =
    [
        ("unit system", swUserPreferenceIntegerValue_e.swUnitSystem),
        ("length unit", swUserPreferenceIntegerValue_e.swUnitsLinear),
        ("length decimals", swUserPreferenceIntegerValue_e.swUnitsLinearDecimalPlaces),
        ("dual length unit", swUserPreferenceIntegerValue_e.swUnitsDualLinear),
        ("angle unit", swUserPreferenceIntegerValue_e.swUnitsAngular),
        ("angle decimals", swUserPreferenceIntegerValue_e.swUnitsAngularDecimalPlaces),
        ("mass property length unit", swUserPreferenceIntegerValue_e.swUnitsMassPropLength),
        ("mass unit", swUserPreferenceIntegerValue_e.swUnitsMassPropMass),
        ("volume unit", swUserPreferenceIntegerValue_e.swUnitsMassPropVolume),
    ];

    /// <summary>Reads the settings of a part.</summary>
    /// <param name="model">The part.</param>
    /// <returns>The settings, one <c>key=value</c> line each.</returns>
    internal static string Read(ModelDoc2 model)
    {
        using var reads = JobCommandScope.Reads();
        var text = new StringBuilder();
        var extension = model.Extension;
        try
        {
            foreach (var (name, id) in Units)
                text.Append(name).Append('=').Append(extension.GetUserPreferenceInteger((int)id,
                    (int)swUserPreferenceOption_e.swDetailingNoOptionSpecified).ToString(CultureInfo.InvariantCulture)).Append('\n');
        }
        finally { ComObjects.Release(extension); }
        if (model is PartDoc part)
            foreach (var configuration in ComObjects.AsStrings(model.GetConfigurationNames()).Order(StringComparer.Ordinal))
            {
                var material = part.GetMaterialPropertyName2(configuration, out var database);
                text.Append("material of '").Append(configuration).Append("'=").Append(material).Append('|').Append(database).Append('\n');
            }
        if (model.MaterialPropertyValues is double[] appearance)
            text.Append("appearance=").Append(string.Join(",", appearance.Select(value =>
                LivePartStructure.Unsigned(value).ToString("G9", CultureInfo.InvariantCulture)))).Append('\n');
        return text.ToString();
    }

    /// <summary>The first setting that differs between two reads, in words; null when none does.</summary>
    /// <param name="before">The earlier read.</param>
    /// <param name="after">The later read.</param>
    /// <returns>The difference, or null.</returns>
    internal static string? FirstDifference(string before, string after)
    {
        if (before == after)
            return null;
        var earlier = Lines(before);
        var later = Lines(after);
        foreach (var key in earlier.Keys.Concat(later.Keys).Distinct(StringComparer.Ordinal))
            if (earlier.GetValueOrDefault(key) is var was && later.GetValueOrDefault(key) is var now && was != now)
                return $"document settings: {key} {was ?? "(none)"} to {now ?? "(none)"}";
        return "document settings";
    }

    private static Dictionary<string, string> Lines(string read) =>
        read.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split('=', 2))
            .Where(pair => pair.Length == 2).GroupBy(pair => pair[0], StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First()[1], StringComparer.Ordinal);
}
