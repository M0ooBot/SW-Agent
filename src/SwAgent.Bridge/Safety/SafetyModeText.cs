using SwAgent.Core.Safety;

namespace SwAgent.Bridge.Safety;

/// <summary>The safety modes' wire names (settings.json, <c>sw_status</c>, change records) and their words for the user.</summary>
internal static class SafetyModeText
{
    /// <summary>The modes, strictest first, as the tray lists them.</summary>
    public static IReadOnlyList<SafetyMode> All { get; } = [SafetyMode.Guarded, SafetyMode.Ask, SafetyMode.Auto];

    /// <summary>The wire name: <c>guarded</c>, <c>ask</c> or <c>auto</c>.</summary>
    /// <param name="mode">The mode.</param>
    /// <returns>The name.</returns>
    public static string ToWire(SafetyMode mode) => mode switch
    {
        SafetyMode.Guarded => "guarded",
        SafetyMode.Ask => "ask",
        SafetyMode.Auto => "auto",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Not a safety mode."),
    };

    /// <summary>A wire name as a mode, exactly as written (lower case); null for anything else.</summary>
    /// <param name="value">The name.</param>
    /// <returns>The mode, or null.</returns>
    public static SafetyMode? Parse(string? value) => value switch
    {
        "guarded" => SafetyMode.Guarded,
        "ask" => SafetyMode.Ask,
        "auto" => SafetyMode.Auto,
        _ => null,
    };

    /// <summary>The mode's name for the user: Guarded, Ask or Auto.</summary>
    /// <param name="mode">The mode.</param>
    /// <returns>The name.</returns>
    public static string Name(SafetyMode mode) => mode switch
    {
        SafetyMode.Guarded => "Guarded",
        SafetyMode.Ask => "Ask",
        SafetyMode.Auto => "Auto",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Not a safety mode."),
    };

    /// <summary>The mode's one-line description, as the tray menu and the setup window show it.</summary>
    /// <param name="mode">The mode.</param>
    /// <returns>The description.</returns>
    public static string Description(SafetyMode mode) => mode switch
    {
        SafetyMode.Guarded => "Every safety check refuses, as it always has.",
        SafetyMode.Ask => "Asks you in the tray before a check is skipped.",
        SafetyMode.Auto => "Skips checks that only guard against uncertainty and records each one.",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Not a safety mode."),
    };

    /// <summary>Whether moving from one mode to another makes SW-Agent stricter (Auto to Ask, Ask or Auto to Guarded).</summary>
    /// <param name="from">The mode before.</param>
    /// <param name="to">The mode after.</param>
    /// <returns>True when stricter.</returns>
    public static bool IsStricter(SafetyMode from, SafetyMode to) => to < from;
}
