namespace SwAgent.Core.Safety;

/// <summary>
/// The waivable set a change carries to the worker (SPEC/11 §5.2 item 2): the rule classes the frozen mode lets the worker continue
/// past, instead of throwing, where a relaxed path exists. The worker never sees the mode, only this set.
/// </summary>
public static class SafetyWaivers
{
    /// <summary>The classes Ask and Auto let the worker waive: backup, proof and scope, sorted.</summary>
    public static IReadOnlyList<string> Relaxable { get; } = Array.AsReadOnly(new[] { "backup", "proof", "scope" });

    /// <summary>The waivable set a mode sends: null in Guarded, which keeps its requests and plan hashes unchanged.</summary>
    /// <param name="mode">The frozen mode.</param>
    /// <returns>The set, or null.</returns>
    public static string[]? For(SafetyMode mode) => mode == SafetyMode.Guarded ? null : [.. Relaxable];

    /// <summary>Whether a waivable set is well formed: null, or a sorted, distinct, nonempty subset of <see cref="Relaxable"/>.</summary>
    /// <param name="waivable">The set.</param>
    /// <returns>Whether it is valid.</returns>
    public static bool IsValidSet(IReadOnlyList<string>? waivable) =>
        waivable is null || waivable.Count > 0 && waivable.All(Relaxable.Contains) &&
        waivable.SequenceEqual(waivable.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal), StringComparer.Ordinal);

    /// <summary>
    /// Whether <paramref name="ruleId"/> may become a waiver under <paramref name="waivable"/>: a registered proof, scope or backup rule
    /// with a relaxed path on the write routes, whose class the set names. A read rule relaxes through the observed read (SPEC/11
    /// §6.1), never as a write waiver.
    /// </summary>
    /// <param name="waivable">The request's waivable set.</param>
    /// <param name="ruleId">The rule.</param>
    /// <returns>Whether the rule is waivable.</returns>
    public static bool Allows(IReadOnlyCollection<string>? waivable, string? ruleId) =>
        waivable is { Count: > 0 } && SafetyRules.Find(ruleId) is { RelaxedPath: not null and not SafetyRules.ObservedReadPath } rule &&
        rule.Class is SafetyRuleClass.Proof or SafetyRuleClass.Scope or SafetyRuleClass.Backup &&
        waivable.Contains(rule.Class.ToWire());

    /// <summary>
    /// Joins waivers of the same rule into one, in rule-id order, so a batch that meets one rule on many targets records it once:
    /// the targets are united (at most <see cref="SafetyWaiver.MaxTargets"/>) and the messages joined within the wire bound. The
    /// result is deterministic, so a recheck that meets the same rules reproduces it exactly.
    /// </summary>
    /// <param name="waivers">The waivers, in the order they were met.</param>
    /// <returns>The merged waivers, or null when there are none.</returns>
    public static SafetyWaiver[]? Merge(IEnumerable<SafetyWaiver> waivers)
    {
        ArgumentNullException.ThrowIfNull(waivers);
        var merged = waivers.GroupBy(waiver => waiver.RuleId, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group =>
            {
                var targets = group.SelectMany(waiver => waiver.Targets).Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(SafetyWaiver.MaxTargets).ToArray();
                var messages = group.Select(waiver => waiver.Message).Distinct(StringComparer.Ordinal).ToArray();
                return new SafetyWaiver(group.Key, targets, Bound(string.Join(" ", messages)));
            }).ToArray();
        if (merged.Length > SafetyWaiver.MaxCount)
            throw new InvalidOperationException("A change met more distinct waivable rules than one change may carry.");
        return merged.Length == 0 ? null : merged;
    }

    /// <summary>Whether two waiver lists name the same waivers, in the same order.</summary>
    /// <param name="left">One list, or null.</param>
    /// <param name="right">The other list, or null.</param>
    /// <returns>Whether they are equal.</returns>
    public static bool SameAs(IReadOnlyList<SafetyWaiver>? left, IReadOnlyList<SafetyWaiver>? right) =>
        (left ?? []).Count == (right ?? []).Count && (left ?? []).Zip(right ?? []).All(pair =>
            pair.First.RuleId == pair.Second.RuleId && pair.First.Message == pair.Second.Message &&
            pair.First.Targets.SequenceEqual(pair.Second.Targets, StringComparer.Ordinal));

    private static string Bound(string message) => message.Length <= Ipc.SnippetWireLimits.DetailLength
        ? message : string.Concat(message.AsSpan(0, Ipc.SnippetWireLimits.DetailLength - 1), "…");
}
