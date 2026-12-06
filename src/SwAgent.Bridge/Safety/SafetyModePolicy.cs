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
    /// <summary>
    /// The hard floor (SPEC/11 §3): refused in every mode. The rule registry (SPEC/11 §2.1) holds the same ids with
    /// their summaries.
    /// </summary>
    public static IReadOnlyList<string> Floor { get; } =
    [
        "floor.private-data-root", "floor.overwrite-undeclared", "floor.foreign-instance", "floor.foreign-hidden-document",
        "floor.path-identity", "floor.wsl-filesystem", "floor.same-name-document", "floor.close-unowned",
        "floor.save-writes-bystanders",
    ];

    /// <summary>Rules that discard unsaved user work: asked in every mode, never covered by an allowance (SPEC/11 §3).</summary>
    public static IReadOnlyList<string> FloorAsk { get; } = ["floor-ask.discard-unsaved"];

    /// <summary>The rule classes a mode relaxes in this build. Stage S1 relaxes none: the mode is recorded, not yet applied.</summary>
    /// <param name="mode">The mode.</param>
    /// <returns>The classes, by their SPEC/11 §1 names.</returns>
    public static IReadOnlyList<string> Relaxes(SafetyMode mode) => [];

    /// <summary>Whether unrestricted snippets run in a mode in this build (SPEC/11 §7): not before stage S2.</summary>
    /// <param name="mode">The mode.</param>
    /// <returns><c>available</c>, <c>ask</c> or <c>unavailable</c>.</returns>
    public static string UnrestrictedSnippets(SafetyMode mode) => "unavailable";

    /// <summary>Whether observed reads run in a mode in this build (SPEC/11 §6.1): not before stage S3.</summary>
    /// <param name="mode">The mode.</param>
    /// <returns><c>available</c>, <c>ask</c> or <c>unavailable</c>.</returns>
    public static string ObservedReads(SafetyMode mode) => "unavailable";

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

    private static string? Time(DateTimeOffset? time) => time?.ToString("O", CultureInfo.InvariantCulture);

    private static JsonArray Texts(IEnumerable<string> values) => new([.. values.Select(value => (JsonNode?)JsonValue.Create(value))]);
}

/// <summary>A mode source that is always Guarded: for hosts without the user's setting (tests, tools).</summary>
internal sealed class GuardedSafetyMode : ISafetyModeSource
{
    /// <summary>The one instance.</summary>
    public static GuardedSafetyMode Instance { get; } = new();

    private GuardedSafetyMode()
    {
    }

    /// <inheritdoc/>
    public SafetyMode Current => SafetyMode.Guarded;
}
