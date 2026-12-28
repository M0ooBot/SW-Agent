using System.Globalization;
using System.Text;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Internal;
using SwAgent.Host.Journal;

namespace SwAgent.Host.Verification;

/// <summary>
/// A document's unit settings (Tools &gt; Options &gt; Document Properties &gt; Units), for every document type. A change to them can
/// move neither the update stamp nor the save flag (live 2026-12-06), so whatever compares an open document reads them: the
/// unit system and every other setting of that page that can change on its own, 24 in all. One <c>key=value</c> line for each,
/// in a fixed order, so two reads compare as strings.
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
        ("mass property decimals", swUserPreferenceIntegerValue_e.swUnitsMassPropDecimalPlaces),
        ("length display", swUserPreferenceIntegerValue_e.swUnitsLinearDecimalDisplay),
        ("length fraction denominator", swUserPreferenceIntegerValue_e.swUnitsLinearFractionDenominator),
        ("dual length display", swUserPreferenceIntegerValue_e.swUnitsDualLinearDecimalDisplay),
        ("dual length decimals", swUserPreferenceIntegerValue_e.swUnitsDualLinearDecimalPlaces),
        ("dual length fraction denominator", swUserPreferenceIntegerValue_e.swUnitsDualLinearFractionDenominator),
        ("force unit", swUserPreferenceIntegerValue_e.swUnitsForce),
        ("force decimals", swUserPreferenceIntegerValue_e.swUnitsForceDecimalPlaces),
        ("energy unit", swUserPreferenceIntegerValue_e.swUnitsEnergyUnits),
        ("energy decimals", swUserPreferenceIntegerValue_e.swUnitsEnergyDecimalPlaces),
        ("power unit", swUserPreferenceIntegerValue_e.swUnitsPowerUnits),
        ("power decimals", swUserPreferenceIntegerValue_e.swUnitsPowerDecimalPlaces),
        ("time unit", swUserPreferenceIntegerValue_e.swUnitsTimeUnits),
        ("time decimals", swUserPreferenceIntegerValue_e.swUnitsTimeDecimalPlaces),
        ("decimal rounding", swUserPreferenceIntegerValue_e.swUnitsDecimalRounding),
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
