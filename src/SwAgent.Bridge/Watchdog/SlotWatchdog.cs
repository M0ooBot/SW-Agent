using System.Globalization;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Win32.Windows;

namespace SwAgent.Bridge.Watchdog;

/// <summary>The SolidWorks a slot's watchdog watches, and how often.</summary>
/// <param name="Pid">Its process id.</param>
/// <param name="Start">Its start time (a reused id is another process).</param>
/// <param name="Fast">A job runs or recovery holds: every 500 ms, else every 2 s (SPEC/02 §5.2).</param>
internal sealed record WatchTarget(int Pid, DateTimeOffset Start, bool Fast);

/// <summary>A SolidWorks dialog the watchdog sees (SPEC/02 §5.2).</summary>
/// <param name="Hwnd">Its window.</param>
/// <param name="Title">Its caption (its window class when it has none), read at once.</param>
/// <param name="Text">Its text, cut at 500 characters; null while the dialog reader works on it.</param>
/// <param name="Since">When the watchdog first saw it.</param>
internal sealed record SeenDialog(nint Hwnd, string Title, string? Text, DateTimeOffset Since);

/// <summary>What a slot's watchdog last saw (SPEC/02 §5.2), for §5.1's table, §5.3's deadlines and the tray.</summary>
/// <param name="Dialog">The dialog SolidWorks shows (A§5.4's rule), or null.</param>
/// <param name="Hung">The main frame is not answering (<c>IsHungAppWindow</c>).</param>
/// <param name="AsOf">When it looked.</param>
/// <param name="Pid">The SolidWorks it looked at, or null when there was none to watch.</param>
/// <param name="Start">That process's start time (a reused PID is another process), or null when there was none.</param>
/// <param name="Starting">
/// The SolidWorks is starting, nothing is attached to it yet (SPEC/11 §14): the dialog holds its start, and is reported as
/// <c>waiting_on_dialog</c>, never as a held call; the hung state is not read.
/// </param>
/// <param name="Answering">
/// With <paramref name="Starting"/>: the dialog acknowledger has not decided to leave it alone yet (it is reading it,
/// pressing it, or trying again), so it is not reported as waiting on the user yet (SPEC/11 §14).
/// </param>
internal sealed record WatchdogReport(SeenDialog? Dialog, bool Hung, DateTimeOffset AsOf, int? Pid = null, DateTimeOffset? Start = null, bool Starting = false,
    bool Answering = false)
{
    /// <summary>Nothing seen.</summary>
    /// <param name="at">When.</param>
    /// <returns>The report.</returns>
    public static WatchdogReport None(DateTimeOffset at) => new(null, false, at);

    /// <summary>Whether it says the same as another (the time aside).</summary>
    /// <param name="other">The other report.</param>
    /// <returns>True when the dialog, the hung state and the process are the same.</returns>
    public bool SameAs(WatchdogReport other) =>
        other is not null && Dialog == other.Dialog && Hung == other.Hung && Pid == other.Pid && Start == other.Start && Starting == other.Starting
        && Answering == other.Answering;
}

/// <summary>The starting SolidWorks processes a slot's watchdog looks at while nothing is attached (SPEC/11 §14).</summary>
/// <param name="Reported">Those whose startup dialog is the slot's state (<c>waiting_on_dialog</c>): the pinned one alone while a pin is set.</param>
/// <param name="Beside">Others the slot could see: a startup dialog of theirs is answered when it is a known message, never reported.</param>
internal sealed record StartingTargets(IReadOnlyList<InstanceRef> Reported, IReadOnlyList<InstanceRef> Beside)
{
    /// <summary>None.</summary>
    public static StartingTargets None { get; } = new([], []);
}

/// <summary>
/// One slot's watchdog (SPEC/02 §5.2, DESIGN.md §7.3): a dedicated thread, Win32 only, never a COM call to SolidWorks
/// and never a message to its windows. It watches the process the slot's worker reports attached, or the one recovery
/// waits for (<see cref="WatchTarget"/>), every 500 ms while a job runs or recovery holds and every 2 s otherwise: a
/// dialog by A§5.4's rule (<see cref="DialogRule"/>, the one copy the worker's replay hold uses too), with its title read
/// at once and its text asked of the <see cref="DialogReader"/>, which never makes it wait; and a hung main frame. It
/// publishes what it saw (<see cref="Changed"/>) when that changes. While nothing is attached, it watches the SolidWorks
/// processes that are starting (SPEC/11 §14) every 500 ms: each one's startup dialog
/// (<see cref="DialogRule.FindStartupDialog"/>: one owned by the splash, or a top-level box), reported with
/// <see cref="WatchdogReport.Starting"/>, and <see cref="WatchdogReport.Answering"/> until the acknowledger has decided to
/// leave it alone. It never activates, focuses or answers anything itself; it hands the dialogs it sees to the
/// <see cref="DialogAcknowledger"/>, which answers only the known informational ones (<see cref="KnownDialogs"/>), and
/// raises what that did (<see cref="Acknowledged"/>). A startup dialog of a SolidWorks the slot does not report (one
/// starting beside the attached or the pinned one) is handed over only once the dialog reader has its text and it
/// matches a known message.
/// </summary>
internal sealed class SlotWatchdog : IDisposable
{
    /// <summary>The interval while a job runs or recovery holds.</summary>
    public static readonly TimeSpan FastInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>The interval otherwise.</summary>
    public static readonly TimeSpan SlowInterval = TimeSpan.FromSeconds(2);

    private readonly SlotId _slot;
    private readonly Func<WatchTarget?> _target;
    private readonly IWindowSource _windows;
    private readonly DialogReader? _reader;
    private readonly TimeProvider _time;
    private readonly IBridgeLog _log;
    private readonly Func<StartingTargets> _starting;
    private readonly DialogAcknowledger? _acknowledger;
    private readonly Func<int, DateTimeOffset, bool> _owned;
    private readonly HashSet<nint> _asked = []; // dialogs handed to the acknowledger, guarded by _gate
    private HashSet<nint> _besides = []; // startup dialogs of other processes handed to it while one is attached (the watchdog's thread)
    private readonly AutoResetEvent _wake = new(false);
    private readonly Lock _gate = new();
    private Thread? _thread;
    private volatile bool _stopping;
    private WatchdogReport _report;
    private WatchTarget? _lastTarget;
    private bool _lastStarting;
    private string? _lastFailure;

    /// <summary>A watchdog; <see cref="Start"/> starts its thread (tests call <see cref="Poll"/> instead).</summary>
    /// <param name="slot">The slot, for the log.</param>
    /// <param name="target">What to watch now (asked before each look).</param>
    /// <param name="windows">The desktop, read through Win32.</param>
    /// <param name="reader">The dialog reader, or null to report dialogs without their text.</param>
    /// <param name="time">The clock.</param>
    /// <param name="log">The bridge log.</param>
    /// <param name="starting">The SolidWorks processes starting that the slot reports or only answers known messages of; none when null.</param>
    /// <param name="acknowledger">What answers known informational dialogs, or null to answer none.</param>
    /// <param name="owned">Whether SW-Agent started a SolidWorks process (PID and start time): an owned-only entry applies to it.</param>
    public SlotWatchdog(SlotId slot, Func<WatchTarget?> target, IWindowSource windows, DialogReader? reader, TimeProvider time, IBridgeLog log,
        Func<StartingTargets>? starting = null, DialogAcknowledger? acknowledger = null, Func<int, DateTimeOffset, bool>? owned = null)
    {
        _starting = starting ?? (() => StartingTargets.None);
        _acknowledger = acknowledger;
        _owned = owned ?? ((_, _) => false);
        if (_acknowledger is not null)
            _acknowledger.Done += OnAcknowledged;
        _slot = slot;
        _target = target ?? throw new ArgumentNullException(nameof(target));
        _windows = windows ?? throw new ArgumentNullException(nameof(windows));
        _reader = reader;
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _report = WatchdogReport.None(time.GetUtcNow());
        if (_reader is not null)
            _reader.TextRead += OnTextRead;
    }

    /// <summary>Raised, on the watchdog's thread, when what it sees changes (a dialog, its text, the hung state).</summary>
    public event Action<WatchdogReport>? Changed;

    /// <summary>Raised, on the acknowledger's thread, with what the acknowledger did with a dialog this watchdog handed it.</summary>
    public event Action<DialogAcknowledgement>? Acknowledged;

    /// <summary>What it saw last.</summary>
    public WatchdogReport Report
    {
        get
        {
            lock (_gate)
                return _report;
        }
    }

    /// <summary>Starts the watchdog's thread.</summary>
    public void Start()
    {
        if (_thread is not null)
            throw new InvalidOperationException("The watchdog is already started.");
        _thread = new Thread(Run) { IsBackground = true, Name = $"SW-Agent watchdog ({_slot})" };
        _thread.Start();
    }

    /// <summary>Looks again now (the target changed, a job started, a dialog's text was read).</summary>
    public void Wake()
    {
        if (!_stopping)
            _wake.Set();
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _stopping = true;
        if (_reader is not null)
            _reader.TextRead -= OnTextRead;
        if (_acknowledger is not null)
            _acknowledger.Done -= OnAcknowledged;
        _wake.Set();
        if (_thread is null || _thread.Join(TimeSpan.FromSeconds(2)))
            _wake.Dispose();
    }

    /// <summary>One look: the dialog and the hung state of the watched SolidWorks; raises <see cref="Changed"/> when they changed.</summary>
    /// <returns>What it saw.</returns>
    internal WatchdogReport Poll()
    {
        var now = _time.GetUtcNow();
        var target = _target();
        WatchdogReport previous;
        lock (_gate)
        {
            previous = _report;
            _lastTarget = target;
        }
        var watched = target is not null && _windows.IsRunning(target.Pid, target.Start);
        var starting = _starting();
        lock (_gate)
            _lastStarting = !watched && starting.Reported.Count > 0; // every 500 ms while a start is watched for; beside an attached one, at its pace
        var next = watched ? Look(target!, previous, now) : LookStarting(starting.Reported, previous, now) ?? WatchdogReport.None(now);
        if (previous.Dialog is { } gone && gone.Hwnd != next.Dialog?.Hwnd)
        {
            _reader?.Forget(gone.Hwnd);
            _acknowledger?.Forget(gone.Hwnd);
            lock (_gate)
                _asked.Remove(gone.Hwnd);
        }
        if (_acknowledger is not null && next is { Dialog: { } shown, Pid: { } pid, Start: { } start })
        {
            var state = Ask(shown, pid, start, next.Starting);
            if (next.Starting)
                next = next with { Answering = state is AcknowledgeState.Pending or AcknowledgeState.Pressed };
        }
        if (_acknowledger is not null)
            AskBesides([.. starting.Beside.Concat(watched ? starting.Reported : []).Where(s => s.Pid != next.Pid)], now);
        bool changed;
        lock (_gate)
        {
            changed = !next.SameAs(_report);
            _report = next;
        }
        if (!changed)
            return next;
        LogChange(previous, next);
        try
        {
            Changed?.Invoke(next);
        }
#pragma warning disable CA1031 // A listener must not stop the watchdog.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _log.Event("watchdog.listenerFailed", $"{_slot}: {ex.GetType().Name}: {ex.Message}");
        }
        return next;
    }

    private WatchdogReport Look(WatchTarget target, WatchdogReport previous, DateTimeOffset now)
    {
        var windows = _windows.TopLevel();
        SeenDialog? dialog = null;
        var found = DialogRule.FindHold(windows, target.Pid);
        if (found is { } hold)
        {
            var same = previous.Pid == target.Pid && previous.Dialog is { } seen && seen.Hwnd == hold.Hwnd;
            var caption = _windows.Caption(hold.Hwnd);
            var title = caption.Length > 0 ? caption : hold.ClassName;
            dialog = new SeenDialog(hold.Hwnd, title, _reader?.TextFor(hold.Hwnd), same ? previous.Dialog!.Since : now);
        }
        var frame = MainFrame(windows, target.Pid, found);
        var hung = frame != 0 && _windows.IsHung(frame);
        return new WatchdogReport(dialog, hung, now, target.Pid, target.Start);
    }

    private AcknowledgeState Ask(SeenDialog dialog, int pid, DateTimeOffset start, bool starting)
    {
        lock (_gate)
            _asked.Add(dialog.Hwnd);
        return _acknowledger!.Consider(dialog, pid, start, _owned(pid, start), starting);
    }

    // SPEC/11 §14: a SolidWorks starting beside the attached or the pinned one may show a startup dialog too; it is handed
    // over only once its text matches a known message (it is never reported: the slot's state is the other one's).
    private void AskBesides(List<InstanceRef> starting, DateTimeOffset now)
    {
        var seen = new HashSet<nint>();
        if (starting.Count > 0)
        {
            var windows = _windows.TopLevel();
            foreach (var instance in starting)
            {
                if (!_windows.IsRunning(instance.Pid, instance.Start) || DialogRule.FindStartupDialog(windows, instance.Pid, _windows.Caption) is not { } box)
                    continue;
                var caption = _windows.Caption(box.Hwnd);
                seen.Add(box.Hwnd);
                Ask(new SeenDialog(box.Hwnd, caption.Length > 0 ? caption : box.ClassName, _reader?.TextFor(box.Hwnd), now), instance.Pid, instance.Start, starting: false);
            }
        }
        foreach (var gone in _besides.Where(h => !seen.Contains(h)))
        {
            _reader?.Forget(gone);
            _acknowledger!.Forget(gone);
            lock (_gate)
                _asked.Remove(gone);
        }
        _besides = seen;
    }

    // SPEC/11 §14: the first starting SolidWorks that shows a startup dialog; null when none does.
    private WatchdogReport? LookStarting(IReadOnlyList<InstanceRef> starting, WatchdogReport previous, DateTimeOffset now)
    {
        if (starting.Count == 0)
            return null;
        var windows = _windows.TopLevel();
        foreach (var instance in starting)
        {
            if (!_windows.IsRunning(instance.Pid, instance.Start) || DialogRule.FindStartupDialog(windows, instance.Pid, _windows.Caption) is not { } box)
                continue;
            var same = previous.Pid == instance.Pid && previous.Dialog is { } seen && seen.Hwnd == box.Hwnd;
            var caption = _windows.Caption(box.Hwnd);
            var dialog = new SeenDialog(box.Hwnd, caption.Length > 0 ? caption : box.ClassName, _reader?.TextFor(box.Hwnd), same ? previous.Dialog!.Since : now);
            return new WatchdogReport(dialog, false, now, instance.Pid, instance.Start, Starting: true);
        }
        return null;
    }

    /// <summary>
    /// The SolidWorks main frame, for the hung test (SPEC/02 §5.2). While a dialog is up, the root of its owner chain
    /// when that is a shown, unowned window of the process (the frame the box is modal to; a minimized frame is its own).
    /// Otherwise the shown, unowned window of the process that owns the most windows, the first in Z order on a tie: the
    /// frame owns its panes, tooltips and input-method helpers, while SolidWorks' other unowned windows (the right-click
    /// menu, a topmost tool window of an <c>Afx:</c> class; its shadow) own none, and its window class is a generic MFC
    /// one that names nothing. 0 when the process shows no window.
    /// </summary>
    /// <param name="windows">Every top-level window, in Z order.</param>
    /// <param name="pid">The SolidWorks process.</param>
    /// <param name="dialog">The dialog the rule found, or null.</param>
    /// <returns>The frame's handle, or 0.</returns>
    internal static nint MainFrame(IReadOnlyList<TopWindow> windows, int pid, TopWindow? dialog)
    {
        ArgumentNullException.ThrowIfNull(windows);
        bool IsFrame(TopWindow w) => w.Pid == pid && w.Owner == 0 && w.Visible;
        if (dialog is { } box && windows.FirstOrDefault(w => w.Hwnd == box.RootOwner) is { Hwnd: not 0 } root && IsFrame(root))
            return root.Hwnd;
        var best = (Hwnd: (nint)0, Owns: -1);
        foreach (var candidate in windows.Where(IsFrame))
        {
            var owns = windows.Count(w => w.Hwnd != candidate.Hwnd && (w.Owner == candidate.Hwnd || w.RootOwner == candidate.Hwnd));
            if (owns > best.Owns)
                best = (candidate.Hwnd, owns);
        }
        return best.Hwnd;
    }

    private void LogChange(WatchdogReport previous, WatchdogReport next)
    {
        if (next.Dialog is { } dialog && previous.Dialog?.Hwnd != dialog.Hwnd)
            _log.Event(next.Starting ? "watchdog.startupDialog" : "watchdog.dialog", string.Create(CultureInfo.InvariantCulture,
                $"{_slot}: SolidWorks PID {next.Pid} shows “{dialog.Title}” (0x{dialog.Hwnd:X}){(next.Starting ? " while it starts" : "")}"));
        else if (next.Dialog is { Text: { } text } && previous.Dialog?.Text is null)
            _log.Event("watchdog.dialogText", $"{_slot}: “{next.Dialog.Title}”: {text}");
        if (previous.Dialog is { } closed && next.Dialog?.Hwnd != closed.Hwnd)
            _log.Event("watchdog.dialogClosed", $"{_slot}: “{closed.Title}” is gone");
        if (next.Hung != previous.Hung && (next.Hung || previous.Pid == next.Pid))
            _log.Event(next.Hung ? "watchdog.hung" : "watchdog.responding", string.Create(CultureInfo.InvariantCulture, $"{_slot}: SolidWorks PID {next.Pid ?? previous.Pid}"));
    }

    private void OnAcknowledged(DialogAcknowledgement done)
    {
        lock (_gate)
        {
            if (!_asked.Contains(done.Hwnd))
                return; // another slot's dialog
        }
        try
        {
            Acknowledged?.Invoke(done);
        }
#pragma warning disable CA1031 // A listener must not stop the acknowledger.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _log.Event("watchdog.listenerFailed", $"{_slot}: {ex.GetType().Name}: {ex.Message}");
        }
        Wake(); // a pressed dialog has closed: report it gone now
    }

    private void OnTextRead(nint hwnd)
    {
        lock (_gate)
        {
            if (_report.Dialog?.Hwnd != hwnd)
                return;
        }
        Wake();
    }

    private void Run()
    {
        while (!_stopping)
        {
            try
            {
                Poll();
                _lastFailure = null;
            }
#pragma warning disable CA1031 // The watchdog outlives any one look that fails; it is logged once per kind.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                var failure = $"{ex.GetType().Name}: {ex.Message}";
                if (failure != _lastFailure)
                    _log.Event("watchdog.failed", $"{_slot}: {failure}");
                _lastFailure = failure;
            }
            WatchTarget? target;
            bool starting;
            lock (_gate)
            {
                target = _lastTarget;
                starting = _lastStarting;
            }
            try
            {
                _wake.WaitOne(target?.Fast == true || starting ? FastInterval : SlowInterval);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
        }
    }
}

/// <summary>The running job's last heartbeat, as the bridge received it (SPEC/02 §4.2).</summary>
/// <param name="JobId">The job.</param>
/// <param name="Received">The bridge's timestamp when it arrived.</param>
/// <param name="InComCallSince">Since when the job's STA is in one outgoing COM call, by the worker's clock; null when not in one.</param>
/// <param name="CallAge">How old that call was when the heartbeat arrived; null when not in one.</param>
internal sealed record Heartbeat(Core.Jobs.JobId JobId, long Received, DateTimeOffset? InComCallSince, TimeSpan? CallAge)
{
    /// <summary>
    /// The heartbeat that has just arrived. A call's age is read from the two wall clocks when the call is first reported,
    /// then counted by timestamps: Windows setting its clock back would otherwise make a held call look new, and let the
    /// worker be killed with its dialog up.
    /// </summary>
    public static Heartbeat Next(Heartbeat? previous, Core.Jobs.JobId job, DateTimeOffset? inComCallSince, TimeProvider time)
    {
        var received = time.GetTimestamp();
        TimeSpan? age = inComCallSince is not { } since ? null
            : previous is { CallAge: { } before } && previous.JobId == job && previous.InComCallSince == since
                ? before + time.GetElapsedTime(previous.Received, received)
                : time.GetUtcNow() - since;
        return new(job, received, inComCallSince, age);
    }
}

/// <summary>Whether a dialog of the slot's SolidWorks is up, and whether it holds the running job's call (SPEC/02 §5.3).</summary>
/// <param name="Dialog">The dialog the watchdog sees, or null.</param>
/// <param name="Held">The running job's call is held by it.</param>
internal sealed record HoldState(SeenDialog? Dialog, bool Held)
{
    /// <summary>No dialog.</summary>
    public static HoldState None { get; } = new(null, false);

    /// <summary>A dialog is up.</summary>
    public bool DialogSeen => Dialog is not null;
}

/// <summary>
/// SPEC/02 §5.3's rule: a job's call is <b>held</b> when the watchdog sees a dialog of that SolidWorks (the caller's part:
/// it asks only then), and the job's last heartbeat arrived within the last 3 s and carries <c>inComCallSince</c> at
/// least 2 s old. Spike 1 showed the
/// signal: <c>MessagePending</c> is called only inside an outgoing call. Its limit stands (DESIGN.md §7.3): a call merely
/// long while a dialog is up counts as held.
/// </summary>
internal static class HoldRule
{
    /// <summary>How fresh the last heartbeat must be.</summary>
    public static readonly TimeSpan HeartbeatFresh = TimeSpan.FromSeconds(3);

    /// <summary>How long the job must have been in one COM call.</summary>
    public static readonly TimeSpan InCallFor = TimeSpan.FromSeconds(2);

    /// <summary>Whether the job's call is held, a dialog of its SolidWorks being up.</summary>
    /// <param name="job">The running job.</param>
    /// <param name="heartbeat">Its last heartbeat, or null.</param>
    /// <param name="sinceBeat">The time since that heartbeat arrived, by timestamps.</param>
    /// <returns>True when held.</returns>
    public static bool IsHeld(Core.Jobs.JobId job, Heartbeat? heartbeat, TimeSpan sinceBeat) =>
        heartbeat is { CallAge: { } age } beat
        && beat.JobId == job
        && sinceBeat <= HeartbeatFresh
        && age + sinceBeat >= InCallFor;
}