using System.Diagnostics;

namespace SwAgent.Internal;

/// <summary>Collects the slowest known Kit operation on the job's STA.</summary>
internal sealed class KitMeasurements : IDisposable
{
    [ThreadStatic]
    private static KitMeasurements? _current;
    private readonly KitMeasurements? _previous = _current;

    internal KitMeasurements() => _current = this;

    internal string? SlowMember { get; private set; }
    internal long? SlowMemberMs { get; private set; }

    internal static T Measure<T>(string member, Func<T> operation)
    {
        var current = _current;
        if (current is null)
            return operation();
        var start = Stopwatch.GetTimestamp();
        try
        {
            return operation();
        }
        finally
        {
            var elapsed = Stopwatch.GetElapsedTime(start);
            if (elapsed > TimeSpan.FromSeconds(2) && elapsed.TotalMilliseconds > (current.SlowMemberMs ?? 0))
            {
                current.SlowMember = member;
                current.SlowMemberMs = (long)elapsed.TotalMilliseconds;
            }
        }
    }

    public void Dispose() => _current = _previous;
}
