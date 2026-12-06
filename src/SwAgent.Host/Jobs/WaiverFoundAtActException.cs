using SwAgent.Core.Safety;

namespace SwAgent.Host.Jobs;

/// <summary>
/// The act met a waivable rule the preflight could not probe, in a change whose mode asks before a check is skipped (SPEC/11
/// §2.3 item 4). It is thrown before the act's first write, so nothing changed; the bridge ends the change <c>not_confirmed</c>
/// with reason <c>waiver-found-at-act</c>, and a resubmission with <c>priorChangeId</c> carries the waiver into its preflight.
/// </summary>
internal sealed class WaiverFoundAtActException : IOException
{
    /// <summary>The reason the bridge reports.</summary>
    internal const string Reason = "waiver-found-at-act";

    /// <summary>A stop for the waiver.</summary>
    /// <param name="waiver">The waiver the act would need.</param>
    internal WaiverFoundAtActException(SafetyWaiver waiver)
        : base($"The act stopped before its first write: {waiver.Message} Nothing was changed. Resubmit the same request with " +
            "priorChangeId set to this change to carry this waiver into the preflight, where it is reviewed up front.")
    {
        Waiver = waiver;
        SafetyRules.Attach(this, waiver.RuleId);
        Data[SafetyRules.WaiversKey] = new[] { waiver };
    }

    /// <summary>The waiver the act would need.</summary>
    internal SafetyWaiver Waiver { get; }
}
