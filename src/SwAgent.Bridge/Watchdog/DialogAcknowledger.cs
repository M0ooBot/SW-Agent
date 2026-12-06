using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using SwAgent.Win32.Windows;

namespace SwAgent.Bridge.Watchdog;

/// <summary>What the <see cref="DialogAcknowledger"/> did with a dialog it was asked about (SPEC/11 §14).</summary>
/// <param name="Hwnd">The dialog.</param>
/// <param name="Pid">The SolidWorks process it belongs to.</param>
/// <param name="Start">That process's start time.</param>
/// <param name="Title">Its caption, as read when it was decided.</param>
/// <param name="Text">Its text, as read when it was decided; null when it could not be read.</param>
/// <param name="Entry">The known dialog it matched, or null.</param>
/// <param name="Pressed">The button pressed; null when it was left alone.</param>
/// <param name="Reason">Why it was pressed or left alone.</param>
/// <param name="Starting">The SolidWorks was starting (nothing attached to it yet).</param>
/// <param name="At">When it was decided.</param>
internal sealed record DialogAcknowledgement(nint Hwnd, int Pid, DateTimeOffset Start, string Title, string? Text, KnownDialog? Entry,
    string? Pressed, string Reason, bool Starting, DateTimeOffset At)
{
    /// <summary>Whether a button was pressed and the dialog closed.</summary>
    public bool Acknowledged => Pressed is not null;
}

/// <summary>Where the acknowledger is with a dialog.</summary>
internal enum AcknowledgeState
{
    /// <summary>Never asked about (or forgotten).</summary>
    None,

    /// <summary>Queued, being read and decided, or waiting for a retry: the watchdog does not report it as waiting on the user yet.</summary>
    Pending,

    /// <summary>Pressed: it is closing.</summary>
    Pressed,

    /// <summary>Left alone for good: the user is the one to answer it.</summary>
    LeftAlone,
}

/// <summary>
/// Answers the known informational dialogs of the SolidWorks processes the bridge watches (SPEC/11 §14, DESIGN.md §7.3) on
/// one dedicated MTA thread of its own, so a SolidWorks that does not answer UI Automation stalls only this, never the
/// watchdog's detection or the dialog reader. The watchdog asks with <see cref="Consider"/>, which never waits: a dialog
/// whose caption and text match <see cref="KnownDialogs"/> (or, while its SolidWorks starts, any dialog, whose text the
/// dialog reader may not have yet) is queued once. The thread then checks that the window still belongs to that SolidWorks
/// process, reads its controls through UI Automation (<see cref="IDialogInspector"/>) and decides with
/// <see cref="KnownDialogs.Decide(DialogControls, bool)"/>. Right before it presses, it checks the process again and reads
/// the dialog again: a dialog that changed (a task dialog can show another page under the same window) is decided afresh.
/// It then presses and waits for the dialog to close. A press that is not delivered, or a dialog still open after it, is
/// tried again a second later, at most <see cref="MaxAttempts"/> times. A read that is incomplete (no text yet, no enabled
/// button yet, or a failed read: a box being built) is tried again for <see cref="IncompleteGrace"/> from when the dialog
/// was first asked about; only a complete read that does not qualify leaves the dialog alone for good. Each final outcome
/// is logged with how long its look took, and raised (<see cref="Done"/>). A study slot's acknowledger moves its thread to
/// that slot's private desktop first.
/// </summary>
internal sealed class DialogAcknowledger : IDisposable
{
    /// <summary>How many times one dialog is pressed before it is left alone.</summary>
    public const int MaxAttempts = 3;

    /// <summary>How soon a press that did not close the dialog, or an incomplete read, is tried again.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(1);

    /// <summary>How long an incomplete read is tried again before the dialog is left alone.</summary>
    public static readonly TimeSpan IncompleteGrace = TimeSpan.FromSeconds(5);

    private readonly Lock _gate = new();
    private readonly Dictionary<nint, Entry> _entries = [];
    private readonly BlockingCollection<Request> _queue = new();
    private readonly IDialogInspector _inspector;
    private readonly TimeProvider _time;
    private readonly IBridgeLog _log;
    private readonly PrivateDesktop? _desktop;
    private readonly TimeSpan _closeWait;
    private readonly Thread _thread;
    private bool _disposed; // guarded by _gate

    /// <summary>Starts the acknowledger thread.</summary>
    /// <param name="inspector">What reads and presses a dialog's controls.</param>
    /// <param name="time">The clock.</param>
    /// <param name="log">The bridge log.</param>
    /// <param name="desktop">The private desktop the dialogs are on (the study slot's), or null for the user's.</param>
    /// <param name="closeWait">How long a pressed dialog has to close; 3 s when null.</param>
    public DialogAcknowledger(IDialogInspector inspector, TimeProvider time, IBridgeLog log, PrivateDesktop? desktop = null, TimeSpan? closeWait = null)
    {
        _inspector = inspector ?? throw new ArgumentNullException(nameof(inspector));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _desktop = desktop;
        _closeWait = closeWait ?? TimeSpan.FromSeconds(3);
        _thread = new Thread(Run) { IsBackground = true, Name = "SW-Agent dialog acknowledger" };
        _thread.SetApartmentState(ApartmentState.MTA); // UI Automation's client side, never an STA
        _thread.Start();
    }

    /// <summary>Raised on the acknowledger thread with each final outcome: a dialog pressed and closed, or left alone.</summary>
    public event Action<DialogAcknowledgement>? Done;

    /// <summary>
    /// Asks about a dialog of a watched SolidWorks; never waits. A dialog seen for the first time is queued when its caption
    /// and text match a known entry, or always while its SolidWorks starts; one already handled is not queued again, except
    /// for a retry that is due. Nothing is queued once the acknowledger is disposed.
    /// </summary>
    /// <param name="dialog">The dialog as the watchdog sees it.</param>
    /// <param name="pid">The SolidWorks process it belongs to.</param>
    /// <param name="start">That process's start time.</param>
    /// <param name="owned">SW-Agent started that SolidWorks (study slot, test instance).</param>
    /// <param name="starting">That SolidWorks is starting and the dialog holds the slot's attach (nothing attached to it yet).</param>
    /// <returns>Where it is with the dialog now (<see cref="StateOf"/>).</returns>
    public AcknowledgeState Consider(SeenDialog dialog, int pid, DateTimeOffset start, bool owned, bool starting)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            if (_disposed)
                return AcknowledgeState.None;
            if (_entries.TryGetValue(dialog.Hwnd, out var entry))
            {
                if (entry.State != State.Retry || now < entry.RetryAt)
                    return Public(entry.State);
            }
            else
            {
                if (!starting && KnownDialogs.MatchText(dialog.Title, dialog.Text) is null)
                    return AcknowledgeState.None;
                entry = new Entry { FirstAsked = now };
                _entries[dialog.Hwnd] = entry;
            }
            try
            {
                _queue.Add(new Request(dialog.Hwnd, pid, start, owned, starting, entry));
            }
            catch (InvalidOperationException)
            {
                _entries.Remove(dialog.Hwnd); // disposed meanwhile
                return AcknowledgeState.None;
            }
            entry.State = State.Queued;
            return AcknowledgeState.Pending;
        }
    }

    /// <summary>Where it is with a dialog.</summary>
    /// <param name="hwnd">The dialog.</param>
    /// <returns>The state.</returns>
    public AcknowledgeState StateOf(nint hwnd)
    {
        lock (_gate)
            return _entries.TryGetValue(hwnd, out var entry) ? Public(entry.State) : AcknowledgeState.None;
    }

    /// <summary>Whether a dialog is queued, being decided, waiting for a retry, or was pressed (it is closing).</summary>
    /// <param name="hwnd">The dialog.</param>
    /// <returns>True when it is; false for a dialog left alone or never asked about.</returns>
    public bool IsHandling(nint hwnd) => StateOf(hwnd) is AcknowledgeState.Pending or AcknowledgeState.Pressed;

    /// <summary>The watchdog no longer sees the dialog: its handle is forgotten (it may be reused by another window).</summary>
    /// <param name="hwnd">The dialog.</param>
    public void Forget(nint hwnd)
    {
        lock (_gate)
            _entries.Remove(hwnd);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _queue.CompleteAdding();
        }
        // A UI Automation call stuck in a SolidWorks that does not answer keeps the thread; it is a background thread.
        if (_thread.Join(TimeSpan.FromSeconds(2)))
            _queue.Dispose();
    }

    private static AcknowledgeState Public(State state) => state switch
    {
        State.Pressed => AcknowledgeState.Pressed,
        State.Declined => AcknowledgeState.LeftAlone,
        _ => AcknowledgeState.Pending,
    };

    private void Run()
    {
        string? unusable = null;
        if (_desktop is not null)
        {
            try
            {
                _desktop.AttachCurrentThread();
            }
#pragma warning disable CA1031 // Every dialog is then left alone, with the reason.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                unusable = $"the private desktop could not be reached ({ex.Message})";
                _log.Event("dialog.acknowledgerFailed", unusable);
            }
        }
        foreach (var request in _queue.GetConsumingEnumerable())
        {
            lock (_gate)
            {
                if (!_entries.TryGetValue(request.Hwnd, out var live) || !ReferenceEquals(live, request.Entry))
                    continue; // forgotten while queued
                live.State = State.Working;
            }
            var look = Stopwatch.StartNew();
            Outcome outcome;
            try
            {
                outcome = unusable is null ? Handle(request) : Outcome.Leave(null, null, null, unusable);
            }
#pragma warning disable CA1031 // A failed look is an incomplete read: tried again; the thread goes on.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                outcome = Outcome.Incomplete(null, null, null, $"{ex.GetType().Name}: {ex.Message}");
            }
            var lookMs = look.Elapsed.TotalMilliseconds;
            bool final;
            string reason;
            lock (_gate)
            {
                var entry = request.Entry;
                var now = _time.GetUtcNow();
                if (outcome.Kind == OutcomeKind.Again)
                    entry.Attempts++;
                final = outcome.Kind switch
                {
                    OutcomeKind.Again => entry.Attempts >= MaxAttempts,
                    OutcomeKind.Incomplete => now - entry.FirstAsked >= IncompleteGrace,
                    _ => true,
                };
                reason = !final || outcome.Kind == OutcomeKind.Final ? outcome.Reason
                    : outcome.Kind == OutcomeKind.Again ? $"{outcome.Reason} ({MaxAttempts} attempts)"
                    : $"{outcome.Reason} (still so {IncompleteGrace.TotalSeconds:0} s after it was first seen)";
                entry.State = !final ? State.Retry : outcome.Kind == OutcomeKind.Final && outcome.Pressed is not null ? State.Pressed : State.Declined;
                entry.RetryAt = now + RetryAfter;
            }
            if (!final)
            {
                _log.Event("dialog.acknowledgeRetry", string.Create(CultureInfo.InvariantCulture,
                    $"SolidWorks PID {request.Pid} 0x{request.Hwnd:X}: {outcome.Reason}; tried again in {RetryAfter.TotalSeconds:0} s (look {lookMs:0} ms)"));
                continue;
            }
            var pressed = outcome.Kind == OutcomeKind.Final ? outcome.Pressed : null;
            var done = new DialogAcknowledgement(request.Hwnd, request.Pid, request.Start, outcome.Title ?? "", outcome.Text, outcome.Entry,
                pressed, reason, request.Starting, _time.GetUtcNow());
            _log.Event(done.Acknowledged ? "dialog.acknowledged" : "dialog.leftAlone", string.Create(CultureInfo.InvariantCulture,
                $"SolidWorks PID {request.Pid} 0x{request.Hwnd:X} “{done.Title}”{(done.Text is null ? "" : $": {done.Text}")}; {(done.Acknowledged ? $"pressed “{done.Pressed}”" : "left alone")}: {reason} (look {lookMs:0} ms)"));
            try
            {
                Done?.Invoke(done);
            }
#pragma warning disable CA1031 // A listener must not end the acknowledger thread.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _log.Event("dialog.listenerFailed", $"{ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private Outcome Handle(Request request)
    {
        // The handle must still be a window of that SolidWorks: a box another process shows over it is never answered.
        if (OwnerProblem(request) is { } problem)
            return problem;
        if (_inspector.Inspect(request.Hwnd) is not { } seen)
            return _inspector.IsOpen(request.Hwnd) ? Outcome.Incomplete(null, null, null, "its controls could not be read") : Outcome.Leave(null, null, null, "the dialog is gone");
        var decision = KnownDialogs.Decide(seen, request.Owned);
        if (decision.Press is not { } button)
        {
            return seen.Complete
                ? Outcome.Leave(seen.Title, seen.Text, decision.Entry, decision.Reason)
                : Outcome.Incomplete(seen.Title, seen.Text, decision.Entry, $"its read is incomplete ({decision.Reason})");
        }
        // Right before the press: the same process, and the same dialog as decided (a task dialog can change its page).
        if (OwnerProblem(request) is { } moved)
            return moved;
        if (!seen.SameAs(_inspector.Inspect(request.Hwnd)))
            return Outcome.Again(seen.Title, seen.Text, decision.Entry, "the dialog changed between its reading and the press");
        var press = _inspector.Press(request.Hwnd, seen, button);
        if (press.Result == PressResult.Refused)
            return Outcome.Again(seen.Title, seen.Text, decision.Entry, $"the press on “{button}” was not made: {press.Detail}");
        if (press.Result == PressResult.Unknown)
            return Outcome.Leave(seen.Title, seen.Text, decision.Entry, $"the press on “{button}” was sent but not confirmed, so it is not pressed again: {press.Detail}");
        var clock = Stopwatch.StartNew();
        while (_inspector.IsOpen(request.Hwnd))
        {
            if (clock.Elapsed >= _closeWait)
                return Outcome.Again(seen.Title, seen.Text, decision.Entry, $"the dialog was still open {_closeWait.TotalSeconds:0} s after “{button}” was pressed");
            Thread.Sleep(50);
        }
        return new Outcome(OutcomeKind.Final, seen.Title, seen.Text, decision.Entry, button, $"{decision.Reason}; sent {press.Detail}");
    }

    private Outcome? OwnerProblem(Request request) => _inspector.ProcessOf(request.Hwnd) switch
    {
        null => Outcome.Leave(null, null, null, "the dialog is gone"),
        var owner when owner != request.Pid => Outcome.Leave(null, null, null, string.Create(CultureInfo.InvariantCulture, $"the window belongs to process {owner}, not to SolidWorks")),
        _ => null,
    };

    private enum State
    {
        Queued,
        Working,
        Retry,
        Pressed,
        Declined,
    }

    private enum OutcomeKind
    {
        Final,
        Again,
        Incomplete,
    }

    // Guarded by _gate.
    private sealed class Entry
    {
        public State State { get; set; }

        public int Attempts { get; set; }

        public DateTimeOffset FirstAsked { get; init; }

        public DateTimeOffset RetryAt { get; set; }
    }

    private sealed record Request(nint Hwnd, int Pid, DateTimeOffset Start, bool Owned, bool Starting, Entry Entry);

    private sealed record Outcome(OutcomeKind Kind, string? Title, string? Text, KnownDialog? Entry, string? Pressed, string Reason)
    {
        public static Outcome Leave(string? title, string? text, KnownDialog? entry, string reason) => new(OutcomeKind.Final, title, text, entry, null, reason);

        public static Outcome Again(string? title, string? text, KnownDialog? entry, string reason) => new(OutcomeKind.Again, title, text, entry, null, reason);

        public static Outcome Incomplete(string? title, string? text, KnownDialog? entry, string reason) => new(OutcomeKind.Incomplete, title, text, entry, null, reason);
    }
}
