using System.Text.Json;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Journal;

namespace SwAgent.Host.Journal;

/// <summary>One per-user SolidWorks option that snippets are known to change.</summary>
/// <param name="Type">Its type.</param>
/// <param name="Id">Its id.</param>
/// <param name="Name">Its name as SolidWorks shows it.</param>
/// <param name="Where">The menu path, or null while nobody has seen it on screen.</param>
/// <param name="Why">Why it is on the list.</param>
internal sealed record WatchedOption(PreferenceType Type, int Id, string Name, string? Where, string Why)
{
    /// <summary>What a user is told to do.</summary>
    internal string HowToChange => Where is null ? $"change '{Name}' in SolidWorks' options" : $"change it under {Where}";
}

/// <summary>
/// The short, fixed list of per-user options read around every write snippet. Each costs two reads per snippet, so an option
/// is added only when work a snippet does is known to change it. Document settings (units, detailing) are not here: they are
/// part of the document, which the write's own checks cover. All four names and paths are still to be checked on screen in
/// SolidWorks 2024 and 2026.
/// </summary>
internal static class WatchedOptions
{
    private const string SystemOptions = "Tools > Options > System Options > ";

    internal static readonly WatchedOption[] All =
    [
        new(PreferenceType.Toggle, (int)swUserPreferenceToggle_e.swInputDimValOnCreate, "Input dimension value",
            SystemOptions + "General",
            "The dimension recipe turns it off around AddDimension2, which otherwise opens a modal box."),
        new(PreferenceType.IntegerValue, (int)swUserPreferenceIntegerValue_e.swStepAP, "STEP output as AP203/AP214",
            null,
            "The STEP export recipe sets it, and it changes every later STEP export."),
        new(PreferenceType.IntegerValue, (int)swUserPreferenceIntegerValue_e.swLoadExternalReferences, "Load referenced documents",
            SystemOptions + "External References",
            "Work that opens documents sets it, and it changes what every later open loads."),
        new(PreferenceType.Toggle, (int)swUserPreferenceToggle_e.swImportAutoRunImportDiagnostics,
            "Automatically run Import Diagnostics (Healing)", SystemOptions + "Import",
            "The neutral import recipe turns it off."),
    ];

    internal static WatchedOption? Find(PreferenceType type, int id) => All.FirstOrDefault(option => option.Type == type && option.Id == id);

    /// <summary>A value as a user would read it.</summary>
    internal static string Value(PreferenceType type, int id, JsonElement value)
    {
        if (type == PreferenceType.Toggle)
            return value.GetBoolean() ? "on" : "off";
        if (type == PreferenceType.IntegerValue && id == (int)swUserPreferenceIntegerValue_e.swLoadExternalReferences)
            return ((swLoadExternalReferences_e)value.GetInt32()).ToString().Replace("swLoadExternalReferences_", "", StringComparison.Ordinal);
        return value.ToString();
    }

    /// <summary>What a notice says about an option that is not set back, or null for one that is not on the list.</summary>
    internal static string? Says(PreferenceType type, int id, JsonElement old) => Find(type, id) is { } option
        ? $"'{option.Name}' was {Value(type, id, old)} before SW-Agent's work and has not been set back. To set it back, {option.HowToChange}."
        : null;
}
