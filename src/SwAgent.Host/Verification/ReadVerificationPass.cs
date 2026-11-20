namespace SwAgent.Host.Verification;

internal sealed class ReadVerificationPass
{
    private readonly HashSet<VerifiedReadFinding> _observed = [];

    internal IReadOnlyCollection<VerifiedReadFinding> Observed => _observed;

    internal bool Run(Func<long> epoch, Action<Action<VerifiedReadFinding>> compare, CancellationToken cancel,
        Action<VerifiedReadFinding>? consume = null)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            cancel.ThrowIfCancellationRequested();
            var before = epoch();
            compare(consume ?? (finding => _observed.Add(finding)));
            cancel.ThrowIfCancellationRequested();
            if (epoch() == before)
                return true;
        }
        return false;
    }
}
