using System.Diagnostics;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;

namespace SwAgent.Host.Jobs;

/// <summary>Projects bridge deadline samples onto the worker's monotonic clock.</summary>
internal sealed class BridgeJobClock(JobId jobId, int budgetMs, TimeProvider time)
{
    private sealed record Sample(long Revision, long Received, TimeSpan Remaining, TimeSpan Lease, bool Paused);

    private readonly object _update = new();

    internal readonly record struct Reading(TimeSpan Remaining, bool Paused, bool LeaseExpired);

    private Sample _sample = new(0, time.GetTimestamp(), TimeSpan.FromMilliseconds(budgetMs), JobClockMessage.Lease, false);

    internal TimeSpan Remaining => Read().Remaining;
    internal bool LeaseExpired => Read().LeaseExpired;

    internal Reading Read()
    {
        var current = Volatile.Read(ref _sample);
        var elapsed = time.GetElapsedTime(current.Received);
        var expired = elapsed >= current.Lease;
        return new(expired ? TimeSpan.Zero : current.Paused ? current.Remaining : current.Remaining - elapsed,
            current.Paused, expired);
    }

    internal void WaitForBudget(TimeSpan minimum, TimeSpan timeout, TimeSpan unwindReserve, Func<bool>? isHolding,
        CancellationToken cancel, CancellationToken release)
    {
        using var interrupted = cancel.Register(Wake);
        using var released = release.Register(Wake);
        lock (_update)
        {
            var started = Stopwatch.GetTimestamp();
            while (true)
            {
                var current = Read();
                var left = timeout - Stopwatch.GetElapsedTime(started);
                if (!current.Paused)
                {
                    var available = current.Remaining - unwindReserve;
                    if (available < left)
                        left = available;
                }
                if (left <= TimeSpan.Zero || cancel.IsCancellationRequested || release.IsCancellationRequested || current.LeaseExpired ||
                    isHolding?.Invoke() == false ||
                    (!current.Paused && current.Remaining >= minimum))
                    return;
                // Esc Esc is local to the frame hold, so poll its cheap atomic state while waiting for IPC.
                var releasePoll = TimeSpan.FromMilliseconds(50);
                Monitor.Wait(_update, isHolding is not null && releasePoll < left ? releasePoll : left);
            }
        }

        void Wake()
        {
            lock (_update)
                Monitor.PulseAll(_update);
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
        lock (_update)
        {
            Volatile.Write(ref _sample, new Sample(clock.Revision, received, remaining, JobClockMessage.Lease - transit, clock.Paused));
            Monitor.PulseAll(_update);
        }
    }
}
