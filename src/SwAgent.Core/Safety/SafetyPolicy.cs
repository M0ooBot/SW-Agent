namespace SwAgent.Core.Safety;

/// <summary>What a mode does with a rule that would refuse (SPEC/11 §1).</summary>
public enum SafetyDecision
{
    /// <summary>The request is refused.</summary>
    Refuse,

    /// <summary>The user is asked once in the tray.</summary>
    Ask,

    /// <summary>The job runs, and the waiver is recorded and returned.</summary>
    Warn,

    /// <summary>The tray confirmation is skipped and recorded.</summary>
    Skip,
}

/// <summary>Why a refusal is not overridable: the wire value of <c>error.reason</c>.</summary>
public static class SafetyRefusalReasons
{
    /// <summary>A plumbing rule.</summary>
    public const string Plumbing = "plumbing";
    /// <summary>A hard-floor rule.</summary>
    public const string Floor = "floor";
    /// <summary>A floor-ask rule: every mode asks the user, so no mode changes the outcome.</summary>
    public const string FloorAsk = "floor-ask";
    /// <summary>Something the agent asked for.</summary>
    public const string Contract = "contract";
    /// <summary>A route not verified on this revision.</summary>
    public const string Revision = "revision";
    /// <summary>A relaxable rule whose relaxed path does not exist yet.</summary>
    public const string NoRelaxedPath = "no-relaxed-path";
    /// <summary>The refusal carries no classified rule.</summary>
    public const string Unclassified = SafetyRules.Unclassified;
    /// <summary>The user declined the change at its confirmation: a decision, which no mode overrides.</summary>
    public const string Declined = "declined";
    /// <summary>The user moved to a stricter safety mode while the change waited for their answer (SPEC/11 §5.2 item 5): their decision too.</summary>
    public const string Withdrawn = "withdrawn";
    /// <summary>The caller (an extension or a service client) may never use the route, in any mode.</summary>
    public const string Caller = "caller";
}

/// <summary>The bridge's mode policy (SPEC/11 §1, §2.2): one mechanism for all three modes.</summary>
public static class SafetyPolicy
{
    /// <summary>What <paramref name="mode"/> does with <paramref name="rule"/>. An unclassified refusal (null) refuses in every mode.</summary>
    /// <param name="rule">The rule, or null for an unclassified refusal.</param>
    /// <param name="mode">The mode.</param>
    /// <returns>The decision.</returns>
    public static SafetyDecision Decide(SafetyRule? rule, SafetyMode mode)
    {
        if (rule is null)
            return SafetyDecision.Refuse;
        return rule.Class switch
        {
            SafetyRuleClass.FloorAsk => SafetyDecision.Ask,
            SafetyRuleClass.Approval => mode == SafetyMode.Auto && rule.RelaxedPath is not null ? SafetyDecision.Skip : SafetyDecision.Ask,
            // A mode capability (the unrestricted snippet, the observed read) runs in Auto and asks in Ask (SPEC/11 §7.1, §6.1 item 7).
            SafetyRuleClass.Mode when rule.RelaxedPath is not null => mode switch
            {
                SafetyMode.Ask => SafetyDecision.Ask,
                SafetyMode.Auto => SafetyDecision.Warn,
                _ => SafetyDecision.Refuse,
            },
            SafetyRuleClass.Proof or SafetyRuleClass.Scope or SafetyRuleClass.Backup when rule.RelaxedPath is not null => mode switch
            {
                SafetyMode.Ask => SafetyDecision.Ask,
                SafetyMode.Auto => SafetyDecision.Warn,
                _ => SafetyDecision.Refuse,
            },
            _ => SafetyDecision.Refuse,
        };
    }

    /// <summary>
    /// Whether Ask or Auto would let a request through that Guarded stops (<c>error.overridable</c>): the user's choice of mode,
    /// not the agent, decides it. A rule every mode asks about, or refuses, is not overridable.
    /// </summary>
    /// <param name="rule">The rule, or null for an unclassified refusal.</param>
    /// <returns>Whether a mode other than Guarded changes the outcome.</returns>
    public static bool Overridable(SafetyRule? rule)
    {
        var guarded = Decide(rule, SafetyMode.Guarded);
        return LetsThrough(SafetyMode.Ask) || LetsThrough(SafetyMode.Auto);

        bool LetsThrough(SafetyMode mode) => Decide(rule, mode) is var decision && decision != SafetyDecision.Refuse && decision != guarded;
    }

    /// <summary>Whether the same request would proceed in Ask mode, with the user's answer where Ask asks (<c>diagnostic.approvalCouldProceed</c>).</summary>
    /// <param name="rule">The rule, or null for an unclassified refusal.</param>
    /// <returns>Whether Ask mode would not refuse it.</returns>
    public static bool ProceedsInAsk(SafetyRule? rule) => Decide(rule, SafetyMode.Ask) != SafetyDecision.Refuse;

    /// <summary>Why a refusal is not overridable (<c>error.reason</c>), or null when it is.</summary>
    /// <param name="rule">The rule, or null for an unclassified refusal.</param>
    /// <returns>A <see cref="SafetyRefusalReasons"/> value, or null.</returns>
    public static string? Reason(SafetyRule? rule) => Overridable(rule) ? null : rule?.Class switch
    {
        null => SafetyRefusalReasons.Unclassified,
        SafetyRuleClass.Plumbing => SafetyRefusalReasons.Plumbing,
        SafetyRuleClass.Floor => SafetyRefusalReasons.Floor,
        SafetyRuleClass.FloorAsk => SafetyRefusalReasons.FloorAsk,
        SafetyRuleClass.Contract => SafetyRefusalReasons.Contract,
        SafetyRuleClass.Revision => SafetyRefusalReasons.Revision,
        _ => SafetyRefusalReasons.NoRelaxedPath,
    };

    /// <summary>The wire name of a class: <c>plumbing</c>, <c>floor</c>, <c>floor-ask</c>, <c>contract</c>, <c>revision</c>, <c>proof</c>, <c>scope</c>, <c>backup</c>, <c>approval</c> or <c>mode</c>.</summary>
    /// <param name="class">The class.</param>
    /// <returns>The name.</returns>
    public static string ToWire(this SafetyRuleClass @class) => @class switch
    {
        SafetyRuleClass.Plumbing => "plumbing",
        SafetyRuleClass.Floor => "floor",
        SafetyRuleClass.FloorAsk => "floor-ask",
        SafetyRuleClass.Contract => "contract",
        SafetyRuleClass.Revision => "revision",
        SafetyRuleClass.Proof => "proof",
        SafetyRuleClass.Scope => "scope",
        SafetyRuleClass.Backup => "backup",
        SafetyRuleClass.Approval => "approval",
        SafetyRuleClass.Mode => "mode",
        _ => throw new ArgumentOutOfRangeException(nameof(@class), @class, "Unknown rule class."),
    };
}
