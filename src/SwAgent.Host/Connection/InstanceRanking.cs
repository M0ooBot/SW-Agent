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

/// <summary>Which Running Object Table entries the attach may bind (SPEC/02 §9.2, §3.3, §2), decided before anything is bound.</summary>
/// <param name="Pids">The process ids whose monikers may be bound and probed.</param>
/// <param name="PinnedPid">The one process the choice is pinned to (<c>--sw-pid</c>, a recovering wait, or the tray's pin), or null to rank.</param>
/// <param name="PinnedBy">What pinned it, for the reason text: <c>--sw-pid</c> or <c>the tray</c>.</param>
/// <param name="WaitingReason">When nothing may be bound because a pin waits for its instance: why (the attach then binds nothing and does not fall back).</param>
/// <param name="Note">Something to log about the choice (a pin whose process has gone, or one outside the allow list), or null.</param>
internal sealed record BindPlan(IReadOnlyList<int> Pids, int? PinnedPid, string PinnedBy, string? WaitingReason = null, string? Note = null);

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

    /// <summary>The label of a pin given by <c>--sw-pid</c> (Debug builds), which wins over the tray's.</summary>
    public const string BySwPid = "--sw-pid";

    /// <summary>The label of the tray's pin (SPEC/02 §9.2).</summary>
    public const string ByTray = "the tray";

    /// <summary>
    /// Which monikers the attach may bind, before any is bound (SPEC/02 §9.2, §3.3, §2): never another
    /// slot's instance, never one outside a Debug allow list. <paramref name="onlyPid"/> (<c>--sw-pid</c>,
    /// or the SolidWorks a recovering worker waits for) wins over the tray's pin. A tray pin binds only
    /// its own process (by id and start time): while that process has no moniker yet the attach waits
    /// for it and does not fall back to another; a pin whose process no longer runs is ignored (the
    /// bridge clears it), and so is one the allow list leaves out.
    /// </summary>
    /// <param name="entries">The SolidWorks monikers in the Running Object Table, with their processes' start times (null when unreadable).</param>
    /// <param name="selection">The slot's instance choice.</param>
    /// <param name="onlyPid">The only process id allowed, or null.</param>
    /// <param name="isRunning">Whether a process with that id and start time runs (null: cannot tell).</param>
    /// <returns>What to bind.</returns>
    public static BindPlan ToBind(
        IReadOnlyList<(int Pid, DateTimeOffset? Start)> entries,
        InstanceSelection selection,
        int? onlyPid,
        Func<int, DateTimeOffset, bool?> isRunning)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(isRunning);
        var admitted = entries.Where(e => selection.Admits(e.Pid, e.Start)).ToList();
        var left = entries.Count - admitted.Count;
        var leftNote = left == 0 ? null : $"{left} SolidWorks left out by the slot's selection ({selection})";
        if (onlyPid is { } only)
            return new BindPlan([.. admitted.Where(e => e.Pid == only).Select(e => e.Pid)], only, BySwPid, Note: leftNote);

        if (selection.Pinned is { } pin)
        {
            if (isRunning(pin.Pid, pin.Start) == false)
                return new BindPlan([.. admitted.Select(e => e.Pid)], null, ByTray, Note: $"the pinned SolidWorks (PID {pin.Pid}) no longer runs: ranking as usual");
            if (!selection.Admits(pin.Pid, pin.Start))
                return new BindPlan([.. admitted.Select(e => e.Pid)], null, ByTray, Note: $"the pinned SolidWorks (PID {pin.Pid}) is not allowed by the slot's selection: ranking as usual");
            var pinned = admitted.Where(e => e.Pid == pin.Pid && e.Start == pin.Start).Select(e => e.Pid).ToList();
            return pinned.Count > 0
                ? new BindPlan(pinned, pin.Pid, ByTray)
                : new BindPlan([], pin.Pid, ByTray, WaitingFor(pin.Pid, "has no moniker in the Running Object Table yet"));
        }
        return new BindPlan([.. admitted.Select(e => e.Pid)], null, ByTray, Note: leftNote);
    }

    /// <summary>The reason a pinned instance is waited for.</summary>
    /// <param name="pid">Its process id.</param>
    /// <param name="why">Why it is not usable yet.</param>
    /// <returns>The reason (<c>sw_status</c>'s <c>waitingFor</c>, SPEC/02 §9.2).</returns>
    public static string WaitingFor(int pid, string why) => $"waiting for the pinned SolidWorks (PID {pid}) to finish starting: it {why}";

    /// <summary>Picks the instance to attach to.</summary>
    /// <param name="candidates">Every instance probed.</param>
    /// <param name="pinnedPid">The only process id allowed, or null to rank.</param>
    /// <param name="pinnedBy">What pinned it: <see cref="BySwPid"/> or <see cref="ByTray"/>.</param>
    /// <returns>The choice and its reason.</returns>
    public static InstanceChoice Choose(IReadOnlyCollection<InstanceCandidate> candidates, int? pinnedPid = null, string pinnedBy = BySwPid)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        if (pinnedPid is { } pin)
        {
            var pinned = candidates.FirstOrDefault(c => c.Pid == pin);
            var tray = pinnedBy == ByTray;
            if (pinned is null)
                return new(null, tray ? WaitingFor(pin, "has no moniker in the Running Object Table yet") : $"SolidWorks PID {pin} ({pinnedBy}) is not in the Running Object Table");
            var why = Unusable(pinned);
            if (why is null)
                return new(pinned, $"PID {pin} pinned by {pinnedBy}");
            return new(null, tray ? WaitingFor(pin, why) : $"SolidWorks PID {pin} ({pinnedBy}) {why}");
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
