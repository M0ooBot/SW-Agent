using System.Globalization;

namespace SwAgent.Host.Connection;

/// <summary>One running SolidWorks as probed for attaching.</summary>
/// <param name="Pid">Its process id (from the moniker, confirmed by <c>GetProcessID</c>).</param>
/// <param name="Revision">Its <c>RevisionNumber</c> (<c>34.0.0</c>), or null when it did not answer.</param>
/// <param name="HasActiveDocument">Whether it has an active document.</param>
/// <param name="Started">Its process start time, or null when it cannot be read.</param>
/// <param name="Problem">Why it could not be probed, or null.</param>
/// <param name="StillStarting">Whether it answered but says its start-up has not completed (<c>StartupProcessCompleted</c> false).</param>
internal sealed record InstanceCandidate(int Pid, string? Revision, bool HasActiveDocument, DateTimeOffset? Started, string? Problem = null, bool StillStarting = false);

/// <summary>The instance chosen, or why none was.</summary>
/// <param name="Chosen">The instance to attach to, or null.</param>
/// <param name="Reason">How it was chosen, or why none was (for the log and the state).</param>
internal sealed record InstanceChoice(InstanceCandidate? Chosen, string Reason);

/// <summary>
/// Which running SolidWorks the worker attaches to (DESIGN.md §7.2, SPEC/01 §5.2). Usable: it
/// answered, its revision is 2024 (major 32) or newer, its start-up has completed, and its start
/// time is known (the journal is keyed by it). A SolidWorks 2026 asked to do work before its
/// start-up completed showed a box hidden and stopped answering for good (spike runs, 2026-11-18),
/// so one still starting is attached to only once it says it is done; the worker looks again every
/// poll. Among usable instances: one with an active document first (that is where the user
/// works), then the highest revision, then the longest-running process; the lowest process id only
/// makes the choice deterministic. A pinned process id (<c>--sw-pid</c>, Debug builds) overrides the
/// ranking but not the usability rules.
/// </summary>
internal static class InstanceRanking
{
    /// <summary>The oldest SolidWorks major the worker attaches to: 32, SolidWorks 2024.</summary>
    public const int MinimumMajor = 32;

    /// <summary>Picks the instance to attach to.</summary>
    /// <param name="candidates">Every instance probed.</param>
    /// <param name="pinnedPid">The only process id allowed, or null to rank.</param>
    /// <returns>The choice and its reason.</returns>
    public static InstanceChoice Choose(IReadOnlyCollection<InstanceCandidate> candidates, int? pinnedPid = null)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        if (pinnedPid is { } pin)
        {
            var pinned = candidates.FirstOrDefault(c => c.Pid == pin);
            if (pinned is null)
                return new(null, $"SolidWorks PID {pin} (--sw-pid) is not in the Running Object Table");
            var why = Unusable(pinned);
            return why is null ? new(pinned, $"PID {pin} pinned by --sw-pid") : new(null, $"SolidWorks PID {pin} (--sw-pid) {why}");
        }

        if (candidates.Count == 0)
            return new(null, "no SolidWorks in the Running Object Table");
        var usable = candidates.Where(c => Unusable(c) is null).ToList();
        if (usable.Count == 0)
            return new(null, "no usable SolidWorks: " + string.Join("; ", candidates.Select(c => $"PID {c.Pid} {Unusable(c)}")));

        usable.Sort(Compare);
        var best = usable[0];
        var reason = usable.Count == 1
            ? $"the only usable instance (of {candidates.Count})"
            : $"ranked first of {usable.Count} usable: active document {(best.HasActiveDocument ? "yes" : "no")}, revision {best.Revision}, started {best.Started:O}";
        return new(best, reason);
    }

    /// <summary>Why a candidate cannot be attached to, or null when it can.</summary>
    /// <param name="candidate">The candidate.</param>
    /// <returns>The reason, or null.</returns>
    public static string? Unusable(InstanceCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (candidate.Problem is not null)
            return "did not answer: " + candidate.Problem;
        if (ParseRevision(candidate.Revision) is not { } revision)
            return $"reported an unreadable revision '{candidate.Revision}'";
        if (revision[0] < MinimumMajor)
            return $"is revision {candidate.Revision}, older than SolidWorks 2024 ({MinimumMajor}.x)";
        if (candidate.StillStarting)
            return "is still starting (StartupProcessCompleted is false)";
        if (candidate.Started is null)
            return "has no readable start time";
        return null;
    }

    /// <summary>A revision as numbers: <c>34.1.1</c> is [34, 1, 1].</summary>
    /// <param name="revision">The revision text.</param>
    /// <returns>Its numbers, or null when it is not dot-separated non-negative integers.</returns>
    public static int[]? ParseRevision(string? revision)
    {
        if (string.IsNullOrWhiteSpace(revision))
            return null;
        var parts = revision.Trim().Split('.');
        var numbers = new int[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i]))
                return null;
        }
        return numbers;
    }

    // Better first: active document, then higher revision, then earlier start, then lower PID.
    private static int Compare(InstanceCandidate a, InstanceCandidate b)
    {
        var byDocument = b.HasActiveDocument.CompareTo(a.HasActiveDocument);
        if (byDocument != 0)
            return byDocument;
        var byRevision = CompareRevisions(ParseRevision(b.Revision)!, ParseRevision(a.Revision)!);
        if (byRevision != 0)
            return byRevision;
        var byStart = a.Started!.Value.CompareTo(b.Started!.Value);
        return byStart != 0 ? byStart : a.Pid.CompareTo(b.Pid);
    }

    private static int CompareRevisions(int[] a, int[] b)
    {
        for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            var x = i < a.Length ? a[i] : 0;
            var y = i < b.Length ? b[i] : 0;
            if (x != y)
                return x.CompareTo(y);
        }
        return 0;
    }
}
