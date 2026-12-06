using SwAgent.Core.Ipc;
using SwAgent.Core.Safety;

namespace SwAgent.Host.Verification;

/// <summary>A bounded stream with reserved slots for evidence that changes the verdict.</summary>
internal sealed class VerifiedReadFindings(Func<string, string> display, Action<VerifiedReadFinding>? publish)
{
    private readonly List<VerifiedReadFinding> _items = [];
    private readonly HashSet<string> _reserved = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private int _ordinary;

    internal IReadOnlyList<VerifiedReadFinding> Items => _items;
    internal bool Failed { get; private set; }

    internal void Add(VerifiedReadFinding finding)
    {
        lock (_gate)
            AddCore(finding);
    }

    /// <summary>Whether a finding fails verification: everything but the user's own activity, a failed callback and a skipped script.</summary>
    internal static bool IsHard(string kind) =>
        kind is not ("changedDuringJob" or "userActivation" or "userSelection" or "callbackFailed" or "scriptSkipped");

    /// <summary>
    /// The safety rule a failed verification carries (SPEC/11 §4.1): a SolidWorks save during the read is the hard floor; any
    /// other hard finding but a lost connection is missing proof; a lost connection alone is no safety rule.
    /// </summary>
    internal static string? RuleOf(IEnumerable<VerifiedReadFinding> findings)
    {
        var kinds = findings.Select(finding => finding.Kind).Where(IsHard).ToArray();
        return kinds.Contains("solidWorksSave") ? SafetyRules.FloorReadSaved :
            kinds.Any(kind => kind != "connectionLost") ? SafetyRules.ProofReadVerifyFindings : null;
    }

    private void AddCore(VerifiedReadFinding finding)
    {
        var hard = IsHard(finding.Kind);
        Failed |= hard;
        var slot = finding.Kind switch
        {
            "callbackFailed" or "preflight" or "comparisonInterrupted" or "connectionLost" or "reportedWrite" => finding.Kind,
            _ => hard ? "firstHardFailure" : null,
        };
        var reserved = slot is not null && _reserved.Add(slot);
        if (!reserved && _ordinary >= SnippetWireLimits.Findings && _reserved.Contains("overflow"))
            return;

        var identity = finding.Identity ?? string.Empty;
        var detail = SnippetWireLimits.Clip(finding.Evidence, SnippetWireLimits.DetailLength);
        var row = finding with
        {
            Identity = SnippetWireLimits.Clip(identity.Length <= 32_767 ? display(identity) : identity, SnippetWireLimits.PathLength),
            Evidence = detail,
        };
        if (_items.Contains(row))
            return;
        if (!reserved && _ordinary >= SnippetWireLimits.Findings)
        {
            Failed = true;
            if (_reserved.Add("overflow"))
                Record(new("findingsOverflow", "(session)", "Additional findings were omitted. The full comparison evidence is unavailable."));
            return;
        }
        if (!reserved)
            _ordinary++;
        Record(row);
    }

    private void Record(VerifiedReadFinding finding)
    {
        _items.Add(finding);
        publish?.Invoke(finding);
    }

    internal static string Diagnosis(Exception error)
    {
        var message = SnippetWireLimits.Clip(error.Message, SnippetWireLimits.DetailLength);
        return string.IsNullOrWhiteSpace(message) ? error.GetType().Name : message;
    }
}
