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
    public const int AutoPolicyVersion = 3;

    /// <summary>
    /// Whether the tray's override review exists (SPEC/11 §8, stage S5). Until it does, Ask refuses what it would ask about, with
    /// <c>overridable: true</c> and a next step, so Ask relaxes nothing yet.
    /// </summary>
    public const bool OverrideReviewAvailable = false;

    /// <summary>
    /// What Auto skips in this build, for the user: from stage S3, the verified read where an observed read covers it; from stage
    /// S4a, the STEP export scope checks (SPEC/11 §6.3) and disk observation and reparse identity (§6.7).
    /// </summary>
    public static IReadOnlyList<string> AutoSkips { get; } =
    [
        "Reads of assemblies, drawings, closed files and parts an open assembly loads run as observed reads, decided before they start: SW-Agent compares the open documents before and after instead of verifying the read, and reports what changed.",
        "STEP exports run for parts with equations, design tables or external references, for parts an open assembly loads, and for several parts at once. Each skipped check is recorded and the result warns about it.",
        "Open files SW-Agent cannot watch on disk, such as on a USB drive or a network share, are compared by size, date and contents instead. A part saved through a junction or link is checked by its file ID before and after.",
    ];

    /// <summary>What later updates add to Auto, for the user.</summary>
    public static IReadOnlyList<string> AutoLater { get; } =
    [
        "Other write checks that refuse only because SW-Agent cannot prove something, such as ownership evidence for an edit, become recorded warnings and the work runs.",
        "Tray confirmations before agent file changes are skipped.",
        "When a verified checkpoint cannot be taken, a change can still run with a weaker backup, and the result says which one.",
        "Agents can run unrestricted snippets in SW-Agent, with full SolidWorks access.",
    ];

    /// <summary>A mode's one-line description in the tray menu and the setup window, true to what this build does.</summary>
    /// <param name="mode">The mode.</param>
    /// <returns>The description.</returns>
    public static string Description(SafetyMode mode) => mode switch
    {
        SafetyMode.Guarded => "Every safety rule applies, as before.",
        SafetyMode.Ask when Relaxes(mode).Count == 0 => "Recorded on each change; asking before a check is skipped comes in a later update.",
        SafetyMode.Ask => "Asks you in the tray before a check is skipped.",
        SafetyMode.Auto when Relaxes(mode).Count == 0 && RelaxedPaths(mode).Count == 0 => "Recorded on each change; skipping checks comes in a later update.",
        SafetyMode.Auto when Relaxes(mode).Count == 0 => "Runs reads it cannot verify as recorded observed reads; write checks come later.",
        SafetyMode.Auto => "Skips some checks that only guard against uncertainty and records each one.",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Not a safety mode."),
    };

    /// <summary>The start-up notification's body for Ask or Auto, true to what this build does.</summary>
    /// <param name="mode">Ask or Auto.</param>
    /// <returns>The body.</returns>
    public static string NoticeBody(SafetyMode mode) => mode switch
    {
        SafetyMode.Auto when Relaxes(mode).Count == 0 && RelaxedPaths(mode).Count == 0 => "Changes are recorded under Auto; this version does not skip any checks yet.",
        SafetyMode.Auto when Relaxes(mode).Count == 0 => "Agents can read what SW-Agent cannot verify as observed reads, and each one is recorded. Write checks still apply.",
        SafetyMode.Auto => "Agents can skip some checks that only guard against uncertainty, such as STEP export scope. Every skipped check is recorded.",
        SafetyMode.Ask when Relaxes(mode).Count == 0 => "Changes are recorded under Ask; this version does not ask about any checks yet.",
        SafetyMode.Ask => "SW-Agent asks you here before an agent skips a safety check.",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Only Ask and Auto have a notice."),
    };

    /// <summary>
    /// The rule classes a mode relaxes on the write routes in this build: those of the waivable rules (proof, scope and backup with a
    /// write relaxed path, SPEC/11 §2.3) the mode lets through that Guarded stops, read from the registry and the policy, so the
    /// status never claims a relaxation that does not run. The read path relaxes through the observed read, listed in
    /// <see cref="RelaxedPaths"/>. A rule Ask would ask about counts only once the override review exists.
    /// </summary>
    /// <param name="mode">The mode.</param>
    /// <returns>The classes, by their SPEC/11 §1 names, in class order.</returns>
    public static IReadOnlyList<string> Relaxes(SafetyMode mode) => [.. SafetyRules.All
        .Where(rule => SafetyWaivers.Allows(SafetyWaivers.Relaxable.ToArray(), rule.Id) && SafetyPolicy.Decide(rule, mode) is var decision &&
            decision != SafetyDecision.Refuse && decision != SafetyPolicy.Decide(rule, SafetyMode.Guarded) &&
            (decision != SafetyDecision.Ask || OverrideReviewAvailable))
        .Select(rule => rule.Class).Distinct().Order().Select(@class => @class.ToWire())];

    /// <summary>
    /// The SPEC/11 §6 relaxed paths a mode runs in this build: the observed read (§6.1, stage S3), and from stage S4a the STEP export
    /// outside the tested scope (§6.3: the scope checks waived, the loaded-model export, the batch) and the disk observation and
    /// reparse paths (§6.7). Auto runs them; Ask runs none until it can ask (stage S5).
    /// </summary>
    /// <param name="mode">The mode.</param>
    /// <returns>The paths' names.</returns>
    public static IReadOnlyList<string> RelaxedPaths(SafetyMode mode) =>
        [.. ObservedReads(mode) == "available" ? ObservedReadPaths : [], .. Relaxes(mode).Count != 0 ? WritePaths : []];

    private static readonly string[] ObservedReadPaths = ["observed-read"];

    private static readonly string[] WritePaths =
        ["step-export-scope", "loaded-part-export", "step-export-batch", "disk-observation-by-hash", "reparse-file-identity"];

    /// <summary>Whether unrestricted snippets run in a mode in this build (SPEC/11 §7): not before stage S2.</summary>
    /// <param name="mode">The mode.</param>
    /// <returns><c>available</c>, <c>ask</c> or <c>unavailable</c>.</returns>
    public static string UnrestrictedSnippets(SafetyMode mode) => "unavailable";

    /// <summary>
    /// Whether observed reads run in a mode in this build (SPEC/11 §6.1): in Auto. Ask would ask, and refuses until its question
    /// exists (stage S5); Guarded never runs them. Follows <see cref="SafetyPolicy.Decide"/> for <c>mode.observed-read</c>.
    /// </summary>
    /// <param name="mode">The mode.</param>
    /// <returns><c>available</c>, <c>ask</c> or <c>unavailable</c>.</returns>
    public static string ObservedReads(SafetyMode mode) =>
        SafetyPolicy.Decide(SafetyRules.Find(SafetyRules.ModeObservedRead), mode) == SafetyDecision.Warn ? "available" : "unavailable";

    /// <summary>
    /// The approval policy a write boundary has in a mode. Until stage S2 skips approvals in Auto (SPEC/11 §6.2), every
    /// mode keeps the boundary's own policy.
    /// </summary>
    /// <param name="policy">The boundary's policy in Guarded (<c>tray-confirmation</c>, <c>risk-based</c>, <c>none</c>, …).</param>
    /// <param name="mode">The mode.</param>
    /// <returns>The policy that applies.</returns>
    public static string ApprovalPolicy(string policy, SafetyMode mode) => policy;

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
            ["relaxedPaths"] = Texts(RelaxedPaths(mode)),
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