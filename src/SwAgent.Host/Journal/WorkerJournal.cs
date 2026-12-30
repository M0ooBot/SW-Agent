using System.Globalization;
using System.Text.Json;
using SwAgent.Core.Journal;
using SwAgent.Core.Processes;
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

    /// <summary>Atomically replaces the entry with the same ID.</summary>
    void Replace(JournalEntry entry);

    /// <summary>Gets the current persisted record for a previously scoped hidden open.</summary>
    HiddenOpenEntry? FindHiddenOpen(string id) => null;

    IReadOnlyList<string> HiddenOpenExclusions(string id) => [];
    void SaveHiddenOpenExclusions(string id, IEnumerable<string> paths) { }
    void ClearHiddenOpenExclusions(string id) { }
}

/// <summary>
/// The slot's journal file (<c>journal\&lt;slot&gt;.json</c>) as one attached SolidWorks (process id and start time) writes it, over
/// <see cref="JournalStore"/>: this instance's entries are added and removed; other instances'
/// entries are kept as they are while their instance runs, and dropped once it does not
/// (DESIGN.md §7.5), except their user preference entries, which outlive their instance and are taken
/// over by the one opened when it is of the same SolidWorks major (each major keeps its own preferences),
/// to be replayed there; otherwise they wait for one (SPEC/02 §7.2). Used on the STA thread only.
/// </summary>
/// <remarks>
/// Opening one keeps the entries an earlier worker left for this instance and logs them; the
/// worker replays them (<see cref="JournalReplayer{TDoc}"/>) before it reports ready, or at a later
/// attach to that instance. Each kind of state has a <c>Before…</c> (write the entry, then change the
/// state) and <c>Restored…</c> (the state is back: remove the entry) pair (SPEC/02 §7.2); later
/// <c>Kit</c> code calls them, and in Phase B the Debug test jobs do.
/// </remarks>
internal sealed class WorkerJournal : IWorkerJournal
{
    private readonly JournalStore _store;
    private readonly int _swPid;
    private readonly DateTimeOffset _swStart;
    private readonly int? _swMajor;
    private readonly TimeProvider _time;

    /// <summary>The worker log the journal was opened with, for scopes that record what they could not restore.</summary>
    internal IWorkerLog? Log { get; private init; }
    private JournalDocument _document;

    private WorkerJournal(JournalStore store, int swPid, DateTimeOffset swStart, int? swMajor, JournalDocument document, TimeProvider time)
    {
        _store = store;
        _swPid = swPid;
        _swStart = swStart;
        _swMajor = swMajor;
        _document = document;
        _time = time;
    }

    /// <summary>This instance's entries now in the journal, oldest first.</summary>
    public IReadOnlyList<JournalEntry> Entries => _document.EntriesFor(_swPid, _swStart);

    /// <summary>Opens the journal for one SolidWorks instance.</summary>
    /// <param name="store">The journal file.</param>
    /// <param name="swPid">The instance's process id.</param>
    /// <param name="swStart">The instance's start time.</param>
    /// <param name="isRunning">Whether the process with that id and start time still runs (null: cannot tell); null asks Windows.</param>
    /// <param name="log">The worker log.</param>
    /// <param name="time">The clock, for naming a journal set aside.</param>
    /// <param name="unknownReported">Instances whose state could not be told and were already logged (each is logged once per worker).</param>
    /// <param name="swMajor">The instance's SolidWorks major revision (recorded in its section; picks the preference entries it takes over); null when unknown, which takes over none.</param>
    /// <returns>The journal.</returns>
    public static WorkerJournal Open(
        JournalStore store,
        int swPid,
        DateTimeOffset swStart,
        Func<int, DateTimeOffset, bool?>? isRunning,
        IWorkerLog log,
        TimeProvider time,
        ISet<(int Pid, DateTimeOffset Start)>? unknownReported = null,
        int? swMajor = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(time);
        isRunning ??= IsRunning;

        unknownReported ??= new HashSet<(int, DateTimeOffset)>();
        JournalDocument? existing;
        try
        {
            existing = store.Load();
        }
        catch (JournalVersionException ex)
        {
            // Another build's format: not damage. Kept beside, never read as this format.
            var aside = SetAside(store, ex.Version < JournalDocument.CurrentVersion ? "older" : "newer", time);
            log.Event("journal.otherFormat", $"{(ex.Version < JournalDocument.CurrentVersion ? "older" : "newer")} journal format (version {ex.Version}; this worker writes {JournalDocument.CurrentVersion}) moved aside to '{aside}'");
            existing = null;
        }
        catch (JournalCorruptException ex)
        {
            // Never guess what it held, and never destroy it: keep it beside for a person to read.
            var aside = SetAside(store, "corrupt", time);
            log.Event("journal.corrupt", $"{ex.Message} Moved to '{aside}'.");
            existing = null;
        }

        var document = existing ?? JournalDocument.Empty;
        var adopted = new List<JournalEntry>();
        var kept = new List<JournalInstance>();
        var waiting = new List<JournalInstance>();
        foreach (var section in document.Instances)
        {
            if (section.IsFor(swPid, swStart))
            {
                kept.Add(section);
                continue;
            }
            switch (isRunning(section.SwPid, section.SwStart))
            {
                case false:
                    // User preferences belong to the Windows user and the SolidWorks major, not to that
                    // SolidWorks (SPEC/02 §7.2): its preference entries outlive it and are replayed on this
                    // instance when it is of the same major, else kept for one that is; the rest went with it.
                    var preferences = section.Entries.OfType<PreferenceEntry>().ToList<JournalEntry>();
                    if (section.Entries.Count > preferences.Count)
                        log.Event("journal.dropped", $"{section.Entries.Count - preferences.Count} entries for SolidWorks PID {section.SwPid} started {section.SwStart:O}, which no longer runs");
                    if (preferences.Count == 0)
                        break;
                    if (swMajor is { } major && section.SwMajor == major)
                    {
                        // A snippet's entry is only read and reported from here on: the user may have chosen since.
                        adopted.AddRange(preferences.Select(entry =>
                            entry is PreferenceEntry { Watch: true } watched ? watched with { Orphaned = true } : entry));
                        log.Event("journal.preferencesAdopted", $"{preferences.Count} user preference entries of SolidWorks PID {section.SwPid} started {section.SwStart:O} (major {major}), which no longer runs, are kept and replayed on SolidWorks PID {swPid}");
                        break;
                    }
                    var rest = section with { Entries = preferences };
                    kept.Add(rest);
                    waiting.Add(rest);
                    log.Event("journal.preferencesWaiting", $"{preferences.Count} user preference entries of SolidWorks PID {section.SwPid} started {section.SwStart:O} (major {Major(section.SwMajor)}), which no longer runs, are kept for a SolidWorks of that major; SolidWorks PID {swPid} is major {Major(swMajor)}");
                    break;
                case null:
                    if (unknownReported.Add((section.SwPid, section.SwStart)))
                        log.Event("journal.instanceUnknown", $"PID {section.SwPid} runs but its start time cannot be read (elevated?); its {section.Entries.Count} entries are kept");
                    kept.Add(section);
                    break;
                default:
                    kept.Add(section);
                    break;
            }
        }
        document = document with { Instances = kept };
        if (adopted.Count > 0)
            document = WithAdopted(document, swPid, swStart, swMajor, adopted);
        foreach (var other in document.Instances.Where(i => !i.IsFor(swPid, swStart) && !waiting.Contains(i) && !unknownReported.Contains((i.SwPid, i.SwStart))))
            log.Event("journal.otherInstance", $"{other.Entries.Count} entries for SolidWorks PID {other.SwPid} started {other.SwStart:O}, still running, are kept for it");

        var pending = document.EntriesFor(swPid, swStart);
        if (pending.Count > 0)
            log.Event("journal.pending", $"{pending.Count} entries left by an earlier worker for this instance ({string.Join(", ", pending.Select(e => e.GetType().Name))}); kept for the replay");
        return new WorkerJournal(store, swPid, swStart, swMajor, document, time) { Log = log };
    }

    private static string Major(int? major) => major?.ToString(CultureInfo.InvariantCulture) ?? "unknown";

    internal PendingNeutralImportEntry BeforeNeutralImport(string source, string expectedTitle) =>
        Write(new PendingNeutralImportEntry(JournalEntry.NewId(), _time.GetUtcNow(), source, expectedTitle));

    /// <summary>Records a graphics or FeatureManager setting about to be turned off on a document.</summary>
    /// <param name="doc">The document's path, or its title when it was never saved.</param>
    /// <param name="target">The setting.</param>
    /// <param name="old">Its values now (one per model view for <see cref="GraphicsTarget.View"/>).</param>
    /// <returns>The entry, for <see cref="Restored"/>.</returns>
    /// <exception cref="IOException">The journal could not be written; change nothing.</exception>
    public GraphicsEntry BeforeGraphics(string doc, GraphicsTarget target, IReadOnlyList<bool> old) =>
        Write(new GraphicsEntry(JournalEntry.NewId(), _time.GetUtcNow(), doc, target, [.. old]));

    /// <summary>Records <c>CommandInProgress</c> about to be set.</summary>
    /// <param name="old">Its value now.</param>
    /// <returns>The entry, for <see cref="Restored"/>.</returns>
    /// <exception cref="IOException">The journal could not be written; change nothing.</exception>
    public CommandInProgressEntry BeforeCommandInProgress(bool old) =>
        Write(new CommandInProgressEntry(JournalEntry.NewId(), _time.GetUtcNow(), old));

    /// <summary>Records a user preference about to be changed.</summary>
    /// <param name="type">Its type.</param>
    /// <param name="preference">Its id.</param>
    /// <param name="old">Its value now.</param>
    /// <param name="left">The value SW-Agent is about to leave it at, when it knows it.</param>
    /// <returns>The entry, for <see cref="Restored"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="old"/> is not a value of <paramref name="type"/>.</exception>
    /// <exception cref="IOException">The journal could not be written; change nothing.</exception>
    public PreferenceEntry BeforePreference(PreferenceType type, int preference, JsonElement old, JsonElement? left = null)
    {
        if (!PreferenceEntry.IsValueOf(type, old))
            throw new ArgumentException($"{old.GetRawText()} is not a {type} preference value.", nameof(old));
        return Write(new PreferenceEntry(JournalEntry.NewId(), _time.GetUtcNow(), type, preference, old.Clone(),
            Says: WatchedOptions.Says(type, preference, old), Left: left?.Clone()));
    }

    /// <summary>Records the watched options before a snippet, in one write.</summary>
    /// <param name="values">Each option's type, id and value now.</param>
    /// <returns>The entries, to remove once the snippet has been compared.</returns>
    /// <exception cref="IOException">The journal could not be written.</exception>
    public PreferenceEntry[] BeforeSnippetOptions(IReadOnlyList<(PreferenceType Type, int Id, JsonElement Value)> values)
    {
        var at = _time.GetUtcNow();
        PreferenceEntry[] entries = [.. values.Select(value => new PreferenceEntry(JournalEntry.NewId(), at, value.Type, value.Id,
            value.Value.Clone(), Watch: true, Says: WatchedOptions.Says(value.Type, value.Id, value.Value)))];
        Append(entries);
        return entries;
    }

    /// <summary>Marks preference entries whose restore failed, keeping their order.</summary>
    /// <param name="ids">The entries.</param>
    /// <param name="left">The value SW-Agent left, for the entries where it is now known.</param>
    /// <exception cref="IOException">The journal could not be written.</exception>
    public void MarkOwed(IReadOnlyCollection<string> ids, IReadOnlyDictionary<string, JsonElement>? left = null)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var next = _document with
        {
            Instances = [.. _document.Instances.Select(section => section.IsFor(_swPid, _swStart)
                ? section with
                {
                    Entries = [.. section.Entries.Select(entry =>
                        entry is PreferenceEntry preference && ids.Contains(preference.Id)
                            ? preference with
                            {
                                Owed = true,
                                Left = left is not null && left.TryGetValue(preference.Id, out var value) ? value.Clone() : preference.Left,
                            }
                            : entry)],
                }
                : section)],
        };
        _store.Save(next);
        _document = next;
    }

    /// <summary>The state an entry describes is back as it was: the entry goes.</summary>
    /// <param name="entry">The entry a <c>Before…</c> call returned.</param>
    /// <exception cref="IOException">The journal could not be written (the entry stays, and replay sets the state again, which is harmless).</exception>
    public void Restored(JournalEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        Remove([entry.Id]);
    }

    private T Write<T>(T entry)
        where T : JournalEntry
    {
        Append([entry]);
        return entry;
    }

    /// <inheritdoc/>
    public void Append(IReadOnlyList<JournalEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
            return;
        var next = _document;
        foreach (var entry in entries)
            next = next.WithEntry(_swPid, _swStart, entry, _swMajor);
        _store.Save(next);
        _document = next;
    }

    public HiddenOpenEntry? FindHiddenOpen(string id) => Entries.OfType<HiddenOpenEntry>().FirstOrDefault(entry => entry.Id == id);

    public IReadOnlyList<string> HiddenOpenExclusions(string id) => _store.HiddenOpenExclusions(id);
    public void SaveHiddenOpenExclusions(string id, IEnumerable<string> paths) => _store.SaveHiddenOpenExclusions(id, paths);
    public void ClearHiddenOpenExclusions(string id) => _store.ClearHiddenOpenExclusions(id);

    /// <inheritdoc/>
    public void Replace(JournalEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var next = _document.WithoutEntries(_swPid, _swStart, [entry.Id]).WithEntry(_swPid, _swStart, entry, _swMajor);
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

    // The adopted entries are merged into the instance's own by time, the own keeping their order: replay
    // sets a preference back to its oldest entry's value, which is the user's.
    private static JournalDocument WithAdopted(JournalDocument document, int swPid, DateTimeOffset swStart, int? swMajor, List<JournalEntry> adopted)
    {
        var own = document.EntriesFor(swPid, swStart);
        var older = adopted.OrderBy(e => e.At).ToList();
        var merged = new List<JournalEntry>(own.Count + older.Count);
        var next = 0;
        foreach (var entry in own)
        {
            while (next < older.Count && older[next].At <= entry.At)
                merged.Add(older[next++]);
            merged.Add(entry);
        }
        merged.AddRange(older.Skip(next));

        var result = document.WithoutEntries(swPid, swStart, [.. own.Select(e => e.Id)]);
        foreach (var entry in merged)
            result = result.WithEntry(swPid, swStart, entry, swMajor);
        return result;
    }

    private static string SetAside(JournalStore store, string why, TimeProvider time)
    {
        var aside = Path.ChangeExtension(store.Path, null) + "." + why + "-" + time.GetUtcNow().ToString("yyyyMMddTHHmmssfff", CultureInfo.InvariantCulture) + ".json";
        File.Move(store.Path, aside);
        return aside;
    }

    /// <summary>Whether the process with that id and start time runs (<see cref="ProcessIdentity.IsRunning"/>).</summary>
    internal static bool? IsRunning(int pid, DateTimeOffset start) => ProcessIdentity.IsRunning(pid, start);
}
