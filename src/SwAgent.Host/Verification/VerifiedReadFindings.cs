using SwAgent.Core.Ipc;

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

    private void AddCore(VerifiedReadFinding finding)
    {
        var hard = finding.Kind is not ("changedDuringJob" or "userActivation" or "userSelection" or "callbackFailed" or "scriptSkipped");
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
