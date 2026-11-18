using System.ComponentModel;
using System.Diagnostics;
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
/// <c>journal.json</c> as one attached SolidWorks (process id and start time) writes it, over
/// <see cref="JournalStore"/>: this instance's entries are added and removed; other instances'
/// entries are kept as they are while their instance runs, and dropped once it does not
/// (DESIGN.md §7.5). Used on the STA thread only.
/// </summary>
/// <remarks>
/// Replaying a journal is gated on spike 1 (SPEC/01 gate) and not built yet. Opening one keeps
/// entries an earlier worker left for this instance (a later replay needs them) and logs them.
/// </remarks>
internal sealed class WorkerJournal : IWorkerJournal
{
    private readonly JournalStore _store;
    private readonly int _swPid;
    private readonly DateTimeOffset _swStart;
    private JournalDocument _document;

    private WorkerJournal(JournalStore store, int swPid, DateTimeOffset swStart, JournalDocument document)
    {
        _store = store;
        _swPid = swPid;
        _swStart = swStart;
        _document = document;
    }

    /// <summary>This instance's entries now in the journal, oldest first.</summary>
    public IReadOnlyList<JournalEntry> Entries => _document.EntriesFor(_swPid, _swStart);

    /// <summary>Opens the journal for one SolidWorks instance.</summary>
    /// <param name="store">The journal file.</param>
    /// <param name="swPid">The instance's process id.</param>
    /// <param name="swStart">The instance's start time.</param>
    /// <param name="isRunning">Whether the process with that id and start time still runs; null asks Windows.</param>
    /// <param name="log">The worker log.</param>
    /// <param name="time">The clock, for naming a corrupt journal set aside.</param>
    /// <returns>The journal.</returns>
    public static WorkerJournal Open(
        JournalStore store, int swPid, DateTimeOffset swStart, Func<int, DateTimeOffset, bool>? isRunning, IWorkerLog log, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(time);
        isRunning ??= IsRunning;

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

        var document = existing ?? JournalDocument.Empty;
        document = document.WithoutInstances(section =>
        {
            if (section.IsFor(swPid, swStart) || isRunning(section.SwPid, section.SwStart))
                return false;
            log.Event("journal.dropped", $"{section.Entries.Count} entries for SolidWorks PID {section.SwPid} started {section.SwStart:O}, which no longer runs");
            return true;
        });
        foreach (var other in document.Instances.Where(i => !i.IsFor(swPid, swStart)))
            log.Event("journal.otherInstance", $"{other.Entries.Count} entries for SolidWorks PID {other.SwPid} started {other.SwStart:O}, still running, are kept for it");

        var pending = document.EntriesFor(swPid, swStart);
        if (pending.Count > 0)
            log.Event("journal.pending", $"{pending.Count} entries left by an earlier worker for this instance ({string.Join(", ", pending.Select(e => e.GetType().Name))}); kept, since replay waits for spike 1.");
        return new WorkerJournal(store, swPid, swStart, document);
    }

    /// <inheritdoc/>
    public void Append(IReadOnlyList<JournalEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
            return;
        var next = _document;
        foreach (var entry in entries)
            next = next.WithEntry(_swPid, _swStart, entry);
        _store.Save(next);
        _document = next;
    }

    /// <inheritdoc/>
    public void Remove(IReadOnlyCollection<string> entryIds)
    {
        ArgumentNullException.ThrowIfNull(entryIds);
        var next = _document.WithoutEntries(_swPid, _swStart, entryIds);
        if (ReferenceEquals(next, _document))
            return;
        _store.Save(next);
        _document = next;
    }

    /// <summary>
    /// Whether the process with that id and start time runs. Only "no such process" or a different
    /// start time count as gone: a process whose start time cannot be read (elevated) may be it.
    /// </summary>
    internal static bool IsRunning(int pid, DateTimeOffset start)
    {
        Process process;
        try
        {
            process = Process.GetProcessById(pid);
        }
        catch (ArgumentException)
        {
            return false;
        }
        using (process)
        {
            try
            {
                return new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero) == start;
            }
            catch (InvalidOperationException)
            {
                return false; // exited meanwhile
            }
            catch (Win32Exception)
            {
                return true; // not readable: unknown is kept
            }
        }
    }
}
