using System.Globalization;
using System.Text;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Internal;
using SwAgent.Host.Journal;

namespace SwAgent.Host.Verification;

/// <summary>
/// A document's unit settings (Tools &gt; Options &gt; Document Properties &gt; Units), for every document type. A change to them can
/// move neither the update stamp nor the save flag (live 2026-12-06), so whatever compares an open document reads them. One
/// <c>key=value</c> line for each, in a fixed order, so two reads compare as strings.
/// </summary>
internal static class DocumentUnits
{
    private static readonly (string Name, swUserPreferenceIntegerValue_e Id)[] Settings =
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

    internal static string Read(ModelDoc2 model)
    {
        using var reads = JobCommandScope.Reads();
        var text = new StringBuilder();
        var extension = model.Extension;
        try
        {
            foreach (var (name, id) in Settings)
                text.Append(name).Append('=').Append(extension.GetUserPreferenceInteger((int)id,
                    (int)swUserPreferenceOption_e.swDetailingNoOptionSpecified).ToString(CultureInfo.InvariantCulture)).Append('\n');
        }
        finally { ComObjects.Release(extension); }
        return text.ToString();
    }
}
