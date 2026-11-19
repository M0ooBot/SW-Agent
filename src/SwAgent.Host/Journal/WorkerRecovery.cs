using System.Globalization;
using SwAgent.Core.Ipc;
using SwAgent.Core.Journal;
using SwAgent.Host.Connection;

namespace SwAgent.Host.Journal;

/// <summary>The bounds of a worker's recovery (DESIGN.md §7.4 steps 3 and 4); tests shorten them.</summary>
internal sealed record RecoveryLimits
{
    /// <summary>How long recovery waits, in all, for SolidWorks to answer and for its dialogs to close, before <c>left_open</c>.</summary>
    public TimeSpan WaitLimit { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>Replay's own deadline: the time spent replaying (passes and the pauses between them), not counting dialog holds.</summary>
    public TimeSpan ReplayLimit { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>How often a dialog that holds replay is looked at again.</summary>
    public TimeSpan DialogPoll { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>The pause before a replay pass that left something open is tried again.</summary>
    public TimeSpan ReplayRetry { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How often a recovering worker that could not attach probes again while the SolidWorks it waits for runs (DESIGN.md §7.4 step 3).</summary>
    public TimeSpan ProbeInterval { get; init; } = TimeSpan.FromMilliseconds(250);
}

/// <summary>
/// A worker's attach and recovery (SPEC/01 §5.4, §6; DESIGN.md §7.4 steps 3 and 4), before it
/// reports <c>ready</c>, and again for a SolidWorks with journal entries attached after it.
/// <para>A <b>recovering</b> worker is one the bridge started with <c>--recovering</c> (its predecessor
/// was killed or crashed while running a job or a replay; <c>--recovering-instance</c> names the
/// SolidWorks it was attached to), or one that finds journal entries for a SolidWorks in the Running
/// Object Table, matched by the process id in its moniker and the process's start time, both read
/// without binding. It reports <c>recovery {stage: waiting}</c> <b>before</b> it binds the moniker: a
/// dead worker's call runs to completion, and while it keeps SolidWorks busy even the bind waits for
/// it (24 s in spike 1), so that wait counts as waiting, not against the bridge's start timeout. While
/// the bind or the probe fails and the SolidWorks it waits for (by process id and start time) still
/// runs, it tries again every 250 ms, still waiting; it is <c>done</c> only once attached and replayed,
/// or once that SolidWorks has gone. Any other start reports nothing: if SolidWorks does not answer,
/// the bridge's 60 s start timeout applies.</para>
/// <para>Once attached, a worker whose instance has journal entries (recovering or not) replays them
/// (<see cref="IJournalReplayer"/>): <c>replaying</c>, repeated passes within replay's 60 s while
/// something is left open, then <c>done</c>, with a report of what replay found and left alone on
/// purpose. Replay holds while a dialog of that SolidWorks is up (a Win32 check: the box may be the dead
/// call's, or a "save?" box replay must not race), reported as <c>waiting</c> with the dialog's title;
/// the hold does not count against the 60 s but against the 30 minutes recovery waits in all. Waiting
/// past the 30 minutes, or replay past its 60 s, ends <c>left_open</c>; the worker then reports ready
/// and the bridge refuses SolidWorks calls until another SolidWorks attaches, Retry, or a later replay
/// (<see cref="ReplayAttachedAsync(AttachedInstance, CancellationToken)"/>, when the attach that did not answer in time finally does)
/// reports <c>done</c>.</para>
/// </summary>
/// <param name="services">The worker's services: the STA thread, the connection, the data root, the Running Object Table, the dialog check, the bounds, the log and the clock.</param>
/// <param name="replayer">Replays the attached instance's journal entries.</param>
/// <param name="send">Posts a message to the bridge.</param>
internal sealed class WorkerRecovery(WorkerServices services, IJournalReplayer replayer, Action<IpcMessage> send)
{
    private readonly WorkerServices _services = services;
    private readonly RecoveryLimits _limits = services.RecoveryLimits;
    private readonly List<string> _report = [];
    private const int AttachQueued = 0;
    private const int AttachRunning = 1;
    private const int AttachGivenUp = 2;
    private const int AttachFinished = 3;
    private const int AttachGivenUpLate = 4;

    /// <summary>How long a bind still under way when recovery's wait runs out may take to end before it counts as not answering.</summary>
    private static readonly TimeSpan LateAttachGrace = TimeSpan.FromSeconds(1);

    private TimeSpan _waited;
    private TimeSpan _replayed;
    private bool _announced;

    /// <summary>Attaches (waiting, if recovering) and replays; returns when the worker may report ready.</summary>
    /// <param name="recovering">The bridge said so (<c>--recovering</c>).</param>
    /// <param name="predecessorInstance">The SolidWorks the predecessor was attached to, when the bridge knows it (<c>--recovering-instance</c>).</param>
    /// <param name="cancellationToken">The worker is stopping.</param>
    /// <returns>A task that ends when the start may report ready.</returns>
    /// <exception cref="OperationCanceledException">The worker is stopping.</exception>
    public async Task RunAsync(bool recovering, (int Pid, DateTimeOffset Start)? predecessorInstance, CancellationToken cancellationToken)
    {
        var log = _services.Log;
        var awaited = new List<(int Pid, DateTimeOffset Start)>();
        var evidence = await JournalForRunningSolidWorksAsync(cancellationToken).ConfigureAwait(false);
        string? why = null;
        if (recovering)
        {
            why = "the bridge says the previous worker was killed or crashed while it ran a job or a replay";
            if (predecessorInstance is { } predecessor)
                awaited.Add(predecessor);
            else
                awaited.AddRange(await RunningSolidWorksAsync(cancellationToken).ConfigureAwait(false));
        }
        if (evidence.Count > 0)
        {
            why ??= string.Join("; ", evidence.Select(e => $"the journal holds {e.Entries} entries for SolidWorks PID {e.Pid} started {e.Start:O}, which runs"));
            awaited.AddRange(evidence.Select(e => (e.Pid, e.Start)));
        }
        if (why is not null)
        {
            _announced = true;
            log.Event("recovery.waiting", $"{why}; waiting for SolidWorks to answer before the moniker is bound (waiting for {(awaited.Count == 0 ? "no SolidWorks: none runs" : string.Join(", ", awaited.Distinct().Select(a => $"PID {a.Pid} started {a.Start:O}")))})");
            Send(RecoveryStage.Waiting);
            if (!await AttachRecoveringAsync(awaited, cancellationToken).ConfigureAwait(false))
                return;
        }
        else
        {
            await AttachOnceAsync(cancellationToken).ConfigureAwait(false);
        }

        // A recovering start holds while a dialog of that SolidWorks is up even with nothing to replay (DESIGN.md §7.4
        // step 3, SPEC/01 §5.4: waiting until an answer with no such dialog up; SPEC/02 §16 "loop with a dialog up").
        var attached = _services.Connection.Instance;
        if (attached is not null && await HasEntriesAsync(attached, cancellationToken).ConfigureAwait(false))
        {
            if (!await ReplayAsync(attached, cancellationToken).ConfigureAwait(false))
                return;
        }
        else if (_announced && attached is not null && !await HoldWhileDialogAsync(attached, cancellationToken).ConfigureAwait(false))
        {
            return;
        }
        if (_announced)
            Done();
    }

    /// <summary>
    /// Replays the entries of a SolidWorks attached after <c>ready</c> (one that did not answer, or was
    /// not running, at the start), with the same dialog hold and bounds, reporting the stages: the
    /// bridge stops sending jobs while they last, and leaves <c>left_open</c> when this ends <c>done</c>.
    /// </summary>
    /// <param name="instance">The instance just attached.</param>
    /// <param name="cancellationToken">The worker is stopping.</param>
    /// <returns>A task that ends with the replay.</returns>
    /// <exception cref="OperationCanceledException">The worker is stopping.</exception>
    public Task ReplayAttachedAsync(AttachedInstance instance, CancellationToken cancellationToken) =>
        ReplayAttachedAsync(instance, "attached after ready has journal entries", cancellationToken);

    /// <summary>As <see cref="ReplayAttachedAsync(AttachedInstance, CancellationToken)"/>, saying why it replays now (a selection that lets the instance go, SPEC/02 §9.2).</summary>
    /// <param name="instance">The attached instance.</param>
    /// <param name="why">Why its entries are replayed now, for the log.</param>
    /// <param name="cancellationToken">The worker is stopping.</param>
    /// <returns>A task that ends with the replay.</returns>
    /// <exception cref="OperationCanceledException">The worker is stopping.</exception>
    public async Task ReplayAttachedAsync(AttachedInstance instance, string why, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(instance);
        _announced = true;
        _services.Log.Event("recovery.lateAttach", $"SolidWorks PID {instance.Pid} {why}: replaying them now");
        if (await ReplayAsync(instance, cancellationToken).ConfigureAwait(false))
            Done();
    }

    private void Done()
    {
        _services.Log.Event("recovery.done", string.Create(CultureInfo.InvariantCulture, $"waited {_waited.TotalSeconds:0.0} s, replayed {_replayed.TotalSeconds:0.0} s{(_report.Count > 0 ? "; reported: " + string.Join("; ", _report) : "")}"));
        Send(RecoveryStage.Done, report: ReportText());
    }

    private async Task<bool> HasEntriesAsync(AttachedInstance instance, CancellationToken cancellationToken)
    {
        try
        {
            return await OnStaAsync(() => replayer.HasEntries(instance), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A journal that can be neither read nor set aside: nothing can be replayed from it. Every
            // hidden read meets the same failure and says so; the worker does not stop over it.
            _services.Log.Event("recovery.journalFailed", $"{ex.GetType().Name}: {ex.Message}; nothing replayed");
            return false;
        }
    }

    /// <summary>
    /// The SolidWorks instances the journal holds entries for that run, by the process id in their
    /// Running Object Table moniker and the process's start time; nothing is bound. With
    /// <c>--sw-pid</c>, only that process counts (the worker attaches to no other).
    /// </summary>
    private async Task<List<(int Pid, DateTimeOffset Start, int Entries)>> JournalForRunningSolidWorksAsync(CancellationToken cancellationToken)
    {
        JournalDocument? journal;
        try
        {
            journal = new JournalStore(_services.States.JournalPath).Load();
        }
        catch (IOException ex)
        {
            // An unreadable journal is set aside, and said so, when the instance's state is made.
            _services.Log.Event("recovery.journalUnreadable", $"{ex.GetType().Name}: {ex.Message}");
            return [];
        }
        if (journal is null || journal.Instances.Count == 0)
            return [];
        var found = new List<(int, DateTimeOffset, int)>();
        foreach (var (pid, start) in await RunningSolidWorksAsync(cancellationToken).ConfigureAwait(false))
        {
            if (journal.Find(pid, start) is { } section)
                found.Add((pid, start, section.Entries.Count));
        }
        return found;
    }

    /// <summary>
    /// The SolidWorks in the Running Object Table (only <c>--sw-pid</c>'s when pinned), with their start
    /// times, that the slot's selection admits (never another slot's, never one outside a Debug allow
    /// list, SPEC/02 §3.3, §2); nothing is bound.
    /// </summary>
    private async Task<List<(int Pid, DateTimeOffset Start)>> RunningSolidWorksAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<int> pids;
        try
        {
            pids = await OnStaAsync(_services.SolidWorksPids, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            _services.Log.Event("recovery.rotUnreadable", $"{ex.GetType().Name}: {ex.Message}");
            return [];
        }
        var running = new List<(int, DateTimeOffset)>();
        foreach (var pid in pids)
        {
            if (_services.PinnedPid is { } pinned && pid != pinned)
                continue;
            if (_services.StartTimeOf(pid) is { } start && _services.Selection.Current.Admits(pid, start))
                running.Add((pid, start));
        }
        return running;
    }

    /// <summary>The first attach of a start that is not recovering: as long as it takes (the bridge's start timeout bounds it).</summary>
    private async Task AttachOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _services.Sta.RunAsync(_services.Connection.TryAttach).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (ObjectDisposedException or OperationCanceledException))
        {
            _services.Log.Event("attach.failed", $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// A recovering start's attach (DESIGN.md §7.4 step 3): the bind and probe, pinned to a SolidWorks
    /// it waits for (by process id; the start time is checked once attached), again every 250 ms while
    /// they fail and that SolidWorks still runs, within what is left of the 30 minutes. An attach to
    /// any other instance while one it waits for still runs is let go: that instance's entries are
    /// not this replay's. Returns true once attached to one it waits for, or once none of them runs
    /// (nothing is left open in a SolidWorks that has gone); false after <c>left_open</c>.
    /// </summary>
    private async Task<bool> AttachRecoveringAsync(List<(int Pid, DateTimeOffset Start)> awaited, CancellationToken cancellationToken)
    {
        var probing = false;
        var tried = false;
        while (true)
        {
            var stillRunning = awaited.Where(a => _services.IsRunning(a.Pid, a.Start) != false).Distinct().ToList();
            if (awaited.Count > 0 && stillRunning.Count == 0)
            {
                _services.Log.Event("recovery.solidWorksGone", $"{string.Join(", ", awaited.Distinct().Select(a => $"PID {a.Pid}"))} no longer runs: nothing is left open in it");
                return true;
            }
            if (tried && _waited >= _limits.WaitLimit)
            {
                LeftOpen(string.Create(CultureInfo.InvariantCulture, $"SolidWorks PID {stillRunning[0].Pid} still runs but could not be attached within {_limits.WaitLimit.TotalMinutes:0.#} minutes"));
                return false;
            }

            // The instance waited for longest first; with none (no SolidWorks ran), any instance.
            int? only = stillRunning.Count > 0 ? stillRunning[0].Pid : null;
            var started = _services.Time.GetTimestamp();
            var attached = false;
            var turn = AttachQueued;
            var attach = _services.Sta.RunAsync(() => AttachUnlessGivenUp(ref turn, only));
            try
            {
                try
                {
                    attached = await attach.WaitAsync(Remaining(_limits.WaitLimit, _waited), _services.Time, cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException) when (Interlocked.CompareExchange(ref turn, AttachGivenUp, AttachQueued) != AttachQueued)
                {
                    // The wait ran out while the bind was under way: one that ends within moments is taken
                    // as any other (an attach elsewhere is let go below); one that does not, did not answer.
                    try
                    {
                        attached = await attach.WaitAsync(LateAttachGrace, _services.Time, cancellationToken).ConfigureAwait(false);
                    }
                    catch (TimeoutException) when (Interlocked.CompareExchange(ref turn, AttachGivenUpLate, AttachRunning) == AttachFinished)
                    {
                        // It ended just as the grace did: taken, as within the grace.
                        attached = await attach.ConfigureAwait(false);
                    }
                }
            }
            catch (TimeoutException) when (Volatile.Read(ref turn) == AttachGivenUp)
            {
                // The wait ran out before the attach had its turn on the STA: nothing was asked of
                // SolidWorks, and the attach is not made (the recovery that asked for it is over).
                _waited = _limits.WaitLimit;
                LeftOpen(string.Create(CultureInfo.InvariantCulture, $"{(only is { } pid ? $"SolidWorks PID {pid} still runs but" : "no SolidWorks")} could not be attached within {_limits.WaitLimit.TotalMinutes:0.#} minutes"));
                return false;
            }
            catch (TimeoutException)
            {
                _waited = _limits.WaitLimit;
                LeftOpen(string.Create(CultureInfo.InvariantCulture, $"SolidWorks did not answer the attach within {_limits.WaitLimit.TotalMinutes:0.#} minutes"));
                return false;
            }
            catch (Exception ex) when (ex is not (ObjectDisposedException or OperationCanceledException))
            {
                _services.Log.Event("attach.failed", $"{ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                _waited += _services.Time.GetElapsedTime(started);
                tried = true;
            }

            if (attached && _services.Connection.Instance is { } instance)
            {
                if (awaited.Count == 0 || awaited.Contains((instance.Pid, instance.Started)))
                    return true;
                if (!awaited.Any(a => _services.IsRunning(a.Pid, a.Start) != false))
                    return true; // what it waited for has gone; this instance has nothing of it
                _services.Log.Event("recovery.attachedElsewhere", $"attached to SolidWorks PID {instance.Pid} started {instance.Started:O}, but the SolidWorks waited for ({string.Join(", ", stillRunning.Select(a => $"PID {a.Pid} started {a.Start:O}"))}) still runs: let go, waiting on");
                await _services.Sta.RunAsync(_services.Connection.Detach).WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (awaited.Count == 0)
            {
                _services.Log.Event("recovery.solidWorksGone", "no SolidWorks to wait for runs");
                return true;
            }

            if (!probing)
            {
                _services.Log.Event("recovery.probing", $"SolidWorks PID {string.Join(", ", stillRunning.Select(a => a.Pid))} runs but could not be attached; probing again every {_limits.ProbeInterval.TotalMilliseconds:0} ms while waiting");
                probing = true;
            }
            _waited += await PauseAsync(Min(_limits.ProbeInterval, Remaining(_limits.WaitLimit, _waited)), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// On the STA thread: the recovering attach, unless recovery gave it up before its turn; and an attach that
    /// lands after recovery gave it up (its wait and the grace ran out, and <c>left_open</c> was reported) is let
    /// go at once, in the same STA work item, so the worker is never attached behind a recovery that said it
    /// could not attach. The attach loop after ready attaches again, and its replay (with the dialog hold) ends
    /// <c>left_open</c> as any later attach's does.
    /// </summary>
    private bool AttachUnlessGivenUp(ref int turn, int? only)
    {
        if (Interlocked.CompareExchange(ref turn, AttachRunning, AttachQueued) != AttachQueued)
            return false;
        var attached = _services.Connection.TryAttach(only);
        if (Interlocked.CompareExchange(ref turn, AttachFinished, AttachRunning) == AttachRunning)
            return attached;
        if (attached && _services.Connection.Instance is { } late)
        {
            _services.Log.Event("recovery.lateAttachLetGo", $"SolidWorks PID {late.Pid} answered the attach only after recovery gave it up (left_open was reported): let go; the attach loop attaches again after ready");
            _services.Connection.Detach();
        }
        return false;
    }

    /// <summary>
    /// A recovering start with nothing to replay: holds while a dialog of that SolidWorks is up, reported as
    /// <c>waiting</c> with its title, within the 30 minutes recovery waits in all (then <c>left_open</c>). The dialog
    /// may be the dead call's, or one the user opened (Tools &gt; Options): the check cannot tell (DESIGN.md §7.4 step 3).
    /// </summary>
    /// <returns>False when recovery ended <c>left_open</c>.</returns>
    private async Task<bool> HoldWhileDialogAsync(AttachedInstance instance, CancellationToken cancellationToken)
    {
        string? heldFor = null;
        while (ReferenceEquals(_services.Connection.Instance, instance) && _services.Dialogs.FindModal(instance.Pid) is { } dialog)
        {
            if (heldFor != dialog.Name)
            {
                _services.Log.Event("recovery.dialogHold", string.Create(CultureInfo.InvariantCulture, $"'{dialog.Name}' ({dialog.ClassName}, 0x{dialog.Hwnd:X}) is up in SolidWorks PID {instance.Pid}: recovery holds until it closes (nothing to replay). Windows: {_services.Dialogs.Describe(instance.Pid)}"));
                Send(RecoveryStage.Waiting, dialog.Name);
                heldFor = dialog.Name;
            }
            if (_waited >= _limits.WaitLimit)
            {
                LeftOpen(string.Create(CultureInfo.InvariantCulture, $"the SolidWorks dialog '{dialog.Name}' was still up after {_limits.WaitLimit.TotalMinutes:0.#} minutes"));
                return false;
            }
            _waited += await PauseAsync(Min(_limits.DialogPoll, Remaining(_limits.WaitLimit, _waited)), cancellationToken).ConfigureAwait(false);
        }
        if (heldFor is not null)
            _services.Log.Event("recovery.dialogClosed", $"'{heldFor}' is gone; recovery is done");
        return true;
    }

    /// <summary>Replays until nothing is left, holding while a dialog is up.</summary>
    /// <returns>False when recovery ended <c>left_open</c>.</returns>
    private async Task<bool> ReplayAsync(AttachedInstance instance, CancellationToken cancellationToken)
    {
        var log = _services.Log;
        _announced = true;
        log.Event("recovery.windows", $"SolidWorks PID {instance.Pid}: {_services.Dialogs.Describe(instance.Pid)}");
        RecoveryStage? told = null;
        string? heldFor = null;
        var left = "nothing was replayed";
        while (true)
        {
            if (!ReferenceEquals(_services.Connection.Instance, instance))
            {
                log.Event("recovery.solidWorksGone", $"SolidWorks PID {instance.Pid} went away during recovery; nothing is left open in it");
                return true;
            }

            if (_services.Dialogs.FindModal(instance.Pid) is { } dialog)
            {
                if (told != RecoveryStage.Waiting || heldFor != dialog.Name)
                {
                    log.Event("recovery.dialogHold", string.Create(CultureInfo.InvariantCulture, $"'{dialog.Name}' ({dialog.ClassName}, 0x{dialog.Hwnd:X}) is up in SolidWorks PID {instance.Pid}: replay holds until it closes. Windows: {_services.Dialogs.Describe(instance.Pid)}"));
                    Send(RecoveryStage.Waiting, dialog.Name);
                    (told, heldFor) = (RecoveryStage.Waiting, dialog.Name);
                }
                if (_waited >= _limits.WaitLimit)
                {
                    LeftOpen(string.Create(CultureInfo.InvariantCulture, $"the SolidWorks dialog '{dialog.Name}' was still up after {_limits.WaitLimit.TotalMinutes:0.#} minutes"));
                    return false;
                }
                _waited += await PauseAsync(Min(_limits.DialogPoll, Remaining(_limits.WaitLimit, _waited)), cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (told != RecoveryStage.Replaying)
            {
                if (heldFor is not null)
                    log.Event("recovery.dialogClosed", $"'{heldFor}' is gone; replay goes on");
                log.Event("recovery.replaying", $"SolidWorks PID {instance.Pid}");
                Send(RecoveryStage.Replaying);
                (told, heldFor) = (RecoveryStage.Replaying, null);
            }
            if (_replayed >= _limits.ReplayLimit)
            {
                LeftOpen(string.Create(CultureInfo.InvariantCulture, $"replay did not finish within {_limits.ReplayLimit.TotalSeconds:0} s: {left}"));
                return false;
            }

            var started = _services.Time.GetTimestamp();
            ReplayPass pass;
            try
            {
                pass = await _services.Sta.RunAsync(() => replayer.Replay(instance))
                    .WaitAsync(Remaining(_limits.ReplayLimit, _replayed), _services.Time, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _replayed = _limits.ReplayLimit;
                LeftOpen(string.Create(CultureInfo.InvariantCulture, $"replay did not finish within {_limits.ReplayLimit.TotalSeconds:0} s: a pass was still running at the deadline (SolidWorks may have stopped answering); before it: {left}"));
                return false;
            }
#pragma warning disable CA1031 // A pass that fails outside SolidWorks' own failures is still a pass that left something: it is retried within the deadline.
            catch (Exception ex) when (ex is not (ObjectDisposedException or OperationCanceledException))
#pragma warning restore CA1031
            {
                pass = new ReplayPass(ReplayOutcome.Incomplete, $"the pass failed: {ex.GetType().Name}: {ex.Message}");
            }
            _replayed += _services.Time.GetElapsedTime(started);
            foreach (var line in pass.Report ?? [])
            {
                if (!_report.Contains(line))
                    _report.Add(line);
            }
            log.Event("recovery.pass", string.Create(CultureInfo.InvariantCulture, $"{pass.Outcome} after {_replayed.TotalSeconds:0.0} s of replay: {pass.Summary}"));
            switch (pass.Outcome)
            {
                case ReplayOutcome.Done:
                case ReplayOutcome.SolidWorksLost:
                    return true;
            }
            left = pass.Summary;
            if (_replayed < _limits.ReplayLimit)
                _replayed += await PauseAsync(Min(_limits.ReplayRetry, Remaining(_limits.ReplayLimit, _replayed)), cancellationToken).ConfigureAwait(false);
        }
    }

    private void LeftOpen(string why)
    {
        _services.Log.Event("recovery.leftOpen", $"{why}. SolidWorks may be left with documents open or settings changed; the bridge reports left_open until another SolidWorks attaches, a later replay finishes, or Retry");
        Send(RecoveryStage.LeftOpen, report: ReportText());
    }

    private string? ReportText() => _report.Count == 0 ? null : string.Join("; ", _report);

    private void Send(RecoveryStage stage, string? dialog = null, string? report = null) =>
        send(new RecoveryMessage(stage, _services.Time.GetUtcNow(), dialog, report));

    private async Task<TimeSpan> PauseAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        var started = _services.Time.GetTimestamp();
        await Task.Delay(delay, _services.Time, cancellationToken).ConfigureAwait(false);
        return _services.Time.GetElapsedTime(started);
    }

    private Task<T> OnStaAsync<T>(Func<T> work, CancellationToken cancellationToken) =>
        _services.Sta.RunAsync(work).WaitAsync(cancellationToken);

    private static TimeSpan Remaining(TimeSpan limit, TimeSpan used) => used < limit ? limit - used : TimeSpan.Zero;

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
