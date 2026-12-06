using System.Runtime.InteropServices;
using SwAgent.Core.Journal;

namespace SwAgent.Host.Journal;

/// <summary>
/// Holds <c>ISldWorks.CommandInProgress</c> true over a run of reads (#60). SolidWorks serves each call from another process on
/// its own thread and, while the flag is false, updates its interface around each one; the cost grows with the open documents.
/// On 2026 SP1.1 with 21 parts open, the open-session capture's walk of a 24-feature part took 630 to 750 ms with the flag
/// false and 115 to 130 ms with it true, reading the same features. The flag blocks no user input (DESIGN.md, spike 6) and
/// changes nothing a read returns. It is journaled like <see cref="Jobs.JournaledPartBatch"/>'s, so a worker killed during the
/// reads leaves an entry the next worker's replay sets back. A flag already true (a Kit batch, an add-in) is left alone, and so
/// is any unrestored entry: the scope then reads with the flag as it is.
/// </summary>
internal sealed class ReadBatchScope : IDisposable
{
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

    /// <summary>Sets the flag for the reads that follow, or returns null when it is not this scope's to set.</summary>
    /// <param name="settings">SolidWorks' application settings.</param>
    /// <param name="journal">The worker journal; null reads with the flag as it is.</param>
    /// <returns>The scope to <see cref="Complete"/>, or null.</returns>
    /// <exception cref="IOException">The journal could not be written (nothing was changed) or the flag did not take.</exception>
    internal static ReadBatchScope? Enter(ISolidWorksSettings settings, WorkerJournal? journal)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (journal is null || journal.Entries.OfType<CommandInProgressEntry>().Any() || settings.CommandInProgress)
            return null;
        var scope = new ReadBatchScope(settings, journal, journal.BeforeCommandInProgress(false));
        try
        {
            settings.CommandInProgress = true;
            if (!settings.CommandInProgress)
                throw new IOException("CommandInProgress did not read back as True.");
            return scope;
        }
        catch
        {
            scope.Dispose();
            throw;
        }
    }

    /// <summary>Sets the flag back after reads that succeeded.</summary>
    /// <exception cref="IOException">The flag did not read back as false; its journal entry stays for the replay.</exception>
    internal void Complete()
    {
        if (_finished)
            return;
        _finished = true;
        _settings.CommandInProgress = false;
        if (_settings.CommandInProgress)
            throw new IOException("CommandInProgress did not read back as False after the reads. The journal keeps it for the replay.");
        _journal.Restored(_entry);
    }

    /// <summary>Sets the flag back while a read failure unwinds; a failure here keeps the journal entry for the replay.</summary>
    public void Dispose()
    {
#pragma warning disable CA1031 // The read failure that is unwinding stays the one reported; the journal entry covers the flag.
        try { Complete(); }
        catch (Exception error) when (error is IOException or COMException or InvalidComObjectException or InvalidCastException) { }
#pragma warning restore CA1031
    }
}
