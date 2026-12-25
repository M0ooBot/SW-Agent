using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SwAgent.Core.Journal;

namespace SwAgent.Host.Journal;

/// <summary>
/// Holds <c>ISldWorks.CommandInProgress</c> true over a run of calls (#60, SPEC/12): SW-Agent's reads, and the snippet where
/// <see cref="JobCommandScope"/> says so. SolidWorks serves each call from another process on
/// its own thread and, while the flag is false, updates its interface around each one; the cost grows with the open documents.
/// On 2026 SP1.1 with 21 parts open, the open-session capture's walk of a 24-feature part took 630 to 750 ms with the flag
/// false and 115 to 130 ms with it true, reading the same features. The flag blocks no user input (DESIGN.md, spike 6) and
/// changes nothing a read returns, so it is only a speed hint here: a scope that cannot journal, set or read back the flag goes on
/// without it, and a restore that does not take never fails the work under it.
/// </summary>
/// <remarks>
/// The flag is journaled like <see cref="Jobs.JournaledPartBatch"/>'s, so a worker killed during the reads leaves an entry the next
/// worker's replay sets back. An entry a scope of this worker left behind (its restore did not take) is restored by the next scope
/// or part batch on this STA (<see cref="RecoverAbandoned"/>), so it never holds the flag or blocks a batch for the rest of the
/// worker's life; when that restore read the flag back true and it still reads true, the entry is dropped without touching the flag,
/// which another holder may have set. A flag already true (a Kit batch, an add-in) and any other unrestored entry are left alone.
/// Each leftover entry, recovery and drop is logged.
/// </remarks>
internal sealed class CommandInProgressScope : IDisposable
{
    // Per journal (one per attached instance): the live scope and the entries this worker's scopes wrote and could not yet restore.
    // Scopes run on the worker STA, one at a time.
    private static readonly ConditionalWeakTable<WorkerJournal, Tracking> Journals = [];

    private readonly ISolidWorksSettings _settings;
    private readonly WorkerJournal _journal;
    private readonly CommandInProgressEntry _entry;
    private bool _finished;

    private CommandInProgressScope(ISolidWorksSettings settings, WorkerJournal journal, CommandInProgressEntry entry)
    {
        _settings = settings;
        _journal = journal;
        _entry = entry;
    }

    /// <summary>Sets the flag for the reads that follow, or returns null when the reads go on without it.</summary>
    /// <param name="settings">SolidWorks' application settings.</param>
    /// <param name="journal">The worker journal; null reads with the flag as it is.</param>
    /// <returns>The scope to dispose after the reads, or null.</returns>
    internal static CommandInProgressScope? Enter(ISolidWorksSettings settings, WorkerJournal? journal)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (journal is null || Journals.GetOrCreateValue(journal).Live is not null || !RecoverAbandoned(settings, journal))
            return null;
        CommandInProgressEntry entry;
        try
        {
            if (journal.Entries.OfType<CommandInProgressEntry>().Any() || settings.CommandInProgress)
                return null;
            entry = journal.BeforeCommandInProgress(false);
        }
        catch (Exception error) when (IsFlagFailure(error))
        {
            return null;
        }
        var scope = new CommandInProgressScope(settings, journal, entry);
        try
        {
            settings.CommandInProgress = true;
            if (settings.CommandInProgress)
            {
                Journals.GetOrCreateValue(journal).Live = scope;
                return scope;
            }
        }
        catch (Exception error) when (IsFlagFailure(error)) { }
        scope.Restore();
        return null;
    }

    /// <summary>
    /// Whether the entry is the one of the scope open now, which a part batch may nest in: the flag it journaled is being held,
    /// not left behind.
    /// </summary>
    internal static bool Holds(WorkerJournal journal, string entryId) =>
        Journals.TryGetValue(journal, out var tracking) && tracking.Live?._entry.Id == entryId;

    /// <summary>
    /// Restores the flag for an entry an earlier scope of this worker could not restore. Kit batches call it too, so such an entry
    /// never refuses a batch.
    /// </summary>
    /// <returns>True when no such entry is left.</returns>
    internal static bool RecoverAbandoned(ISolidWorksSettings settings, WorkerJournal journal)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(journal);
        var tracking = Journals.GetOrCreateValue(journal);
        var abandoned = tracking.Abandoned;
        if (abandoned.Count == 0 || tracking.Live is not null)
            return true;
        foreach (var entry in journal.Entries.OfType<CommandInProgressEntry>().Where(entry => abandoned.ContainsKey(entry.Id)).ToArray())
        {
            // A restore that failed on a COM or journal error left the flag as this worker set it: it is ours and stale, so it is
            // set back. One whose setter ran but read back true may now be held by someone else (an add-in or macro that set it
            // meanwhile): when it still reads true, the entry is dropped without touching the flag, which is that holder's to clear.
            var heldElsewhere = abandoned[entry.Id];
            try
            {
                if (heldElsewhere && settings.CommandInProgress)
                {
                    journal.Restored(entry);
                    abandoned.Remove(entry.Id);
                    journal.Log?.Event("journal.commandInProgressReleased",
                        $"A read scope's CommandInProgress entry {entry.Id} was dropped without touching the flag, which still reads true: " +
                        "it may belong to another holder.");
                    continue;
                }
            }
            catch (Exception error) when (IsFlagFailure(error))
            {
                return false;
            }
            if (TryRestore(settings, journal, entry) != RestoreOutcome.Restored)
                return false;
            abandoned.Remove(entry.Id);
            journal.Log?.Event("journal.commandInProgressRecovered", $"A read scope's leftover CommandInProgress entry {entry.Id} was set back to false.");
        }
        foreach (var gone in abandoned.Keys.Where(id => journal.Entries.All(entry => entry.Id != id)).ToArray())
            abandoned.Remove(gone);
        return true;
    }

    /// <summary>Sets the flag back, with one retry; an entry whose restore does not take is left for the next scope or the replay.</summary>
    public void Dispose()
    {
        if (_finished)
            return;
        _finished = true;
        var tracking = Journals.GetOrCreateValue(_journal);
        if (ReferenceEquals(tracking.Live, this))
            tracking.Live = null;
        Restore();
    }

    private void Restore()
    {
        var outcome = TryRestore(_settings, _journal, _entry);
        if (outcome == RestoreOutcome.Restored || (outcome = TryRestore(_settings, _journal, _entry)) == RestoreOutcome.Restored)
            return;
        var heldElsewhere = outcome == RestoreOutcome.ReadBackTrue;
        Journals.GetOrCreateValue(_journal).Abandoned[_entry.Id] = heldElsewhere;
        _journal.Log?.Event("journal.commandInProgressLeft",
            $"A read scope could not set CommandInProgress back to false ({(heldElsewhere ? "it still read true" : "the call or the journal failed")}); " +
            $"entry {_entry.Id} stays for the next read scope, Kit batch or replay.");
    }

    private static RestoreOutcome TryRestore(ISolidWorksSettings settings, WorkerJournal journal, CommandInProgressEntry entry)
    {
        try
        {
            settings.CommandInProgress = false;
            if (settings.CommandInProgress)
                return RestoreOutcome.ReadBackTrue;
            journal.Restored(entry);
            return RestoreOutcome.Restored;
        }
        catch (Exception error) when (IsFlagFailure(error))
        {
            return RestoreOutcome.Failed;
        }
    }

    private enum RestoreOutcome { Restored, ReadBackTrue, Failed }

    private sealed class Tracking
    {
        // Entry id → whether its last restore read the flag back true (so another holder may have it now).
        internal Dictionary<string, bool> Abandoned { get; } = new(StringComparer.Ordinal);
        internal CommandInProgressScope? Live { get; set; }
    }

    private static bool IsFlagFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or COMException or InvalidComObjectException or InvalidCastException;
}
