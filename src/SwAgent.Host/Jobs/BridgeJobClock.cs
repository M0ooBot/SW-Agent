using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;

namespace SwAgent.Host.Jobs;

/// <summary>Projects bridge deadline samples onto the worker's monotonic clock.</summary>
internal sealed class BridgeJobClock(JobId jobId, int budgetMs, TimeProvider time)
{
    private sealed record Sample(long Revision, long Received, TimeSpan Remaining, TimeSpan Lease, bool Paused);

    private Sample _sample = new(0, time.GetTimestamp(), TimeSpan.FromMilliseconds(budgetMs), JobClockMessage.Lease, false);

    internal TimeSpan Remaining
    {
        get
        {
            var current = Volatile.Read(ref _sample);
            var elapsed = time.GetElapsedTime(current.Received);
            if (elapsed >= current.Lease)
                return TimeSpan.Zero;
            return current.Paused ? current.Remaining : current.Remaining - elapsed;
        }
    }

    internal bool LeaseExpired
    {
        get
        {
            var current = Volatile.Read(ref _sample);
            return time.GetElapsedTime(current.Received) >= current.Lease;
        }
    }

    // Only the pipe reader applies snapshots. The STA and the shield thread read atomically.
    internal void Apply(JobClockMessage clock)
    {
        var current = Volatile.Read(ref _sample);
        if (clock.JobId != jobId || clock.Revision <= current.Revision)
            return;
        var received = time.GetTimestamp();
        if (time.GetElapsedTime(current.Received, received) >= current.Lease)
            return;
        var transit = time.GetUtcNow() - clock.SampledAt;
        transit = transit < TimeSpan.Zero ? TimeSpan.Zero : transit;
        if (transit >= JobClockMessage.Lease)
            return;
        var remaining = clock.EffectiveDeadline - clock.SampledAt;
        if (!clock.Paused)
            remaining -= transit;
        Volatile.Write(ref _sample, new Sample(clock.Revision, received, remaining, JobClockMessage.Lease - transit, clock.Paused));
    }
}
