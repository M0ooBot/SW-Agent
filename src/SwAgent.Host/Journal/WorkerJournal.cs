using System.Globalization;
using SwAgent.Core.Journal;
using SwAgent.Host.Logging;

namespace SwAgent.Host.Journal;

/// <summary>
/// The worker's write-ahead journal (DESIGN.md §7.5, SPEC/01 §6): an entry is on disk before the
/// state it describes changes, and is removed once that state is restored normally.
/// </summary>
internal interface IWorkerJournal
{
    /// <summary>Writes entries, all in one journal write, before the state they describe changes.</summary>
    /// <param name="entries">The entries.</param>
    /// <exception cref="IOException">The journal could not be written; change nothing.</exception>
    void Append(IReadOnlyList<JournalEntry> entries);

    /// <summary>Removes entries whose state has been restored.</summary>
    /// <param name="entryIds">Their ids; ids not in the journal are ignored.</param>
    /// <exception cref="IOException">The journal could not be written.</exception>
    void Remove(IReadOnlyCollection<string> entryIds);
}

/// <summary>
/// <c>journal.json</c> for one attached SolidWorks (its process id and start time), over
/// <see cref="JournalStore"/>. Used on the STA thread only.
/// </summary>
/// <remarks>
/// Replaying a journal is gated on spike 1 (SPEC/01 gate) and not built yet. Opening one keeps
/// entries an earlier worker left for the same instance (a later replay needs them) and logs them;
/// entries for another instance are dropped (SPEC/01 §6) when this journal is first written.
/// </remarks>
internal sealed class WorkerJournal : IWorkerJournal
{
    private readonly JournalStore _store;
    private JournalDocument _document;

    private WorkerJournal(JournalStore store, JournalDocument document)
    {
        _store = store;
        _document = document;
    }

    /// <summary>The entries now in the journal, oldest first.</summary>
    public IReadOnlyList<JournalEntry> Entries => _document.Entries;

    /// <summary>Opens the journal for one SolidWorks instance.</summary>
    /// <param name="store">The journal file.</param>
    /// <param name="swPid">The instance's process id.</param>
    /// <param name="swStart">The instance's start time.</param>
    /// <param name="log">The worker log.</param>
    /// <param name="time">The clock, for naming a corrupt journal set aside.</param>
    /// <returns>The journal.</returns>
    public static WorkerJournal Open(JournalStore store, int swPid, DateTimeOffset swStart, IWorkerLog log, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(time);

        JournalDocument? existing;
        try
        {
            existing = store.Load();
        }
        catch (JournalCorruptException ex)
        {
            // Never guess what it held, and never destroy it: keep it beside for a person to read.
            var aside = Path.ChangeExtension(store.Path, null) + ".corrupt-" + time.GetUtcNow().ToString("yyyyMMddTHHmmssfff", CultureInfo.InvariantCulture) + ".json";
            File.Move(store.Path, aside);
            log.Event("journal.corrupt", $"{ex.Message} Moved to '{aside}'.");
            existing = null;
        }

        if (existing is null)
            return new WorkerJournal(store, JournalDocument.Empty(swPid, swStart));

        if (!existing.IsFor(swPid, swStart))
        {
            if (existing.Entries.Count > 0)
                log.Event("journal.dropped", $"{existing.Entries.Count} entries for SolidWorks PID {existing.SwPid} started {existing.SwStart:O}, another instance, are dropped.");
            return new WorkerJournal(store, JournalDocument.Empty(swPid, swStart));
        }

        if (existing.Entries.Count > 0)
            log.Event("journal.pending", $"{existing.Entries.Count} entries left by an earlier worker for this instance ({string.Join(", ", existing.Entries.Select(e => e.GetType().Name))}); kept, since replay waits for spike 1.");
        return new WorkerJournal(store, existing);
    }

    /// <inheritdoc/>
    public void Append(IReadOnlyList<JournalEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
            return;
        var next = _document;
        foreach (var entry in entries)
            next = next.WithEntry(entry);
        _store.Save(next);
        _document = next;
    }

    /// <inheritdoc/>
    public void Remove(IReadOnlyCollection<string> entryIds)
    {
        ArgumentNullException.ThrowIfNull(entryIds);
        if (!_document.Entries.Any(e => entryIds.Contains(e.Id)))
            return;
        var next = _document with { Entries = [.. _document.Entries.Where(e => !entryIds.Contains(e.Id))] };
        _store.Save(next);
        _document = next;
    }
}
