using System.Globalization;
using SwAgent.Core.Ipc;

namespace SwAgent.Bridge.Watchdog;

/// <summary>What the health history says about the attached SolidWorks (issue #12), worst first.</summary>
internal enum HealthState
{
    /// <summary>Nothing seen.</summary>
    Ok,

    /// <summary>Only hangs: SolidWorks stopped responding for a while (a long rebuild does this too).</summary>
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
/// The bounded, retained health history of the slot's SolidWorks (issue #12). The watchdog only ever publishes what it
/// sees now; this keeps what mattered after it is gone: a dialog that matches <see cref="UnusableDialogs"/>, each hang
/// window (start, end, duration), each internal fault of a worker job's call (<c>sw_faulted</c>) and each crash or hang
/// report Windows logged. Hangs make the state <see cref="HealthState.Warning"/> only while recent (<see cref="RecentHangs"/>). Every entry carries its time and the SolidWorks PID. It belongs to one SolidWorks process (its
/// PID and start time): another one attached clears it. At most <see cref="Capacity"/> entries are kept; past that the
/// oldest finished hang goes first, then the oldest entry. Not thread-safe: the supervisor uses it under its lock.
/// </summary>
internal sealed class HealthHistory
{
    /// <summary>The most entries kept.</summary>
    public const int Capacity = 20;

    /// <summary>
    /// A recorded dialog's window seen again within this long after it went is the same dialog (one missed watchdog poll,
    /// or the hold moving to a child box, restarts its <see cref="SeenDialog.Since"/>); later, a reused handle is a new one.
    /// </summary>
    public static readonly TimeSpan DialogGap = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long a finished hang counts toward <see cref="HealthState.Warning"/>: long rebuilds trip the hung-window test
    /// routinely, so an old one stays in the list as history but no longer colours the state.
    /// </summary>
    public static readonly TimeSpan RecentHangs = TimeSpan.FromMinutes(15);

    private readonly List<HealthWarning> _warnings = [];
    private readonly Dictionary<nint, DateTimeOffset> _dialogs = []; // recorded dialogs' windows: when last seen up (or when they went)
    private nint? _shownDialog; // the recorded dialog the last report showed
    private readonly HashSet<long> _events = [];
    private InstanceRef? _instance;

    /// <summary>The SolidWorks process the history is about, or null.</summary>
    public InstanceRef? Instance => _instance;

    /// <summary>Follows the attached SolidWorks: another process (PID or start time) clears the history.</summary>
    /// <param name="instance">The SolidWorks attached now.</param>
    /// <returns>True when the history was about another process and had entries.</returns>
    public bool Attach(InstanceRef instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        if (instance == _instance)
            return false;
        var cleared = _warnings.Count > 0;
        _instance = instance;
        _warnings.Clear();
        _dialogs.Clear();
        _shownDialog = null;
        _events.Clear();
        return cleared;
    }

    /// <summary>
    /// Takes a watchdog report: opens a hang window when the frame stops answering and closes it when it answers again
    /// or the watchdog stops watching that process; records a dialog that matches <see cref="UnusableDialogs"/> once, as
    /// soon as its title or text matches.
    /// </summary>
    /// <param name="report">What the watchdog saw.</param>
    /// <returns>The entries recorded (a closed hang window included); empty when nothing changed.</returns>
    public IReadOnlyList<HealthWarning> Observe(WatchdogReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var changed = new List<HealthWarning>();
        var ours = _instance is { } instance && report.Pid == instance.Pid;
        var open = _warnings.FindIndex(w => w.Ongoing);
        if (open >= 0 && (!ours || !report.Hung))
        {
            var hang = _warnings[open];
            var until = report.AsOf < hang.At ? hang.At : report.AsOf;
            _warnings[open] = hang with
            {
                Until = until,
                Message = string.Create(CultureInfo.InvariantCulture, $"SolidWorks' main window did not respond for {Seconds(until - hang.At)} s (from when the watchdog saw it; a long rebuild does this too)."),
            };
            changed.Add(_warnings[open]);
        }
        if (!ours)
            return changed;
        if (report.Hung && open < 0)
        {
            changed.Add(Add(new HealthWarning(HealthKind.Hang, report.AsOf, report.Pid!.Value,
                "SolidWorks' main window is not responding (a long rebuild does this too).")));
        }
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
            changed.Add(Add(new HealthWarning(HealthKind.Dialog, dialog.Since, report.Pid!.Value,
                $"SolidWorks showed “{dialog.Title}”: {pattern.Meaning}.")
            {
                Title = dialog.Title,
                Text = dialog.Text,
                Pattern = pattern.Id,
                Hwnd = dialog.Hwnd,
            }));
        }
        return changed;
    }

    /// <summary>
    /// Records a worker job's call that SolidWorks failed inside (<c>sw_faulted</c>, or the job's server-fault finding):
    /// sticky until another SolidWorks is attached.
    /// </summary>
    /// <param name="instance">The SolidWorks the job ran in.</param>
    /// <param name="at">When the result arrived.</param>
    /// <param name="job">The job, as the agent knows it.</param>
    /// <returns>The entry; null when the history is about another SolidWorks (the job's is no longer the attached one).</returns>
    public HealthWarning? RecordFault(InstanceRef instance, DateTimeOffset at, string job)
    {
        ArgumentNullException.ThrowIfNull(instance);
        if (_instance is null)
            Attach(instance);
        else if (instance != _instance)
            return null;
        return Add(new HealthWarning(HealthKind.Fault, at, instance.Pid,
            $"SolidWorks failed inside a call of SW-Agent job {job} (RPC_E_SERVERFAULT, 0x80010105): it may have crashed internally and keeps running damaged."));
    }

    /// <summary>Records a crash or hang report Windows logged for the SolidWorks the history is about, once per log record.</summary>
    /// <param name="report">The report.</param>
    /// <returns>The entry, or null when the report is about another process or already recorded.</returns>
    public HealthWarning? RecordAppEvent(AppEvent report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (_instance is not { } instance || !report.Of(instance.Pid, instance.Start) || !_events.Add(report.RecordId))
            return null;
        return report.EventId == AppEvent.ApplicationError
            ? Add(new HealthWarning(HealthKind.Crash, report.At, report.Pid,
                $"Windows logged a SolidWorks crash (Application Error, event 1000{Exception(report)}); SolidWorks kept running but may be damaged."))
            : Add(new HealthWarning(HealthKind.HangReport, report.At, report.Pid,
                "Windows logged SolidWorks as hung (Application Hang, event 1002)."));
    }

    /// <summary>The history as it is now.</summary>
    /// <param name="now">The time (an ongoing hang's duration runs to it).</param>
    /// <returns>The report.</returns>
    public HealthReport Report(DateTimeOffset now)
    {
        var state = _warnings.Any(w => w.CallsForRestart) ? HealthState.RestartRecommended
            : _warnings.Any(w => IsRecentHang(w, now)) ? HealthState.Warning
            : HealthState.Ok;
        return new HealthReport(state, _instance, [.. _warnings], now);
    }

    /// <summary>Whether an entry is a hang (a window or a report) that is ongoing or ended within <see cref="RecentHangs"/>.</summary>
    /// <param name="warning">The entry.</param>
    /// <param name="now">The time.</param>
    /// <returns>True when it is.</returns>
    public static bool IsRecentHang(HealthWarning warning, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(warning);
        return warning.Kind is HealthKind.Hang or HealthKind.HangReport && (warning.Ongoing || now - (warning.Until ?? warning.At) <= RecentHangs);
    }

    /// <summary>Whole seconds, at least 1.</summary>
    /// <param name="duration">The duration.</param>
    /// <returns>The seconds.</returns>
    public static long Seconds(TimeSpan duration) => Math.Max(1, (long)Math.Round(duration.TotalSeconds, MidpointRounding.AwayFromZero));

    private HealthWarning Add(HealthWarning warning)
    {
        // Make room first, so the entry just recorded is never the one dropped.
        while (_warnings.Count >= Capacity)
        {
            var finishedHang = _warnings.FindIndex(w => w.Kind is HealthKind.Hang or HealthKind.HangReport && !w.Ongoing);
            _warnings.RemoveAt(finishedHang >= 0 ? finishedHang : _warnings.FindIndex(w => !w.Ongoing));
        }
        _warnings.Add(warning);
        return warning;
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
