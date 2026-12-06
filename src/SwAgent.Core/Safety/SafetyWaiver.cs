namespace SwAgent.Core.Safety;

/// <summary>
/// A relaxable rule a job continued past (SPEC/11 §2.3): reported by the worker as a candidate, decided by the bridge's mode
/// policy. Carried in <see cref="Ipc.JobError.Waivers"/> and <see cref="Ipc.ResultMessage.Waivers"/>; no S1 path produces one.
/// </summary>
/// <param name="RuleId">The registered rule.</param>
/// <param name="Targets">The targets the rule applied to.</param>
/// <param name="Message">The specific message, as the refusal would have said it.</param>
public sealed record SafetyWaiver(string RuleId, IReadOnlyList<string> Targets, string Message)
{
    /// <summary>The most waivers one job may carry.</summary>
    public const int MaxCount = 32;

    /// <summary>The most targets one waiver may name.</summary>
    public const int MaxTargets = 32;

    /// <summary>Whether this waiver is within the wire bounds.</summary>
    /// <returns>Whether it is valid.</returns>
    public bool IsValid() =>
        SafetyRules.IsWellFormedId(RuleId) && Targets is { Count: <= MaxTargets } &&
        Targets.All(target => target is { Length: > 0 and <= Ipc.SnippetWireLimits.PathLength }) &&
        Message is { Length: > 0 and <= Ipc.SnippetWireLimits.DetailLength };
}
