using System.Globalization;
using SwAgent.Core.Ipc;

namespace SwAgent.Bridge.Watchdog;

/// <summary>What the health history says about the attached SolidWorks (issue #12), worst first.</summary>
internal enum HealthState
{
    /// <summary>Nothing seen.</summary>
    Ok,

    /// <summary>Only recent hangs, or faults a job caught and carried on past: worth watching, not a restart.</summary>
    Warning,

    /// <summary>A known "unusable" dialog, an internal fault in a call or a crash report: SolidWorks should be restarted.</summary>
    RestartRecommended,
}

/// <summary>What one health warning is about.</summary>
internal enum HealthKind
{
    /// <summary>A dialog that matches <see cref="UnusableDialogs"/>.</summary>
    Dialog,

    /// <summary>A hang window: the main frame stopped answering (<c>IsHungAppWindow</c>), from when the watchdog saw it until it answered again.</summary>
    Hang,

    /// <summary>A worker job's call failed with RPC_E_SERVERFAULT (0x80010105): SolidWorks failed inside the call and kept running (<c>sw_faulted</c>).</summary>
    Fault,

    /// <summary>Windows logged an Application Error (event 1000) for SolidWorks.</summary>
    Crash,

    /// <summary>Windows logged an Application Hang (event 1002) for SolidWorks.</summary>
    HangReport,

    /// <summary>A job saw RPC_E_SERVERFAULT, caught it and carried on (the job's own result is not that failure): a warning, not a restart.</summary>
    IgnoredFault,

    /// <summary>SW-Agent pressed OK on a known informational dialog (<see cref="KnownDialogs"/>, SPEC/11 §14): a record, not a warning.</summary>
    Acknowledged,
}

/// <summary>One entry of the health history.</summary>
/// <param name="Kind">What it is about.</param>
/// <param name="At">When it began (a dialog: when the watchdog first saw it).</param>
/// <param name="Pid">The SolidWorks process.</param>
/// <param name="Message">What it means, for the agent.</param>
internal sealed record HealthWarning(HealthKind Kind, DateTimeOffset At, int Pid, string Message)
{
    /// <summary>When a hang ended; null while it lasts, and for every other kind.</summary>
    public DateTimeOffset? Until { get; init; }

    /// <summary>A dialog's title.</summary>
    public string? Title { get; init; }

    /// <summary>A dialog's text.</summary>
    public string? Text { get; init; }

    /// <summary>The <see cref="UnusableDialog.Id"/> a dialog matched.</summary>
    public string? Pattern { get; init; }

    /// <summary>A dialog's window, so the summary does not say the same dialog twice; not on the wire.</summary>
    public nint Hwnd { get; init; }

    /// <summary>Whether this entry alone calls for a restart.</summary>
    public bool CallsForRestart => Kind is HealthKind.Dialog or HealthKind.Fault or HealthKind.Crash;

    /// <summary>Whether it only warns, and only while recent (<see cref="HealthHistory.RecentWarnings"/>): hangs and faults a job carried on past.</summary>
    public bool Transient => Kind is HealthKind.Hang or HealthKind.HangReport or HealthKind.IgnoredFault;

    /// <summary>Whether it is a hang window still open.</summary>
    public bool Ongoing => Kind == HealthKind.Hang && Until is null;
}

/// <summary>The health history of one SolidWorks process, as <c>sw_status</c> shows it.</summary>
/// <param name="State">The worst of its entries.</param>
/// <param name="Instance">The SolidWorks process it is about; null before any was attached.</param>
/// <param name="Warnings">Its entries, oldest first.</param>
/// <param name="AsOf">When it was read (an ongoing hang's duration runs to here).</param>
internal sealed record HealthReport(HealthState State, InstanceRef? Instance, IReadOnlyList<HealthWarning> Warnings, DateTimeOffset AsOf)
{
    /// <summary>The newest entry that calls for a restart, or null.</summary>
    public HealthWarning? RestartReason => Warnings.LastOrDefault(w => w.CallsForRestart);
}

/// <summary>
/// The bounded, retained health history of the slot's SolidWorks processes (issue #12). The watchdog only ever publishes
/// what it sees now; this keeps what mattered after it is gone: a dialog that matches <see cref="UnusableDialogs"/>, each
/// hang window (start, end, duration), each internal fault of a worker job's call (<c>sw_faulted</c>, or a fault the job
/// caught and carried on past) and each crash or hang report Windows logged. Every entry carries its time and the
/// SolidWorks PID. Each SolidWorks process (PID and start time) has its own history: the attached one is shown, and one
/// switched away from is kept, so switching back (a pin) finds it again; at most <see cref="Instances"/> are kept, and
/// those of processes that no longer run are dropped at the next attach. Each holds at most <see cref="Capacity"/>
/// entries; past that the oldest finished transient entry goes first, then the oldest entry. Hangs and caught faults make
/// the state <see cref="HealthState.Warning"/> only while recent (<see cref="RecentWarnings"/>). Not thread-safe: the
/// supervisor uses it under its lock.
/// </summary>
/// <param name="stillRuns">Whether a SolidWorks process still runs (PID and start time); null keeps every history until the <see cref="Instances"/> bound.</param>
internal sealed class HealthHistory(Func<InstanceRef, bool>? stillRuns = null)
{
    /// <summary>The most entries kept per SolidWorks.</summary>
    public const int Capacity = 20;

    /// <summary>The most SolidWorks processes whose history is kept.</summary>
    public const int Instances = 4;

    /// <summary>
    /// A recorded dialog's window seen again within this long after it went is the same dialog (one missed watchdog poll,
    /// or the hold moving to a child box, restarts its <see cref="SeenDialog.Since"/>); later, a reused handle is a new one.
    /// </summary>
    public static readonly TimeSpan DialogGap = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long a finished transient entry (a hang, a fault a job carried on past) counts toward
    /// <see cref="HealthState.Warning"/>: long rebuilds trip the hung-window test routinely, so an old one stays in the list
    /// as history but no longer colours the state.
    /// </summary>
    public static readonly TimeSpan RecentWarnings = TimeSpan.FromMinutes(15);

    private readonly Func<InstanceRef, bool> _stillRuns = stillRuns ?? (_ => true);
    private readonly List<InstanceHealth> _histories = []; // least recently attached first
    private InstanceHealth? _current;

    /// <summary>The SolidWorks process shown (the attached one, or the last one attached), or null.</summary>
    public InstanceRef? Instance => _current?.Instance;

    /// <summary>
    /// Follows the attached SolidWorks: shows its history, kept from before when it was attached earlier. A hang still
    /// open in the history switched away from ends now. Histories of processes that no longer run are dropped.
    /// </summary>
    /// <param name="instance">The SolidWorks attached now.</param>
    /// <param name="now">The time.</param>
    /// <returns>True when another SolidWorks was shown before (a switch).</returns>
    public bool Attach(InstanceRef instance, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(instance);
        if (instance == _current?.Instance)
            return false;
        var switched = _current is not null;
        _current?.EndHang(now);
        _current = For(instance);
        _histories.Remove(_current);
        _histories.Add(_current);
        Prune();
        return switched;
    }

    /// <summary>
    /// Takes a watchdog report about the shown SolidWorks: opens a hang window when the frame stops answering and closes
    /// it when it answers again or the watchdog stops watching that process; records a dialog that matches
    /// <see cref="UnusableDialogs"/> once, as soon as its title or text matches.
    /// </summary>
    /// <param name="report">What the watchdog saw.</param>
    /// <returns>The entries recorded (a closed hang window included); empty when nothing changed.</returns>
    public IReadOnlyList<HealthWarning> Observe(WatchdogReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return _current?.Observe(report) ?? [];
    }

    /// <summary>
    /// Records a worker job's call that SolidWorks failed inside (<c>sw_faulted</c>, or the job's server-fault finding),
    /// in the history of the SolidWorks the job ran in, shown or not: sticky for that process.
    /// </summary>
    /// <param name="instance">The SolidWorks the job ran in.</param>
    /// <param name="at">When the result arrived.</param>
    /// <param name="job">The job, as the agent knows it.</param>
    /// <returns>The entry.</returns>
    public HealthWarning RecordFault(InstanceRef instance, DateTimeOffset at, string job)
    {
        ArgumentNullException.ThrowIfNull(instance);
        return Track(instance).Add(new HealthWarning(HealthKind.Fault, at, instance.Pid,
            $"SolidWorks failed inside a call of SW-Agent job {job} (RPC_E_SERVERFAULT, 0x80010105): it may have crashed internally and keeps running damaged."));
    }

    /// <summary>Records a fault a job caught and carried on past (its result is not that failure): a warning while recent.</summary>
    /// <param name="instance">The SolidWorks the job ran in.</param>
    /// <param name="at">When the result arrived.</param>
    /// <param name="job">The job, as the agent knows it.</param>
    /// <returns>The entry.</returns>
    public HealthWarning RecordIgnoredFault(InstanceRef instance, DateTimeOffset at, string job)
    {
        ArgumentNullException.ThrowIfNull(instance);
        return Track(instance).Add(new HealthWarning(HealthKind.IgnoredFault, at, instance.Pid,
            $"SolidWorks failed inside a call SW-Agent job {job} made and caught (RPC_E_SERVERFAULT, 0x80010105); the job carried on. Watch for odd behaviour."));
    }

    /// <summary>
    /// Records a known informational dialog SW-Agent answered (SPEC/11 §14) in the history of its SolidWorks, shown or not
    /// (it may be starting, not attached yet): a record that changes no state.
    /// </summary>
    /// <param name="instance">The SolidWorks the dialog belonged to.</param>
    /// <param name="done">What the acknowledger did.</param>
    /// <returns>The entry.</returns>
    public HealthWarning RecordAcknowledged(InstanceRef instance, DialogAcknowledgement done)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(done);
        return Track(instance).Add(new HealthWarning(HealthKind.Acknowledged, done.At, instance.Pid,
            $"SW-Agent clicked {done.Pressed} on “{done.Title}”{(done.Starting ? " while SolidWorks started" : "")}: a known informational message (SPEC/11 §14).")
        {
            Title = done.Title,
            Text = done.Text,
            Pattern = done.Entry?.Id,
            Hwnd = done.Hwnd,
        });
    }

    /// <summary>Records a crash or hang report Windows logged for the shown SolidWorks, once per log record.</summary>
    /// <param name="report">The report.</param>
    /// <returns>The entry, or null when the report is about another process or already recorded.</returns>
    public HealthWarning? RecordAppEvent(AppEvent report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return _current?.RecordAppEvent(report);
    }

    /// <summary>Whether the history of a SolidWorks has an entry of a kind within a window of a time (one incident told once).</summary>
    /// <param name="instance">The SolidWorks.</param>
    /// <param name="kind">The kind.</param>
    /// <param name="at">The time.</param>
    /// <param name="window">How far from it, either way.</param>
    /// <returns>True when it has.</returns>
    public bool HasNear(InstanceRef instance, HealthKind kind, DateTimeOffset at, TimeSpan window) =>
        _histories.Find(h => h.Instance == instance) is { } history && history.Warnings.Any(w => w.Kind == kind && (w.At - at).Duration() <= window);

    /// <summary>The shown SolidWorks' history as it is now.</summary>
    /// <param name="now">The time (an ongoing hang's duration runs to it).</param>
    /// <returns>The report.</returns>
    public HealthReport Report(DateTimeOffset now) => _current?.Report(now) ?? new HealthReport(HealthState.Ok, null, [], now);

    /// <summary>Whether an entry is transient (<see cref="HealthWarning.Transient"/>) and ongoing or ended within <see cref="RecentWarnings"/>.</summary>
    /// <param name="warning">The entry.</param>
    /// <param name="now">The time.</param>
    /// <returns>True when it is.</returns>
    public static bool IsRecent(HealthWarning warning, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(warning);
        return warning.Transient && (warning.Ongoing || now - (warning.Until ?? warning.At) <= RecentWarnings);
    }

    /// <summary>Whole seconds, at least 1.</summary>
    /// <param name="duration">The duration.</param>
    /// <returns>The seconds.</returns>
    public static long Seconds(TimeSpan duration) => Math.Max(1, (long)Math.Round(duration.TotalSeconds, MidpointRounding.AwayFromZero));

    private InstanceHealth For(InstanceRef instance) => _histories.Find(h => h.Instance == instance) ?? new InstanceHealth(instance);

    // A history for a SolidWorks a job result names: kept beside the shown one (it may be one switched away from).
    private InstanceHealth Track(InstanceRef instance)
    {
        var history = For(instance);
        if (!_histories.Contains(history))
        {
            _histories.Insert(0, history);
            _current ??= history;
            Prune(history);
        }
        return history;
    }

    // Drops the histories of processes that no longer run, then the least recently attached past the bound; never the shown one or keep.
    private void Prune(InstanceHealth? keep = null)
    {
        _histories.RemoveAll(h => h != _current && h != keep && !_stillRuns(h.Instance));
        while (_histories.Count > Instances)
            _histories.Remove(_histories.First(h => h != _current && h != keep));
    }

    /// <summary>One SolidWorks process's entries.</summary>
    private sealed class InstanceHealth(InstanceRef instance)
    {
        private readonly List<HealthWarning> _warnings = [];
        private readonly Dictionary<nint, DateTimeOffset> _dialogs = []; // recorded dialogs' windows: when last seen up (or when they went)
        private readonly HashSet<(long Record, DateTimeOffset At)> _events = []; // a cleared log numbers its records again
        private nint? _shownDialog; // the recorded dialog the last report showed

        public InstanceRef Instance { get; } = instance;

        public IReadOnlyList<HealthWarning> Warnings => _warnings;

        public void EndHang(DateTimeOffset now)
        {
            var open = _warnings.FindIndex(w => w.Ongoing);
            if (open >= 0)
                _warnings[open] = Ended(_warnings[open], now);
        }

        public List<HealthWarning> Observe(WatchdogReport report)
        {
            var changed = new List<HealthWarning>();
            var ours = report.Pid == Instance.Pid && (report.Start is not { } start || start == Instance.Start);
            var open = _warnings.FindIndex(w => w.Ongoing);
            if (open >= 0 && (!ours || !report.Hung))
            {
                _warnings[open] = Ended(_warnings[open], report.AsOf);
                changed.Add(_warnings[open]);
            }
            if (!ours)
                return changed;
            if (report.Hung && open < 0)
                changed.Add(Add(new HealthWarning(HealthKind.Hang, report.AsOf, Instance.Pid, "SolidWorks' main window is not responding (a long rebuild does this too).")));
            var dialog = report.Dialog;
            if (_shownDialog is { } shownBefore && dialog?.Hwnd != shownBefore)
                _dialogs[shownBefore] = report.AsOf; // it went now
            var known = dialog is not null && _dialogs.TryGetValue(dialog.Hwnd, out var lastSeen)
                && (dialog.Hwnd == _shownDialog || report.AsOf - lastSeen <= DialogGap);
            _shownDialog = known ? dialog!.Hwnd : null;
            if (known)
            {
                _dialogs[dialog!.Hwnd] = report.AsOf;
                if (dialog.Text is { } text && _warnings.FindLastIndex(w => w.Kind == HealthKind.Dialog && w.Hwnd == dialog.Hwnd) is var entry and >= 0
                    && _warnings[entry].Text is null)
                {
                    _warnings[entry] = _warnings[entry] with { Text = text }; // matched on its title before the reader had its text
                    changed.Add(_warnings[entry]);
                }
            }
            else if (dialog is not null && UnusableDialogs.Match(dialog.Title, dialog.Text) is { } pattern)
            {
                _dialogs[dialog.Hwnd] = report.AsOf;
                _shownDialog = dialog.Hwnd;
                changed.Add(Add(new HealthWarning(HealthKind.Dialog, dialog.Since, Instance.Pid, $"SolidWorks showed “{dialog.Title}”: {pattern.Meaning}.")
                {
                    Title = dialog.Title,
                    Text = dialog.Text,
                    Pattern = pattern.Id,
                    Hwnd = dialog.Hwnd,
                }));
            }
            return changed;
        }

        public HealthWarning? RecordAppEvent(AppEvent report)
        {
            if (!report.Of(Instance.Pid, Instance.Start) || !_events.Add((report.RecordId, report.At)))
                return null;
            return report.EventId == AppEvent.ApplicationError
                ? Add(new HealthWarning(HealthKind.Crash, report.At, report.Pid,
                    $"Windows logged a SolidWorks crash (Application Error, event 1000{Exception(report)}); SolidWorks kept running but may be damaged."))
                : Add(new HealthWarning(HealthKind.HangReport, report.At, report.Pid,
                    "Windows logged SolidWorks as hung (Application Hang, event 1002)."));
        }

        public HealthReport Report(DateTimeOffset now)
        {
            var state = _warnings.Any(w => w.CallsForRestart) ? HealthState.RestartRecommended
                : _warnings.Any(w => IsRecent(w, now)) ? HealthState.Warning
                : HealthState.Ok;
            return new HealthReport(state, Instance, [.. _warnings], now);
        }

        public HealthWarning Add(HealthWarning warning)
        {
            // Make room first, so the entry just recorded is never the one dropped.
            while (_warnings.Count >= Capacity)
            {
                var finished = _warnings.FindIndex(w => w.Transient && !w.Ongoing);
                _warnings.RemoveAt(finished >= 0 ? finished : _warnings.FindIndex(w => !w.Ongoing));
            }
            _warnings.Add(warning);
            return warning;
        }

        private static HealthWarning Ended(HealthWarning hang, DateTimeOffset at)
        {
            var until = at < hang.At ? hang.At : at;
            return hang with
            {
                Until = until,
                Message = string.Create(CultureInfo.InvariantCulture, $"SolidWorks' main window did not respond for {Seconds(until - hang.At)} s (from when the watchdog saw it; a long rebuild does this too)."),
            };
        }

        private static string Exception(AppEvent report) =>
            (report.ExceptionCode, report.Module) switch
            {
                ({ } code, { } module) => $": exception {code} in {module}",
                ({ } code, null) => $": exception {code}",
                (null, { } module) => $": in {module}",
                _ => "",
            };
    }
}
