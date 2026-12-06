using System.Globalization;
using System.Text.Json.Nodes;
using SwAgent.Core.Safety;

namespace SwAgent.Bridge.Safety;

/// <summary>
/// What each safety mode changes in this build, the one place <c>sw_status.safetyMode</c>, <c>status.json</c> and
/// <c>writeCapabilities[*].approvalPolicy</c> read it from (SPEC/11 §5.1 item 7). The mode is set and frozen into each
/// change from stage S1 on; each later stage adds here the classes and routes it actually relaxes, so the status never
/// claims a relaxation that does not run.
/// </summary>
internal static class SafetyModePolicy
{
    /// <summary>The hard floor (SPEC/11 §3): every floor rule of the registry, refused in every mode.</summary>
    public static IReadOnlyList<string> Floor { get; } = Ids(SafetyRuleClass.Floor);

    /// <summary>Rules that discard unsaved user work: asked in every mode, never covered by an allowance (SPEC/11 §3).</summary>
    public static IReadOnlyList<string> FloorAsk { get; } = Ids(SafetyRuleClass.FloorAsk);

    /// <summary>
    /// The version of what Auto does in this build. Raise it with every stage that makes Auto skip more: the first-time Auto
    /// window then shows again for a user who confirmed an earlier version.
    /// </summary>
    public const int AutoPolicyVersion = 2;

    /// <summary>What Auto skips in this build, for the user (stage S2: confirmations and unrestricted snippets).</summary>
    public static IReadOnlyList<string> AutoSkips { get; } =
    [
        "Tray confirmations before agent file changes are skipped. You are still asked when a change would discard unsaved work.",
        "Agents can run unrestricted snippets with full SolidWorks access. SW-Agent keeps copies of unsaved documents and blocks saves of other unsaved documents, but restores nothing by itself.",
    ];

    /// <summary>What later updates add to Auto, for the user.</summary>
    public static IReadOnlyList<string> AutoLater { get; } =
    [
        "Checks that refuse only because SW-Agent cannot prove something, such as ownership or reference evidence, become recorded warnings and the work runs.",
        "When a verified checkpoint cannot be taken, a change can still run with a weaker backup, and the result says which one.",
    ];

    /// <summary>A mode's one-line description in the tray menu and the setup window, true to what this build does.</summary>
    /// <param name="mode">The mode.</param>
    /// <returns>The description.</returns>
    public static string Description(SafetyMode mode) => mode switch
    {
        SafetyMode.Guarded => "Every safety rule applies, as before.",
        SafetyMode.Ask when Relaxes(mode).Count == 0 => "Recorded on each change; asking before a check is skipped comes in a later update.",
        SafetyMode.Ask => "Asks you in the tray before a check is skipped.",
        SafetyMode.Auto when Relaxes(mode).Count == 0 => "Recorded on each change; skipping checks comes in a later update.",
        SafetyMode.Auto => "Skips tray confirmations and allows unrestricted snippets; records each change.",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Not a safety mode."),
    };

    /// <summary>The start-up notification's body for Ask or Auto, true to what this build does.</summary>
    /// <param name="mode">Ask or Auto.</param>
    /// <returns>The body.</returns>
    public static string NoticeBody(SafetyMode mode) => mode switch
    {
        SafetyMode.Auto when Relaxes(mode).Count == 0 => "Changes are recorded under Auto; this version does not skip any checks yet.",
        SafetyMode.Auto => "Agent changes run without tray confirmations, and agents can run unrestricted snippets. Every change is recorded.",
        SafetyMode.Ask when Relaxes(mode).Count == 0 => "Changes are recorded under Ask; this version does not ask about any checks yet.",
        SafetyMode.Ask => "SW-Agent asks you here before an agent skips a safety check.",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Only Ask and Auto have a notice."),
    };

    /// <summary>
    /// The rule classes a mode relaxes in this build: those with a registered rule the mode lets through that Guarded stops, read from
    /// the registry and the policy, so the status never claims a relaxation that does not run.
    /// </summary>
    /// <param name="mode">The mode.</param>
    /// <returns>The classes, by their SPEC/11 §1 names.</returns>
    public static IReadOnlyList<string> Relaxes(SafetyMode mode) => [.. SafetyRules.All
        .Where(rule => SafetyPolicy.Decide(rule, mode) is var decision && decision != SafetyDecision.Refuse &&
            decision != SafetyPolicy.Decide(rule, SafetyMode.Guarded))
        .Select(rule => rule.Class).Distinct().Select(@class => @class.ToWire())];

    /// <summary>Whether unrestricted snippets run in a mode in this build (SPEC/11 §7): in Auto; Ask asks once the override review exists.</summary>
    /// <param name="mode">The mode.</param>
    /// <returns><c>available</c>, <c>ask</c> or <c>unavailable</c>.</returns>
    public static string UnrestrictedSnippets(SafetyMode mode) =>
        SafetyPolicy.Decide(SafetyRules.Find(SafetyRules.ModeUnrestricted), mode) switch
        {
            SafetyDecision.Warn => "available",
            SafetyDecision.Ask => "ask",
            _ => "unavailable",
        };

    /// <summary>Whether observed reads run in a mode in this build (SPEC/11 §6.1): not before stage S3.</summary>
    /// <param name="mode">The mode.</param>
    /// <returns><c>available</c>, <c>ask</c> or <c>unavailable</c>.</returns>
    public static string ObservedReads(SafetyMode mode) => "unavailable";

    /// <summary>
    /// The approval policy a write boundary has in a mode. Auto skips tray confirmations (SPEC/11 §6.2): a boundary that always
    /// confirms reports <c>mode-skipped</c>. A risk-based one keeps its policy: it confirms only a change that would discard unsaved
    /// work, which every mode asks about.
    /// </summary>
    /// <param name="policy">The boundary's policy in Guarded (<c>tray-confirmation</c>, <c>risk-based</c>, <c>none</c>, …).</param>
    /// <param name="mode">The mode.</param>
    /// <returns>The policy that applies.</returns>
    public static string ApprovalPolicy(string policy, SafetyMode mode) =>
        policy.StartsWith("tray-confirmation", StringComparison.Ordinal) &&
        SafetyPolicy.Decide(SafetyRules.Find(SafetyRules.ApprovalWriteConfirmation), mode) == SafetyDecision.Skip
            ? ModeSkipped : policy;

    /// <summary>The approval policy of a boundary whose confirmation the mode skips.</summary>
    public const string ModeSkipped = "mode-skipped";

    /// <summary>
    /// The mode a change runs under: the user's mode for an interactive agent session, Guarded for extensions and service
    /// clients, which keep today's approvals in every mode (SPEC/11 §5.2 item 6).
    /// </summary>
    /// <param name="mode">The user's mode now.</param>
    /// <param name="serviceOrExtension">Whether a service client or an extension asks.</param>
    /// <returns>The mode to freeze into the change.</returns>
    public static SafetyMode Effective(SafetyMode mode, bool serviceOrExtension) => serviceOrExtension ? SafetyMode.Guarded : mode;

    /// <summary><c>sw_status.safetyMode</c> (SPEC/11 §5.1 item 7).</summary>
    /// <param name="stored">The mode the bridge holds.</param>
    /// <returns>The object.</returns>
    public static JsonObject Status(StoredSafetyMode stored)
    {
        ArgumentNullException.ThrowIfNull(stored);
        var mode = stored.Mode;
        return new JsonObject
        {
            ["mode"] = SafetyModeText.ToWire(mode),
            ["since"] = Time(stored.Since),
            ["relaxes"] = Texts(Relaxes(mode)),
            ["floor"] = Texts(Floor),
            ["floorAsk"] = Texts(FloorAsk),
            ["unrestrictedSnippets"] = UnrestrictedSnippets(mode),
            ["observedReads"] = ObservedReads(mode),
            ["allowances"] = new JsonArray(),
        };
    }

    /// <summary><c>status.json</c>'s <c>safetyMode</c>, for status bars and the monitor.</summary>
    /// <param name="stored">The mode the bridge holds.</param>
    /// <returns>The object.</returns>
    public static JsonObject StatusFile(StoredSafetyMode stored)
    {
        ArgumentNullException.ThrowIfNull(stored);
        return new JsonObject { ["mode"] = SafetyModeText.ToWire(stored.Mode), ["since"] = Time(stored.Since) };
    }

    private static string[] Ids(SafetyRuleClass @class) => [.. SafetyRules.All.Where(rule => rule.Class == @class).Select(rule => rule.Id)];

    private static string? Time(DateTimeOffset? time) => time?.ToString("O", CultureInfo.InvariantCulture);

    private static JsonArray Texts(IEnumerable<string> values) => new([.. values.Select(value => (JsonNode?)JsonValue.Create(value))]);
}

