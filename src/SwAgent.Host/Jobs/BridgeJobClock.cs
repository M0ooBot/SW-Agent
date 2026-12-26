using System.Diagnostics;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;

namespace SwAgent.Host.Jobs;

/// <summary>Projects bridge deadline samples onto the worker's monotonic clock.</summary>
internal sealed class BridgeJobClock(JobId jobId, long budgetMs, TimeProvider time)
{
    private sealed record Sample(long Revision, long Received, TimeSpan Remaining, TimeSpan Lease, bool Paused, long StageSeq = 0, int StageAllowanceMs = 0);

    // The watchdog samples every 500 ms and the scheduler adjudicates every 250 ms.
    // Leave another scheduler interval for the pipe without suspending the deadline.
    internal static readonly TimeSpan RefreshWindow = TimeSpan.FromSeconds(1);

    private readonly object _update = new();

    // Test seams for WaitForBudget's timeout and sleep, so its tests can order a sample against the wait instead of racing it.
    internal TimeProvider WaitTime { get; init; } = TimeProvider.System;
    internal Action<object, TimeSpan> Sleep { get; init; } = static (gate, timeout) => Monitor.Wait(gate, timeout);

    internal readonly record struct Reading(TimeSpan Remaining, bool Paused, bool LeaseExpired, long StageSeq, int StageAllowanceMs);

    private Sample _sample = new(0, time.GetTimestamp(), TimeSpan.FromMilliseconds(budgetMs), JobClockMessage.Lease, false);

    internal TimeSpan Remaining => Read().Remaining;
    internal bool LeaseExpired => Read().LeaseExpired;

    internal Reading Read()
    {
        var current = Volatile.Read(ref _sample);
        var elapsed = time.GetElapsedTime(current.Received);
        var expired = elapsed >= current.Lease;
        return new(expired ? TimeSpan.Zero : current.Paused ? current.Remaining : current.Remaining - elapsed,
            current.Paused, expired, current.StageSeq, current.StageAllowanceMs);
    }

    internal void WaitForBudget(TimeSpan minimum, TimeSpan timeout, TimeSpan unwindReserve, Func<bool>? isHolding,
        CancellationToken cancel, CancellationToken release)
    {
        using var interrupted = cancel.Register(Wake);
        using var released = release.Register(Wake);
        lock (_update)
        {
            var started = WaitTime.GetTimestamp();
            while (true)
            {
                var current = Read();
                var left = timeout - WaitTime.GetElapsedTime(started);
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
                Sleep(_update, isHolding is not null && releasePoll < left ? releasePoll : left);
            }
        }

        void Wake()
        {
            lock (_update)
                Monitor.PulseAll(_update);
        }
    }

    internal Reading WaitForStage(long sequence, Func<bool>? isHolding, CancellationToken cancel, CancellationToken release) =>
        WaitForStage(sequence, JobClockMessage.Lease, requireUnpaused: false, isHolding, cancel, release);

    internal Reading WaitForStageResume(long sequence, Func<bool>? isHolding, CancellationToken cancel, CancellationToken release) =>
        WaitForStage(sequence, RefreshWindow, requireUnpaused: true, isHolding, cancel, release);

    private Reading WaitForStage(long sequence, TimeSpan timeout, bool requireUnpaused, Func<bool>? isHolding,
        CancellationToken cancel, CancellationToken release)
    {
        // Ignore old samples even if they still have ample budget. The bridge owns deadline expiry.
        var started = Stopwatch.GetTimestamp();
        lock (_update)
        {
            while (true)
            {
                var current = Read();
                var left = timeout - Stopwatch.GetElapsedTime(started);
                var arrived = current.StageSeq > sequence || current.StageSeq == sequence && (!requireUnpaused || !current.Paused);
                if (left <= TimeSpan.Zero || current.LeaseExpired || arrived ||
                    cancel.IsCancellationRequested || release.IsCancellationRequested || isHolding?.Invoke() == false)
                    return current;
                // Esc Esc changes local hold state without an IPC clock update.
                var poll = TimeSpan.FromMilliseconds(50);
                Monitor.Wait(_update, poll < left ? poll : left);
            }
        }
    }

    // Only the pipe reader applies snapshots. The STA and the shield thread read atomically.
    internal void Apply(JobClockMessage clock)
    {
        var current = Volatile.Read(ref _sample);
        if (clock.JobId != jobId || clock.Revision <= current.Revision || clock.StageSeq < current.StageSeq)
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
            Volatile.Write(ref _sample, new Sample(clock.Revision, received, remaining, JobClockMessage.Lease - transit, clock.Paused,
                clock.StageSeq, clock.StageAllowanceMs));
            Monitor.PulseAll(_update);
        }
    }
}
