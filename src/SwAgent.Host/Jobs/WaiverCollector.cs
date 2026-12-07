using SwAgent.Core.Ipc;
using SwAgent.Core.Safety;

namespace SwAgent.Host.Jobs;

/// <summary>
/// The waiver candidates of one preflight (SPEC/11 §2.3 item 1). Where the worker can continue past a relaxable rule and the
/// request's waivable set allows it, the check records a <see cref="SafetyWaiver"/> here instead of throwing. The plan carries
/// the merged list, so it is in the plan hash, and a recheck with the same request reproduces it.
/// </summary>
internal sealed class WaiverCollector
{
    private readonly IReadOnlyList<string>? _waivable;
    private readonly List<SafetyWaiver> _waivers = [];

    /// <summary>A collector for a request's waivable set; it starts with the waivers an earlier change carried up front.</summary>
    /// <param name="waivable">The request's waivable set, or null in Guarded.</param>
    /// <param name="carried">The act waivers of an earlier change that stopped before its first write.</param>
    internal WaiverCollector(IReadOnlyList<string>? waivable, IEnumerable<SafetyWaiver>? carried = null)
    {
        _waivable = waivable;
        foreach (var waiver in carried ?? [])
            if (SafetyWaivers.Allows(_waivable, waiver.RuleId))
                _waivers.Add(waiver);
    }

    /// <summary>A collector that waives nothing: every relaxable rule refuses, as in Guarded.</summary>
    internal static WaiverCollector None { get; } = new(null);

    /// <summary>A collector for a request.</summary>
    /// <param name="request">The request.</param>
    /// <returns>The collector.</returns>
    internal static WaiverCollector For(AgentWriteRequest request) => new(request.Waivable, request.CarriedWaivers);

    /// <summary>Whether a rule may be waived for this request.</summary>
    /// <param name="ruleId">The rule.</param>
    /// <returns>Whether it is waivable.</returns>
    internal bool Allows(string? ruleId) => SafetyWaivers.Allows(_waivable, ruleId);

    /// <summary>Whether the collector already holds a waiver of the rule.</summary>
    /// <param name="ruleId">The rule.</param>
    /// <returns>Whether it does.</returns>
    internal bool Has(string ruleId) => _waivers.Any(waiver => waiver.RuleId == ruleId);

    /// <summary>Records a waiver when the rule is waivable; otherwise does nothing.</summary>
    /// <param name="ruleId">The rule.</param>
    /// <param name="targets">What it applies to.</param>
    /// <param name="message">The specific message the refusal would have given.</param>
    /// <returns>Whether the rule was waived, so the caller continues down its relaxed path.</returns>
    internal bool TryWaive(string ruleId, IEnumerable<string> targets, string message)
    {
        if (!Allows(ruleId))
            return false;
        _waivers.Add(new SafetyWaiver(ruleId, [.. targets.Where(target => !string.IsNullOrEmpty(target))
            .Select(target => target.Length <= SnippetWireLimits.PathLength ? target
                : string.Concat(target.AsSpan(0, SnippetWireLimits.PathLength - 1), "…"))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(SafetyWaiver.MaxTargets)],
            string.IsNullOrWhiteSpace(message) ? SafetyRules.Find(ruleId)!.Summary : message));
        return true;
    }

    /// <summary>
    /// Waives the rule a refusal carries, for use as an exception filter (<c>catch (IOException error) when (waivers.TryWaive(error,
    /// target))</c>): a refusal without a rule, with a rule the set does not allow, or marked as having no relaxed path at its site,
    /// is not caught and refuses as before.
    /// </summary>
    /// <param name="refusal">The refusal the check made.</param>
    /// <param name="targets">What it applies to.</param>
    /// <returns>Whether the rule was waived.</returns>
    internal bool TryWaive(Exception refusal, params string[] targets)
    {
        ArgumentNullException.ThrowIfNull(refusal);
        return !SafetyRules.HasNoRelaxedPath(refusal) && SafetyRules.RuleOf(refusal) is { } rule && TryWaive(rule, targets, refusal.Message);
    }

    /// <summary>The merged waivers for the plan, or null when there are none.</summary>
    /// <returns>The waivers.</returns>
    internal SafetyWaiver[]? ToPlan() => SafetyWaivers.Merge(_waivers);
}
