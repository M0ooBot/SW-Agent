using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SwAgent.Core.Journal;

namespace SwAgent.Host.Journal;

/// <summary>
/// Holds <c>ISldWorks.CommandInProgress</c> true over a run of reads (#60). SolidWorks serves each call from another process on
/// its own thread and, while the flag is false, updates its interface around each one; the cost grows with the open documents.
/// On 2026 SP1.1 with 21 parts open, the open-session capture's walk of a 24-feature part took 630 to 750 ms with the flag
/// false and 115 to 130 ms with it true, reading the same features. The flag blocks no user input (DESIGN.md, spike 6) and
/// changes nothing a read returns, so it is only a speed hint here: a scope that cannot journal, set or read back the flag reads
/// without it, and a restore that does not take never fails the reads.
/// </summary>
/// <remarks>
/// The flag is journaled like <see cref="Jobs.JournaledPartBatch"/>'s, so a worker killed during the reads leaves an entry the next
/// worker's replay sets back. An entry a scope of this worker left behind (its restore did not take) is restored by the next scope
/// or part batch on this STA (<see cref="RecoverAbandoned"/>), so it never holds the flag or blocks a batch for the rest of the
/// worker's life. A flag already true (a Kit batch, an add-in) and any other unrestored entry are left alone.
/// </remarks>
internal sealed class ReadBatchScope : IDisposable
{
    // Per journal (one per attached instance): the live scope and the entries this worker's scopes wrote and could not yet restore.
    // Scopes run on the worker STA, one at a time.
    private static readonly ConditionalWeakTable<WorkerJournal, Tracking> Journals = [];

    private readonly ISolidWorksSettings _settings;
    private readonly WorkerJournal _journal;
    private readonly CommandInProgressEntry _entry;
    private bool _finished;

    private ReadBatchScope(ISolidWorksSettings settings, WorkerJournal journal, CommandInProgressEntry entry)
    {
        _settings = settings;
        _journal = journal;
        _entry = entry;
    }

    /// <summary>Sets the flag for the reads that follow, or returns null when the reads go on without it.</summary>
    /// <param name="settings">SolidWorks' application settings.</param>
    /// <param name="journal">The worker journal; null reads with the flag as it is.</param>
    /// <returns>The scope to dispose after the reads, or null.</returns>
    internal static ReadBatchScope? Enter(ISolidWorksSettings settings, WorkerJournal? journal)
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
        var scope = new ReadBatchScope(settings, journal, entry);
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
        foreach (var entry in journal.Entries.OfType<CommandInProgressEntry>().Where(entry => abandoned.Contains(entry.Id)).ToArray())
        {
            if (!TryRestore(settings, journal, entry))
                return false;
            abandoned.Remove(entry.Id);
        }
        abandoned.IntersectWith(journal.Entries.Select(entry => entry.Id));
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
        if (TryRestore(_settings, _journal, _entry) || TryRestore(_settings, _journal, _entry))
            return;
        Journals.GetOrCreateValue(_journal).Abandoned.Add(_entry.Id);
    }

    private static bool TryRestore(ISolidWorksSettings settings, WorkerJournal journal, CommandInProgressEntry entry)
    {
        try
        {
            settings.CommandInProgress = false;
            if (settings.CommandInProgress)
                return false;
            journal.Restored(entry);
            return true;
        }
        catch (Exception error) when (IsFlagFailure(error))
        {
            return false;
        }
    }

    private sealed class Tracking
    {
        internal HashSet<string> Abandoned { get; } = new(StringComparer.Ordinal);
        internal ReadBatchScope? Live { get; set; }
    }

    private static bool IsFlagFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or COMException or InvalidComObjectException or InvalidCastException;
}
