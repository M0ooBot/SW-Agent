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
}

/// <summary>
/// A starting worker's attach and recovery, before it reports <c>ready</c> (SPEC/01 §5.4, §6;
/// DESIGN.md §7.4 steps 3 and 4).
/// <para>A <b>recovering</b> worker is one the bridge started with <c>--recovering</c> (its predecessor
/// was killed or crashed while running a job or a replay), or one that finds journal entries for a
/// SolidWorks in the Running Object Table, matched by the process id in its moniker and the
/// process's start time, both read without binding. It reports <c>recovery {stage: waiting}</c>
/// <b>before</b> it binds the moniker: a dead worker's call runs to completion, and while it keeps
/// SolidWorks busy even the bind waits for it (24 s in spike 1), so that wait counts as waiting, not
/// against the bridge's start timeout. Any other start reports nothing: if SolidWorks does not answer,
/// the bridge's 60 s start timeout applies.</para>
/// <para>Once attached, a worker whose instance has journal entries (recovering or not) replays them
/// (<see cref="IJournalReplayer"/>): <c>replaying</c>, repeated passes within replay's 60 s while
/// something is left open, then <c>done</c>. Replay holds while a dialog owned by that SolidWorks'
/// frame is up (a Win32 check: the box may be the dead call's, or a "save?" box replay must not
/// race), reported as <c>waiting</c> with the dialog's title; the hold does not count against the
/// 60 s but against the 30 minutes recovery waits in all. Waiting past the 30 minutes, or replay
/// past its 60 s, ends <c>left_open</c>; the worker then reports ready and the bridge keeps refusing
/// SolidWorks calls until another SolidWorks attaches or the user picks Retry.</para>
/// </summary>
/// <param name="services">The worker's services: the STA thread, the connection, the data root, the Running Object Table, the dialog check, the bounds, the log and the clock.</param>
/// <param name="replayer">Replays the attached instance's journal entries.</param>
/// <param name="send">Posts a message to the bridge.</param>
internal sealed class WorkerRecovery(WorkerServices services, IJournalReplayer replayer, Action<IpcMessage> send)
{
    private readonly WorkerServices _services = services;
    private readonly RecoveryLimits _limits = services.RecoveryLimits;
    private TimeSpan _waited;
    private TimeSpan _replayed;
    private bool _announced;

    /// <summary>Attaches (waiting, if recovering) and replays; returns when the worker may report ready.</summary>
    /// <param name="recovering">The bridge said so (<c>--recovering</c>).</param>
    /// <param name="cancellationToken">The worker is stopping.</param>
    /// <returns>A task that ends when the start may report ready.</returns>
    /// <exception cref="OperationCanceledException">The worker is stopping.</exception>
    public async Task RunAsync(bool recovering, CancellationToken cancellationToken)
    {
        var log = _services.Log;
        var why = recovering
            ? "the bridge says the previous worker was killed or crashed while it ran a job or a replay"
            : await JournalForRunningSolidWorksAsync(cancellationToken).ConfigureAwait(false);
        if (why is not null)
        {
            _announced = true;
            log.Event("recovery.waiting", $"{why}; waiting for SolidWorks to answer before the moniker is bound");
            Send(RecoveryStage.Waiting);
        }

        if (!await AttachAsync(cancellationToken).ConfigureAwait(false))
        {
            LeftOpen(string.Create(CultureInfo.InvariantCulture, $"SolidWorks did not answer the attach within {_limits.WaitLimit.TotalMinutes:0.#} minutes"));
            return;
        }

        // Nothing in the journal for the instance: nothing to undo, so nothing to hold for (a dead call's
        // own dialog stays up for the user either way).
        if (_services.Connection.Instance is { } instance && await HasEntriesAsync(instance, cancellationToken).ConfigureAwait(false))
        {
            if (!await ReplayAsync(instance, cancellationToken).ConfigureAwait(false))
                return;
        }
        if (_announced)
        {
            log.Event("recovery.done", string.Create(CultureInfo.InvariantCulture, $"waited {_waited.TotalSeconds:0.0} s, replayed {_replayed.TotalSeconds:0.0} s"));
            Send(RecoveryStage.Done);
        }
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
    /// Whether the journal holds entries for a SolidWorks that runs, by the process id in its
    /// Running Object Table moniker and the process's start time; nothing is bound. With
    /// <c>--sw-pid</c>, only that process counts (the worker attaches to no other).
    /// </summary>
    private async Task<string?> JournalForRunningSolidWorksAsync(CancellationToken cancellationToken)
    {
        JournalDocument? journal;
        try
        {
            journal = new JournalStore(_services.DataRoot.JournalPath).Load();
        }
        catch (IOException ex)
        {
            // An unreadable journal is set aside, and said so, when the instance's state is made.
            _services.Log.Event("recovery.journalUnreadable", $"{ex.GetType().Name}: {ex.Message}");
            return null;
        }
        if (journal is null || journal.Instances.Count == 0)
            return null;

        IReadOnlyList<int> pids;
        try
        {
            pids = await OnStaAsync(_services.SolidWorksPids, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            _services.Log.Event("recovery.rotUnreadable", $"{ex.GetType().Name}: {ex.Message}");
            return null;
        }
        foreach (var pid in pids)
        {
            if (_services.PinnedPid is { } pinned && pid != pinned)
                continue;
            if (_services.StartTimeOf(pid) is { } start && journal.Find(pid, start) is { } section)
                return $"the journal holds {section.Entries.Count} entries for SolidWorks PID {pid} started {start:O}, which runs";
        }
        return null;
    }

    /// <summary>
    /// The first attach. A recovering start waits for it at most what is left of the 30 minutes;
    /// any other start waits as long as it takes (the bridge's start timeout bounds it).
    /// </summary>
    /// <returns>False when a recovering start ran out of time (SolidWorks never answered).</returns>
    private async Task<bool> AttachAsync(CancellationToken cancellationToken)
    {
        var started = _services.Time.GetTimestamp();
        try
        {
            var attach = _services.Sta.RunAsync(_services.Connection.TryAttach);
            if (_announced)
                await attach.WaitAsync(Remaining(_limits.WaitLimit, _waited), _services.Time, cancellationToken).ConfigureAwait(false);
            else
                await attach.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _waited = _limits.WaitLimit;
            return false;
        }
        catch (Exception ex) when (ex is not (ObjectDisposedException or OperationCanceledException))
        {
            _services.Log.Event("attach.failed", $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (_announced)
                _waited += _services.Time.GetElapsedTime(started);
        }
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
                LeftOpen(string.Create(CultureInfo.InvariantCulture, $"a replay pass did not finish within {_limits.ReplayLimit.TotalSeconds:0} s (SolidWorks stopped answering)"));
                return false;
            }
#pragma warning disable CA1031 // A pass that fails outside SolidWorks' own failures is still a pass that left something: it is retried within the deadline.
            catch (Exception ex) when (ex is not (ObjectDisposedException or OperationCanceledException))
#pragma warning restore CA1031
            {
                pass = new ReplayPass(ReplayOutcome.Incomplete, $"the pass failed: {ex.GetType().Name}: {ex.Message}");
            }
            _replayed += _services.Time.GetElapsedTime(started);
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
        _services.Log.Event("recovery.leftOpen", $"{why}. SolidWorks may be left with documents open or settings changed; the bridge reports left_open until another SolidWorks attaches or Retry");
        Send(RecoveryStage.LeftOpen);
    }

    private void Send(RecoveryStage stage, string? dialog = null) =>
        send(new RecoveryMessage(stage, _services.Time.GetUtcNow(), dialog));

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
