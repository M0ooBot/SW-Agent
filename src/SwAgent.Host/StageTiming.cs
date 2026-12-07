using System.Diagnostics;

namespace SwAgent.Host;

/// <summary>Opt-in, bounded elapsed timings for one synchronous operation and its nested call sites.</summary>
/// <remarks>Used on the executing thread. Parent and child measurements may overlap.</remarks>
internal sealed class StageTiming
{
    // Cleanup accepts up to 32 artifacts. Leave room for 128 call sites per artifact.
    internal const int MaxEntries = 4096;

    internal const string TruncationMarker = "timingsTruncated";

    private readonly List<Sample> _samples;
    private readonly string _prefix;
    private readonly Action<Entry>? _record;
    private readonly Action<int, string>? _started;

    /// <summary>Reports stage entry before work and completion on scope disposal, using a shared sequence number.</summary>
    internal StageTiming(Action<Entry>? record = null, Action<int, string>? started = null)
        : this([], "", record, started)
    {
    }

    private StageTiming(List<Sample> samples, string prefix, Action<Entry>? record, Action<int, string>? started)
    {
        _samples = samples;
        _prefix = prefix;
        _record = record;
        _started = started;
    }

    internal StageTiming At(string callSite) => new(_samples, _prefix + callSite + ".", _record, _started);

    // A caller can defer the timing sink after a native call while still sealing the elapsed time at disposal.
    internal IDisposable? Measure(string stage, Action<Action>? deferRecord = null)
    {
        if (_samples.Count < MaxEntries)
        {
            var sample = new Sample(_prefix + stage, _samples.Count + 1, _record, deferRecord);
            _samples.Add(sample);
            sample.Start(_started);
            return sample;
        }

        if (_samples.Count == MaxEntries)
        {
            // Reserve one extra row so both the snapshot and a durable journal show that timings were dropped.
            var marker = new Sample(TruncationMarker, 0, _record, deferRecord);
            _samples.Add(marker);
            marker.Dispose();
        }
        return null;
    }

    internal string? LastStartedCallSite =>
        _samples.Count == 0 ? null : _samples[Math.Min(_samples.Count, MaxEntries) - 1].CallSite;

    internal Entry[] Snapshot()
    {
        var now = Stopwatch.GetTimestamp();
        return [.. _samples
            .Where(sample => sample.CallSite.StartsWith(_prefix, StringComparison.Ordinal) || sample.CallSite == TruncationMarker)
            .Select(sample =>
            {
                var entry = sample.Read(now);
                return entry.CallSite == TruncationMarker ? entry : entry with { CallSite = entry.CallSite[_prefix.Length..] };
            })];
    }

    internal sealed record Entry(string CallSite, double Milliseconds, int Sequence = 0);

    private sealed class Sample(string callSite, int sequence, Action<Entry>? record, Action<Action>? deferRecord) : IDisposable
    {
        internal string CallSite => callSite;
        private long? _start;
        private long? _end;

#pragma warning disable CA1031 // Optional diagnostics cannot replace an operation failure or cause a successful operation to fail.
        internal void Start(Action<int, string>? started)
        {
            try { started?.Invoke(sequence, callSite); }
            catch (Exception) { }

            // Exclude the journal write announcing this stage from its own duration.
            _start = Stopwatch.GetTimestamp();
        }

        internal Entry Read(long now) => new(callSite,
            _start is long start ? Stopwatch.GetElapsedTime(start, _end ?? now).TotalMilliseconds : 0, sequence);

        public void Dispose()
        {
            if (_end.HasValue)
                return;
            _end = Stopwatch.GetTimestamp();
            if (record is null)
                return;
            try
            {
                if (deferRecord is null)
                    Publish();
                else
                    deferRecord(Publish);
            }
            catch (Exception) { }
        }

        private void Publish()
        {
            try { record?.Invoke(Read(_end!.Value)); }
            catch (Exception) { }
        }
#pragma warning restore CA1031
    }
}

internal static class StageTimingExtensions
{
    internal static T Time<T>(this StageTiming? timing, string stage, Func<T> work)
    {
        using var elapsed = timing?.Measure(stage);
        return work();
    }

    internal static void Time(this StageTiming? timing, string stage, Action work)
    {
        using var elapsed = timing?.Measure(stage);
        work();
    }
}
