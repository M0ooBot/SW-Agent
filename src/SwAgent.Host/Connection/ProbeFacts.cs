using System.Collections.Concurrent;

namespace SwAgent.Host.Connection;

/// <summary>What the attach last read from one SolidWorks it bound (SPEC/02 §9.1: the instances scan reports it, never asks itself).</summary>
/// <param name="Start">The process start time, when read.</param>
/// <param name="Revision">Its <c>RevisionNumber</c>, when it answered.</param>
/// <param name="StartupDone">Its <c>StartupProcessCompleted</c>, when it was asked.</param>
/// <param name="Problem">Why it could not be probed, or null.</param>
internal sealed record ProbeFact(DateTimeOffset? Start, string? Revision, bool? StartupDone, string? Problem);

/// <summary>The attach's probes by process id, written on the STA thread and read by the instances scan. Any thread.</summary>
internal sealed class ProbeFacts
{
    private readonly ConcurrentDictionary<int, ProbeFact> _facts = new();

    /// <summary>Records a probe.</summary>
    /// <param name="candidate">What the probe read.</param>
    public void Record(InstanceCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        bool? startupDone = candidate.StillStarting ? false
            : candidate.Problem is null && InstanceRanking.ParseRevision(candidate.Revision) is [>= InstanceRanking.MinimumMajor, ..] ? true
            : null;
        _facts[candidate.Pid] = new ProbeFact(candidate.Started, candidate.Revision, startupDone, candidate.Problem);
    }

    /// <summary>Records what an attach read of the instance it attached to.</summary>
    /// <param name="instance">The attached instance.</param>
    public void Record(AttachedInstance instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        _facts[instance.Pid] = new ProbeFact(instance.Started, instance.Revision, true, null);
    }

    /// <summary>The last probe of a process, when its start time matches (a reused id is another process).</summary>
    /// <param name="pid">The process id.</param>
    /// <param name="start">Its start time, or null when unreadable.</param>
    /// <returns>The probe, or null.</returns>
    public ProbeFact? For(int pid, DateTimeOffset? start) =>
        _facts.TryGetValue(pid, out var fact) && (fact.Start is null || start is null || fact.Start == start) ? fact : null;
}
