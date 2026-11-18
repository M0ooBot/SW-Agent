using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Journal;
using SwAgent.Host.Connection;
using SwAgent.Host.Journal;
using SwAgent.Host.Logging;
using SwAgent.Internal;

namespace SwAgent.Host.Documents;

/// <summary>How one close of the worker's own document ended.</summary>
internal enum CloseOutcome
{
    /// <summary>It is closed.</summary>
    Closed,

    /// <summary>It became visible: the user's now, so it was not closed.</summary>
    TakenByUser,

    /// <summary>A visible document holds it: that document's, the user's, so it was not closed.</summary>
    HeldByVisible,

    /// <summary>SolidWorks would not close it.</summary>
    StillOpen,
}

/// <summary>What replaying one hidden open did (<see cref="HiddenDoc{TDoc}.Replay"/>).</summary>
/// <param name="StillOpen">The open's own documents that would not close.</param>
/// <param name="TooOld">The entry was too old to sweep: reported and dropped.</param>
internal sealed record ReplayedOpen(IReadOnlyList<string> StillOpen, bool TooOld);

/// <summary>What <see cref="HiddenDoc{TDoc}"/> reports while it works, and the Debug-only open delay.</summary>
/// <param name="OnOpening">Called with true just before the open and false when it has returned (the job's <c>opening-document</c> phase).</param>
/// <param name="TestDelayOpen">
/// Debug builds, <c>--test-delay-open</c>: how long to hold each open once <c>OpenDoc6</c> has returned,
/// before visibility is set back, so a kill lands inside the open and leaves what spike 1 found a
/// killed hidden open leaves: the document loaded invisible and <c>DocumentVisible</c> off.
/// </param>
internal sealed record HiddenDocOptions(Action<bool>? OnOpening = null, TimeSpan TestDelayOpen = default);

/// <summary>
/// Opens a closed document hidden and read-only, runs one piece of work on it, and closes what the
/// open brought in (DESIGN.md §8.3). Ported from SW File Manager's <c>HiddenDoc</c>, with the journal
/// (SPEC/01 §6): every <c>DocumentVisible</c> toggle and the open are written to the journal before
/// they happen, and removed once undone, so a killed worker's successor can undo them. STA thread only.
/// </summary>
/// <remarks>
/// <para><b>A document is closed only if it is provably the worker's own</b> (SPEC/01 §4, §6): it
/// appeared during this call, it is invisible, and no visible document holds it, the same rule as
/// the journal's replay. A document open before the call (matched by file name, since SolidWorks
/// holds one document per file name) or that became visible is the user's and is left alone. One
/// that appeared during the call but a visible document holds (its component or a view's model)
/// belongs to that document's lifecycle, the user's: it is logged, not closed, and not counted as
/// the worker's. Every close is checked against the open documents as listed at that moment: a
/// target that has become visible is not closed (it is the user's now); the close asks SolidWorks by
/// the document's exact path, then by its title as listed, never by a name that any visible document
/// or any document not being closed could answer to (its path, title, file name or name without
/// extension), and it counts as done only when the listing no longer has the document.</para>
/// <para>Order: set back any visibility default an earlier call could not; retry closing the worker's
/// own earlier leftovers; refuse when a document with the
/// same file name is open; journal a <see cref="DocumentVisibleEntry"/> for each type still visible
/// (one write); hide those types; journal a <see cref="HiddenOpenEntry"/>; open; restore visibility at
/// once and remove its entries (the window in which the user's own opens would come up hidden lasts
/// only as long as the open); run the work; release the document; sweep, newest first until a pass
/// closes nothing; remove the open's entry.</para>
/// <para>Documents of the worker's own left open are kept in <see cref="LeftoverDocuments"/> with their
/// open's journal entry (so they are never mistaken for the user's, and a replay can close them),
/// also when the read failed for another reason, and a read that otherwise succeeded fails with
/// <see cref="HiddenDocumentsLeftOpenException"/>: results have no warning field (DESIGN.md §10.1),
/// and a read that leaves SolidWorks changed must not pass as clean.</para>
/// <para>A visibility default that cannot be set back stays in the journal and in
/// <see cref="UnrestoredVisibility"/>: the next call sets it back first, and takes the value to set back
/// from the entry, not from the live setting (the worker's own "off"). The read that could not set it
/// back fails with <see cref="VisibilityNotRestoredException"/>.</para>
/// <para>Other changes from SW File Manager: failures throw (the work's own exception passes through
/// unchanged) instead of returning a result, so a job can tell a lost SolidWorks from a refused call;
/// a type already hidden is left alone.</para>
/// </remarks>
/// <typeparam name="TDoc">The document type (<c>ModelDoc2</c>).</typeparam>
internal sealed class HiddenDoc<TDoc>
    where TDoc : class
{
    private const int MaxSweepPasses = 8;

    private readonly IHiddenDocHost<TDoc> _host;
    private readonly IWorkerJournal _journal;
    private readonly LeftoverDocuments _leftovers;
    private readonly UnrestoredVisibility _unrestored;
    private readonly VisibilityRestorer _restorer;
    private readonly IWorkerLog _log;
    private readonly TimeProvider _time;
    private readonly HiddenDocOptions _options;
    private readonly HashSet<string> _noted = new(StringComparer.OrdinalIgnoreCase);

    public HiddenDoc(
        IHiddenDocHost<TDoc> host,
        IWorkerJournal journal,
        LeftoverDocuments leftovers,
        UnrestoredVisibility unrestored,
        IWorkerLog log,
        TimeProvider time,
        HiddenDocOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(leftovers);
        ArgumentNullException.ThrowIfNull(unrestored);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(time);
        _host = host;
        _journal = journal;
        _leftovers = leftovers;
        _unrestored = unrestored;
        _log = log;
        _time = time;
        _options = options ?? new HiddenDocOptions();
        _restorer = new VisibilityRestorer(host.SetDocumentVisible, journal, unrestored, log, "hidden");
    }

    /// <summary>Runs <paramref name="work"/> on <paramref name="path"/> opened hidden and read-only, then closes what the call opened.</summary>
    /// <typeparam name="T">The work's result: plain data, never a COM object.</typeparam>
    /// <param name="path">The document's Windows path; no document with its file name may be open.</param>
    /// <param name="work">The work.</param>
    /// <param name="cancel">Checked before the open and before the work.</param>
    /// <returns>What the work returned.</returns>
    /// <exception cref="KitArgumentException">Not a SolidWorks document.</exception>
    /// <exception cref="DocumentNameConflictException">A document with the same file name is open.</exception>
    /// <exception cref="DocumentOpenException">SolidWorks could not open it.</exception>
    /// <exception cref="HiddenDocumentsLeftOpenException">The work succeeded but documents the call opened would not close.</exception>
    /// <exception cref="VisibilityNotRestoredException">A visibility default could not be set back.</exception>
    /// <exception cref="IOException">The journal could not be written.</exception>
    public T With<T>(string path, Func<TDoc, T> work, CancellationToken cancel)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(work);
        var type = DocTypes.ToSolidWorks(DocTypes.FromPath(path));
        if (type == DocTypes.SwNone)
            throw new KitArgumentException($"'{path}' is not a SolidWorks part, assembly or drawing.", nameof(path));
        cancel.ThrowIfCancellationRequested();

        if (_unrestored.Any)
            RetryUnrestored();
        if (_leftovers.Any)
            RetryLeftovers();

        var before = _host.OpenDocuments();
        var earlier = _leftovers.Paths;
        if (before.Where(d => SameFileName(d, path)).Select(d => (OpenDocument?)d).FirstOrDefault() is { } conflict)
            throw new DocumentNameConflictException(path, conflict.Path.Length > 0 ? conflict.Path : conflict.Title, earlier.Contains(conflict.Path));
        var users = before.Where(d => !earlier.Contains(d.Path)).ToList();
        var userNames = FileNames(users);

        // Hide every document type, not just this one's: an in-context part drags its context
        // assembly in, and a drawing its models; each would otherwise open in a window.
        // A type an earlier call could not set back keeps its entry: its old value is the entry's,
        // since the live setting is the worker's own "off".
        var hide = new List<DocumentVisibleEntry>(DocTypes.SolidWorksTypes.Count);
        var fresh = new List<DocumentVisibleEntry>(DocTypes.SolidWorksTypes.Count);
        foreach (var t in DocTypes.SolidWorksTypes)
        {
            if (_unrestored.For(t) is { } outstanding)
            {
                hide.Add(outstanding);
            }
            else if (ReadVisible(t))
            {
                var entry = new DocumentVisibleEntry(JournalEntry.NewId(), _time.GetUtcNow(), t, Old: true);
                hide.Add(entry);
                fresh.Add(entry);
            }
        }
        _journal.Append(fresh); // write-ahead: nothing has changed if this throws

        var openEntry = new HiddenOpenEntry(JournalEntry.NewId(), _time.GetUtcNow(), path, [.. users.Where(d => d.Path.Length > 0).Select(d => d.Path)]);
        TDoc? document = null;
        Exception? failure = null;
        T result = default!;
#pragma warning disable CA1031 // Every failure is kept and rethrown below, after the cleanup it needs.
        try
        {
            foreach (var entry in hide)
                _host.SetDocumentVisible(false, entry.Type);
            _journal.Append([openEntry]);
            cancel.ThrowIfCancellationRequested();
            document = Open(path, type, cancel, out var alreadyOpen);
            if (alreadyOpen)
            {
                // Checked against above, so a race with the user: the document is theirs. Its file
                // name joins the user's, so no sweep ever takes it for the call's own.
                userNames.Add(Path.GetFileName(path));
                if (Path.GetFileName(_host.PathOf(document)) is { Length: > 0 } reported)
                    userNames.Add(reported);
                _log.Event("hidden.alreadyOpen", $"'{path}' was already open; it is read but never closed");
            }
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        // From here to the cleanup nothing may escape: whatever happens, the cleanup runs.
        try
        {
            // The window ends as soon as the open returns, whatever it returned. Visibility left off
            // is reported over anything else (it outlasts the call), unless SolidWorks is gone.
            if (RestoreVisibility(hide) is { } restoreFailure)
                failure = ComErrors.IsDisconnect(restoreFailure) ? failure ?? restoreFailure : new VisibilityNotRestoredException(path, restoreFailure, failure);

            if (failure is null)
            {
                cancel.ThrowIfCancellationRequested();
                result = work(document!);
            }
        }
        catch (Exception ex)
        {
            failure ??= ex;
        }
#pragma warning restore CA1031

        var left = Cleanup(document, path, userNames, earlier, openEntry, failure);
        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
        if (left.Count > 0)
            throw new HiddenDocumentsLeftOpenException(path, left);
        return result;
    }

    /// <summary>
    /// Replays one <see cref="HiddenOpenEntry"/> an earlier worker left (SPEC/01 §6, DESIGN.md §7.5).
    /// Only that open's own documents (<paramref name="scope"/>: the file it opened and its file-level
    /// dependencies) are closed, each only while it is invisible, not open before the open (by file
    /// name) and held by no visible document; closed with <c>QuitDoc</c>, newest first until a pass
    /// closes nothing, every wrapper released at once. An entry older than <paramref name="maxAge"/> is
    /// dropped, not swept: what was open then says too little about what is open now. The entry leaves
    /// the journal when nothing of its open is left; otherwise what is left is recorded as the worker's
    /// own (a later hidden read tries it again first and never counts it as the user's), and the entry
    /// stays. Documents outside every open's scope are the caller's to report (<see cref="Strays"/>).
    /// </summary>
    /// <param name="entry">The journal entry.</param>
    /// <param name="maxAge">How old an entry may be and still be swept.</param>
    /// <param name="scope">The open's own documents (full paths).</param>
    /// <returns>What is still open of that open, and whether the entry was too old.</returns>
    /// <exception cref="IOException">The journal could not be written (the documents may be closed; the entry stays).</exception>
    public ReplayedOpen Replay(HiddenOpenEntry entry, TimeSpan maxAge, IReadOnlySet<string> scope)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(scope);
        if (_time.GetUtcNow() - entry.At > maxAge)
        {
            _leftovers.Remove(entry.Id);
            _journal.Remove([entry.Id]);
            _log.Event("replay.tooOld", $"the open of '{entry.Path}' (entry {entry.Id}, {entry.At:O}) is older than {maxAge.TotalHours:0} h: not swept, its documents left as they are; the entry is dropped");
            return new ReplayedOpen([], TooOld: true);
        }

        var left = Sweep(FileNames(entry.OpenBefore), new HashSet<string>(StringComparer.OrdinalIgnoreCase), scope);
        if (left.Count > 0)
        {
            _leftovers.Add(entry.Id, left);
            _log.Event("replay.leftOpen", $"the open of '{entry.Path}' (entry {entry.Id}): {string.Join(", ", left)} would not close; the entry stays");
            return new ReplayedOpen(left, TooOld: false);
        }
        _leftovers.Remove(entry.Id);
        _journal.Remove([entry.Id]);
        _log.Event("replay.openClosed", $"the open of '{entry.Path}' (entry {entry.Id}) left nothing open");
        return new ReplayedOpen([], TooOld: false);
    }

    /// <summary>
    /// After a replay pass: the documents that look stray (invisible, with a path, not open before any
    /// of the replayed opens by file name, held by no visible document) but that no replayed open can
    /// account for and that are not the worker's own leftovers. Reported, never closed.
    /// </summary>
    /// <param name="accountedFor">Every replayed open's scope (full paths).</param>
    /// <param name="openBefore">What was open before each replayed open (full paths; compared by file name).</param>
    /// <returns>The paths, in SolidWorks' order.</returns>
    public IReadOnlyList<string> Strays(IReadOnlySet<string> accountedFor, IEnumerable<string> openBefore)
    {
        ArgumentNullException.ThrowIfNull(accountedFor);
        var userNames = FileNames(openBefore);
        var own = _leftovers.Paths;
        var listing = _host.OpenDocuments();
        var candidates = listing
            .Where(d => d.Path.Length > 0 && !d.Visible && !userNames.Contains(Path.GetFileName(d.Path)) && !accountedFor.Contains(d.Path) && !own.Contains(d.Path))
            .ToList();
        if (candidates.Count == 0)
            return [];
        var holders = new HolderSnapshot(this, listing).For(listing);
        return [.. candidates.Where(d => !holders.ContainsKey(Path.GetFileName(d.Path))).Select(d => d.Path)];
    }

    private bool ReadVisible(int type)
    {
        try
        {
            return _host.GetDocumentVisible(type);
        }
        catch (COMException ex) when (!ComErrors.IsDisconnect(ex.HResult))
        {
            // As SW File Manager: unknown counts as visible, SolidWorks' default, which is what
            // the restore then sets.
            _log.Event("hidden.visibleUnreadable", $"type={type} {ComErrors.Hex(ex.HResult)}");
            return true;
        }
    }

    private TDoc Open(string path, int type, CancellationToken cancel, out bool alreadyOpen)
    {
        _options.OnOpening?.Invoke(true);
        try
        {
            var document = _host.Open(path, type, out var errors, out var warnings);
            alreadyOpen = (warnings & (int)swFileLoadWarning_e.swFileLoadWarning_AlreadyOpen) != 0;
            _log.Event("hidden.open", $"'{path}' opened={document is not null} errors={errors} warnings={warnings}");
            if (_options.TestDelayOpen > TimeSpan.Zero)
            {
                // After the open, so the document is assigned and cleaned up as usual; a cancel only
                // shortens the hold (the caller checks the token once visibility is back).
                _log.Event("hidden.testDelayOpen", $"holding the open of '{path}' for {_options.TestDelayOpen.TotalSeconds:0.#} s");
                cancel.WaitHandle.WaitOne(_options.TestDelayOpen);
            }
            return document ?? throw new DocumentOpenException(path, errors, LoadErrors.Describe(errors));
        }
        finally
        {
            _options.OnOpening?.Invoke(false);
        }
    }

    /// <summary>
    /// Sets the visibility defaults back; a type not set back is kept outstanding, in the journal and
    /// in <see cref="UnrestoredVisibility"/>. Never throws: the first failure is returned.
    /// </summary>
    private Exception? RestoreVisibility(List<DocumentVisibleEntry> hidden) => _restorer.Restore(hidden);

    /// <summary>Sets back the visibility defaults an earlier call, or an earlier worker, left off.</summary>
    private void RetryUnrestored() => _restorer.RetryOutstanding();

    /// <summary>
    /// Releases the document and sweeps what the call opened; removes the open's journal entry when
    /// nothing of the call's own is left, else records what is left as the worker's own. That record
    /// is made whether or not the read failed, and even when the sweep itself fails; with a failure
    /// already in flight a cleanup failure is logged, never thrown over it.
    /// </summary>
    private List<string> Cleanup(TDoc? document, string path, HashSet<string> userNames, IReadOnlySet<string> earlier, HiddenOpenEntry openEntry, Exception? primary)
    {
        List<string> left;
        try
        {
            // Drop our own pointer first: SolidWorks will not close a document a client still holds.
            if (document is not null)
                _host.Release(document);
            left = Sweep(userNames, earlier);
            if (left.Count == 0)
            {
                _journal.Remove([openEntry.Id]);
                return [];
            }
        }
#pragma warning disable CA1031 // Rethrown when nothing else failed; otherwise the failure in flight wins.
        catch (Exception cleanupFailure)
#pragma warning restore CA1031
        {
            _log.Event("hidden.closeFailed", $"'{path}': {cleanupFailure.GetType().Name}: {cleanupFailure.Message}{(primary is null ? "" : $" (after {primary.GetType().Name})")}; the journal keeps the open");
            RecordWhatIsLeft(openEntry, userNames, earlier);
            if (primary is null)
                throw;
            return [];
        }

        _leftovers.Add(openEntry.Id, left);
        _log.Event("hidden.leftOpen", $"after '{path}': {string.Join(", ", left)} would not close; they stay open hidden, recorded as the worker's own, and the journal keeps the open");
        return left;
    }

    // After a failed sweep: what is still provably the call's own is recorded, if SolidWorks says.
    private void RecordWhatIsLeft(HiddenOpenEntry openEntry, HashSet<string> userNames, IReadOnlySet<string> earlier)
    {
        try
        {
            _leftovers.Add(openEntry.Id, Classify(_host.OpenDocuments(), userNames, earlier));
        }
        catch (Exception ex) when (ex is COMException or InvalidComObjectException)
        {
            _log.Event("hidden.leftoversUnknown", $"{ex.GetType().Name} {ComErrors.Hex(ex.HResult)}: what the open left is not known; the journal keeps the open");
        }
    }

    /// <summary>
    /// Closes the documents the call provably opened. One still held by another open document refuses
    /// to close, and which holds which is not known up front (an in-context part holds its context
    /// assembly, which holds the part's siblings), so sweep newest first until a pass closes nothing.
    /// If a pass closes nothing, wrappers not yet released are let go once and the sweep goes on.
    /// </summary>
    /// <returns>The call's own documents that would not close.</returns>
    private List<string> Sweep(HashSet<string> userNames, IReadOnlySet<string> earlier, IReadOnlySet<string>? scope = null)
    {
        var collected = false;
        for (var pass = 0; pass < MaxSweepPasses; pass++)
        {
            // What visible documents hold is read once a pass (it walks every visible assembly's
            // components) and again only when the visible documents change.
            var listing = _host.OpenDocuments();
            var holders = new HolderSnapshot(this, listing);
            var closable = Classify(listing, userNames, earlier, holders, scope);
            if (closable.Count == 0)
                return [];

            var mine = new HashSet<string>(closable, StringComparer.OrdinalIgnoreCase);
            var settled = closable.Count(p => CloseOne(p, mine, holders) != CloseOutcome.StillOpen);
            if (settled > 0)
                continue;
            if (!collected)
            {
                // Needs verification: whether a wrapper the work leaked is what holds them.
                _log.Event("hidden.collect", $"none of {string.Join(", ", closable.Select(Path.GetFileName))} closed; releasing unreferenced wrappers and sweeping again");
                _host.CollectReleasedWrappers();
                collected = true;
                continue;
            }
            break;
        }

        // What is left now, read afresh: the pass's own classification is stale once it has tried to
        // close (a document may have closed with another, or turned visible, meanwhile).
        var last = _host.OpenDocuments();
        return Classify(last, userNames, earlier, new HolderSnapshot(this, last), scope);
    }

    /// <summary>
    /// The call's own documents in a listing, newest first: saved, not the user's (by file name), not
    /// an earlier leftover, invisible, and held by no visible document. A visible one is the user's; one
    /// a visible document holds belongs to that document's lifecycle, the user's: both are left alone.
    /// </summary>
    private List<string> Classify(IReadOnlyList<OpenDocument> listing, HashSet<string> userNames, IReadOnlySet<string> earlier, HolderSnapshot? snapshot = null, IReadOnlySet<string>? scope = null)
    {
        var appeared = listing
            .Where(d => d.Path.Length > 0 && !userNames.Contains(Path.GetFileName(d.Path)) && !earlier.Contains(d.Path) && (scope is null || scope.Contains(d.Path)))
            .ToList();
        foreach (var visible in appeared.Where(d => d.Visible))
            Note(visible.Path, "hidden.skipVisible", "appeared during the call but is visible: the user's, left open");
        var invisible = appeared.Where(d => !d.Visible).ToList();
        if (invisible.Count == 0)
            return [];

        var holders = (snapshot ?? new HolderSnapshot(this, listing)).For(listing);
        var closable = new List<string>(invisible.Count);
        foreach (var doc in invisible)
        {
            if (holders.TryGetValue(Path.GetFileName(doc.Path), out var holder))
                Note(doc.Path, "hidden.heldByVisible", $"appeared during the call and the visible document '{holder}' holds it: that document's, the user's; left open, not the worker's");
            else
                closable.Add(doc.Path);
        }
        closable.Reverse();
        return closable;
    }

    /// <summary>
    /// Closes one of the worker's own documents without saving (<c>QuitDoc</c>: <c>CloseDoc</c> refuses
    /// a dirty document, and rebuilding a dependent dirties what it pulled in; every document reached
    /// here was opened by this worker, read-only). SolidWorks answers to the full path for a document
    /// opened by path, but to a title of its own choosing for one pulled in as a reference, so ask by
    /// path, then by its title. Each try reads the open documents afresh, and what visible documents
    /// hold whenever the visible documents differ from the snapshot's: a target that has become
    /// visible, or that a visible document now holds, is the user's and is not closed; the title comes
    /// from that listing; a name that any visible document, any document a visible one holds, or any
    /// document not being closed could answer to is never used
    /// (the user may have opened, shown or renamed documents meanwhile); and the close counts only
    /// when the listing no longer has the document.
    /// </summary>
    /// <param name="path">The document to close.</param>
    /// <param name="mine">The documents being closed; the names of every other listed document, of every visible one and of every held one are protected.</param>
    /// <param name="snapshot">What visible documents hold, read again only when the visible documents in a fresh listing differ.</param>
    private CloseOutcome CloseOne(string path, IReadOnlySet<string> mine, HolderSnapshot snapshot)
    {
        var listing = _host.OpenDocuments();
        foreach (var useTitle in new[] { false, true })
        {
            if (Find(listing, path) is not { } doc)
                return CloseOutcome.Closed;
            if (doc.Visible)
            {
                _log.Event("hidden.takenByUser", $"'{path}' is visible now: the user's, not closed");
                return CloseOutcome.TakenByUser;
            }
            var holders = snapshot.For(listing);
            if (holders.TryGetValue(Path.GetFileName(path), out var holder))
            {
                _log.Event("hidden.heldByVisible", $"'{path}' is held by the visible document '{holder}' now: that document's, the user's; not closed, not the worker's");
                return CloseOutcome.HeldByVisible;
            }
            var name = useTitle ? doc.Title : path;
            var protectedNames = ProtectedNames(listing.Where(d => d.Visible || !mine.Contains(d.Path) || holders.ContainsKey(Path.GetFileName(d.Path))));
            if (name.Length == 0 || AnswerKeys(name).Any(protectedNames.Contains))
                continue;
            _host.QuitDoc(name);
            listing = _host.OpenDocuments();
        }
        return Find(listing, path) is null ? CloseOutcome.Closed : CloseOutcome.StillOpen;
    }

    /// <summary>
    /// Tries again to close the worker's own leftovers from earlier calls. One that is gone, became
    /// visible, or that a visible document now holds is settled (the latter two are the user's now,
    /// and are not closed); an open whose leftovers are all settled loses its journal entry.
    /// </summary>
    private void RetryLeftovers()
    {
        var mine = _leftovers.Paths;
        var holders = new HolderSnapshot(this, _host.OpenDocuments());
        foreach (var (entryId, paths) in _leftovers.Entries)
        {
            var settled = new List<string>();
            foreach (var path in paths)
            {
                // CloseOne settles the rest: gone, visible (the user's) or held by a visible document.
                var outcome = CloseOne(path, mine, holders);
                if (outcome == CloseOutcome.Closed)
                    _log.Event("hidden.leftoverClosed", $"'{path}'");
                if (outcome != CloseOutcome.StillOpen)
                    settled.Add(path);
            }
            if (_leftovers.Forget(entryId, settled))
                _journal.Remove([entryId]);
        }
    }

    /// <summary>What visible documents hold in memory, by file name, with the holder's path.</summary>
    private Dictionary<string, string> HoldersByFileName()
    {
        var holders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (held, holder) in _host.ReferencedByVisibleDocuments())
        {
            if (Path.GetFileName(held) is { Length: > 0 } name)
                holders.TryAdd(name, holder);
        }
        return holders;
    }

    /// <summary>
    /// What visible documents hold, as read for one set of visible documents. Reading it walks every
    /// visible assembly's components across processes, so it is read once and read again only when a
    /// fresh listing shows other visible documents (one opened, shown or closed).
    /// </summary>
    private sealed class HolderSnapshot
    {
        private readonly HiddenDoc<TDoc> _owner;
        private HashSet<string> _visible;
        private Dictionary<string, string>? _holders;

        public HolderSnapshot(HiddenDoc<TDoc> owner, IReadOnlyList<OpenDocument> listing)
        {
            _owner = owner;
            _visible = VisibleOf(listing);
        }

        /// <summary>The holders by file name, read again first if the listing's visible documents differ.</summary>
        public Dictionary<string, string> For(IReadOnlyList<OpenDocument> listing)
        {
            var visible = VisibleOf(listing);
            if (_holders is null || !visible.SetEquals(_visible))
            {
                _holders = _owner.HoldersByFileName();
                _visible = visible;
            }
            return _holders;
        }

        private static HashSet<string> VisibleOf(IReadOnlyList<OpenDocument> listing) =>
            new(listing.Where(d => d.Visible).Select(d => d.Path.Length > 0 ? d.Path : "title:" + d.Title), StringComparer.OrdinalIgnoreCase);
    }

    private void Note(string path, string name, string what)
    {
        if (_noted.Add(name + "|" + path))
            _log.Event(name, $"'{path}' {what}");
    }

    private static OpenDocument? Find(IReadOnlyList<OpenDocument> listing, string path) =>
        listing.Where(d => d.Path.Equals(path, StringComparison.OrdinalIgnoreCase)).Select(d => (OpenDocument?)d).FirstOrDefault();

    private static bool SameFileName(OpenDocument doc, string path)
    {
        var name = Path.GetFileName(path);
        if (doc.Path.Length > 0)
            return Path.GetFileName(doc.Path).Equals(name, StringComparison.OrdinalIgnoreCase);
        return doc.Title.Equals(name, StringComparison.OrdinalIgnoreCase)
            || doc.Title.Equals(Path.GetFileNameWithoutExtension(path), StringComparison.OrdinalIgnoreCase);
    }

    private static HashSet<string> FileNames(IEnumerable<OpenDocument> docs) => FileNames(docs.Where(d => d.Path.Length > 0).Select(d => d.Path));

    private static HashSet<string> FileNames(IEnumerable<string> paths) =>
        new(paths.Where(p => p.Length > 0).Select(Path.GetFileName).OfType<string>(), StringComparer.OrdinalIgnoreCase);

    /// <summary>Every name a document could answer to: its path and title, and the file name and the name without extension of each.</summary>
    private static HashSet<string> ProtectedNames(IEnumerable<OpenDocument> docs) => new(
        docs.SelectMany(d => new[] { d.Path, d.Title })
            .Where(n => n.Length > 0)
            .SelectMany(n => new[] { n, Path.GetFileName(n), Path.GetFileNameWithoutExtension(n) })
            .Where(n => n.Length > 0),
        StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The names SolidWorks might match a close request against: a full path and its file name; for a
    /// bare title also the name without extension.
    /// </summary>
    private static string[] AnswerKeys(string name) => Path.IsPathFullyQualified(name)
        ? [name, Path.GetFileName(name)]
        : [name, Path.GetFileName(name), Path.GetFileNameWithoutExtension(name)];
}
