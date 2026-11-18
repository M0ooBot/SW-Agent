using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Journal;
using SwAgent.Host.Connection;
using SwAgent.Host.Journal;
using SwAgent.Host.Logging;
using SwAgent.Internal;

namespace SwAgent.Host.Documents;

/// <summary>What <see cref="HiddenDoc{TDoc}"/> reports while it works, and the Debug-only open delay.</summary>
/// <param name="OnOpening">Called with true just before the open and false when it has returned (the job's <c>opening-document</c> phase).</param>
/// <param name="TestDelayOpen">Debug builds, <c>--test-delay-open</c>: how long to hold each open after its journal entry is written, so a kill lands inside it.</param>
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
/// that appeared during the call but a visible document holds (its component or a view's model) is
/// not closed either, and counts as left open. Every close is checked against the open documents
/// as listed at that moment: it asks SolidWorks by the document's exact path, then by its title as
/// listed, never by a name another open document could answer to (its path, title, file name or
/// name without extension), and it counts as done only when the listing no longer has the document.</para>
/// <para>Order: retry closing the worker's own earlier leftovers; refuse when a document with the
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
    private readonly IWorkerLog _log;
    private readonly TimeProvider _time;
    private readonly HiddenDocOptions _options;
    private readonly HashSet<string> _noted = new(StringComparer.OrdinalIgnoreCase);

    public HiddenDoc(IHiddenDocHost<TDoc> host, IWorkerJournal journal, LeftoverDocuments leftovers, IWorkerLog log, TimeProvider time, HiddenDocOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(leftovers);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(time);
        _host = host;
        _journal = journal;
        _leftovers = leftovers;
        _log = log;
        _time = time;
        _options = options ?? new HiddenDocOptions();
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
    /// <exception cref="HiddenDocumentsLeftOpenException">The work succeeded but documents the call opened are still open.</exception>
    /// <exception cref="IOException">The journal could not be written.</exception>
    public T With<T>(string path, Func<TDoc, T> work, CancellationToken cancel)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(work);
        var type = DocTypes.ToSolidWorks(DocTypes.FromPath(path));
        if (type == DocTypes.SwNone)
            throw new KitArgumentException($"'{path}' is not a SolidWorks part, assembly or drawing.", nameof(path));
        cancel.ThrowIfCancellationRequested();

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
        var hide = new List<DocumentVisibleEntry>(DocTypes.SolidWorksTypes.Count);
        foreach (var t in DocTypes.SolidWorksTypes)
        {
            if (ReadVisible(t))
                hide.Add(new DocumentVisibleEntry(JournalEntry.NewId(), _time.GetUtcNow(), t, Old: true));
        }
        _journal.Append(hide); // write-ahead: nothing has changed if this throws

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

        // The window ends as soon as the open returns, whatever it returned.
        var restoreFailure = RestoreVisibility(hide);
        failure ??= restoreFailure;

        if (failure is null)
        {
            try
            {
                cancel.ThrowIfCancellationRequested();
                result = work(document!);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        }
#pragma warning restore CA1031

        var left = Cleanup(document, path, userNames, earlier, openEntry, failure);
        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
        if (left.Count > 0)
            throw new HiddenDocumentsLeftOpenException(path, left);
        return result;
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
            if (_options.TestDelayOpen > TimeSpan.Zero)
            {
                _log.Event("hidden.testDelayOpen", $"holding the open of '{path}' for {_options.TestDelayOpen.TotalSeconds:0.#} s");
                cancel.WaitHandle.WaitOne(_options.TestDelayOpen);
                cancel.ThrowIfCancellationRequested();
            }
            var document = _host.Open(path, type, out var errors, out var warnings);
            alreadyOpen = (warnings & (int)swFileLoadWarning_e.swFileLoadWarning_AlreadyOpen) != 0;
            _log.Event("hidden.open", $"'{path}' opened={document is not null} errors={errors} warnings={warnings}");
            return document ?? throw new DocumentOpenException(path, errors, LoadErrors.Describe(errors));
        }
        finally
        {
            _options.OnOpening?.Invoke(false);
        }
    }

    /// <summary>
    /// Sets the visibility defaults back and, when all are back, removes their journal entries.
    /// Never throws: a failure is returned (and its entry kept, for replay).
    /// </summary>
    private Exception? RestoreVisibility(List<DocumentVisibleEntry> hidden)
    {
        if (hidden.Count == 0)
            return null;
        Exception? failure = null;
        foreach (var entry in hidden)
        {
            try
            {
                _host.SetDocumentVisible(entry.Old, entry.Type);
            }
            catch (Exception ex) when (ex is COMException or InvalidComObjectException)
            {
                failure ??= ex;
                _log.Event("hidden.restoreFailed", $"type={entry.Type}: {ex.GetType().Name} {ComErrors.Hex(ex.HResult)}; the journal keeps it");
            }
        }
        if (failure is not null)
            return failure;
        try
        {
            _journal.Remove(hidden.Select(e => e.Id).ToList());
        }
        catch (IOException ex)
        {
            // Visibility is back; a stale entry only sets it to what it already is on replay.
            _log.Event("hidden.journalRemoveFailed", $"{ex.GetType().Name}: {ex.Message}");
        }
        return null;
    }

    /// <summary>
    /// Releases the document and sweeps what the call opened; removes the open's journal entry when
    /// nothing of the call's own is left, else records what is left as the worker's own. That record
    /// is made whether or not the read failed, and even when the sweep itself fails; with a failure
    /// already in flight a sweep failure is logged, never thrown over it.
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
        }
#pragma warning disable CA1031 // Rethrown when nothing else failed; otherwise the failure in flight wins.
        catch (Exception sweepFailure)
#pragma warning restore CA1031
        {
            _log.Event("hidden.closeFailed", $"'{path}': {sweepFailure.GetType().Name}: {sweepFailure.Message}{(primary is null ? "" : $" (after {primary.GetType().Name})")}; the journal keeps the open");
            RecordWhatIsLeft(openEntry, userNames, earlier);
            if (primary is null)
                throw;
            return [];
        }

        if (left.Count == 0)
        {
            _journal.Remove([openEntry.Id]);
            return [];
        }
        _leftovers.Add(openEntry.Id, left);
        _log.Event("hidden.leftOpen", $"after '{path}': {string.Join(", ", left)} still open; they stay open hidden, recorded as the worker's own, and the journal keeps the open");
        return left;
    }

    // After a failed sweep: what is still provably the call's own is recorded, if SolidWorks says.
    private void RecordWhatIsLeft(HiddenOpenEntry openEntry, HashSet<string> userNames, IReadOnlySet<string> earlier)
    {
        try
        {
            var (closable, held) = Classify(_host.OpenDocuments(), userNames, earlier);
            _leftovers.Add(openEntry.Id, closable.Concat(held));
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
    /// <returns>The call's own documents still open: those that would not close and those a visible document holds.</returns>
    private List<string> Sweep(HashSet<string> userNames, IReadOnlySet<string> earlier)
    {
        var collected = false;
        for (var pass = 0; pass < MaxSweepPasses; pass++)
        {
            var (closable, held) = Classify(_host.OpenDocuments(), userNames, earlier);
            if (closable.Count == 0)
                return held;

            var mine = new HashSet<string>(closable, StringComparer.OrdinalIgnoreCase);
            var closed = closable.Count(p => CloseOne(p, mine));
            if (closed > 0)
                continue;
            if (!collected)
            {
                // Needs verification: whether a wrapper the work leaked is what holds them.
                _log.Event("hidden.collect", $"none of {string.Join(", ", closable.Select(Path.GetFileName))} closed; releasing unreferenced wrappers and sweeping again");
                _host.CollectReleasedWrappers();
                collected = true;
                continue;
            }
            return [.. closable, .. held];
        }
        var (stillClosable, stillHeld) = Classify(_host.OpenDocuments(), userNames, earlier);
        return [.. stillClosable, .. stillHeld];
    }

    /// <summary>
    /// The call's own documents in a listing: saved, not the user's (by file name), not an earlier
    /// leftover, invisible. Those no visible document holds can be closed (newest first); those a
    /// visible document holds cannot, and count as left open. A visible one is the user's.
    /// </summary>
    private (List<string> Closable, List<string> Held) Classify(IReadOnlyList<OpenDocument> listing, HashSet<string> userNames, IReadOnlySet<string> earlier)
    {
        var appeared = listing
            .Where(d => d.Path.Length > 0 && !userNames.Contains(Path.GetFileName(d.Path)) && !earlier.Contains(d.Path))
            .ToList();
        foreach (var visible in appeared.Where(d => d.Visible))
            Note(visible.Path, "hidden.skipVisible", "appeared during the call but is visible: the user's, left open");
        var invisible = appeared.Where(d => !d.Visible).ToList();
        if (invisible.Count == 0)
            return ([], []);

        var heldNames = FileNames(_host.ReferencedByVisibleDocuments());
        var closable = new List<string>(invisible.Count);
        var held = new List<string>();
        foreach (var doc in invisible)
        {
            if (heldNames.Contains(Path.GetFileName(doc.Path)))
            {
                Note(doc.Path, "hidden.heldByVisible", "appeared during the call and a visible document holds it: left open, counted as the call's leftover");
                held.Add(doc.Path);
            }
            else
            {
                closable.Add(doc.Path);
            }
        }
        closable.Reverse();
        return (closable, held);
    }

    /// <summary>
    /// Closes one of the worker's own documents without saving (<c>QuitDoc</c>: <c>CloseDoc</c> refuses
    /// a dirty document, and rebuilding a dependent dirties what it pulled in; every document reached
    /// here was opened by this worker, read-only). SolidWorks answers to the full path for a document
    /// opened by path, but to a title of its own choosing for one pulled in as a reference, so ask by
    /// path, then by its title. Each try reads the open documents afresh: the title comes from that
    /// listing, a name any other listed document could answer to is never used (the user may have
    /// opened or renamed documents meanwhile), and the close counts only when the listing no longer
    /// has the document.
    /// </summary>
    /// <param name="path">The document to close.</param>
    /// <param name="mine">The documents being closed in this pass; every other listed document's names are protected.</param>
    private bool CloseOne(string path, IReadOnlySet<string> mine)
    {
        var listing = _host.OpenDocuments();
        if (Find(listing, path) is not { } doc)
            return true;
        foreach (var name in new[] { path, doc.Title })
        {
            var protectedNames = ProtectedNames(listing.Where(d => !mine.Contains(d.Path)));
            if (name.Length == 0 || AnswerKeys(name).Any(protectedNames.Contains))
                continue;
            _host.QuitDoc(name);
            listing = _host.OpenDocuments();
            if (Find(listing, path) is null)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Tries again to close the worker's own leftovers from earlier calls. One that is gone or became
    /// visible is settled (a visible one is the user's now); one a visible document holds stays a
    /// leftover, not closed; an open whose leftovers are all settled loses its journal entry.
    /// </summary>
    private void RetryLeftovers()
    {
        var mine = _leftovers.Paths;
        HashSet<string>? heldNames = null;
        foreach (var (entryId, paths) in _leftovers.Entries)
        {
            var settled = new List<string>();
            foreach (var path in paths)
            {
                var doc = Find(_host.OpenDocuments(), path);
                if (doc is null)
                {
                    settled.Add(path);
                }
                else if (doc.Value.Visible)
                {
                    _log.Event("hidden.leftoverTaken", $"'{path}' is visible now: the user's, no longer the worker's to close");
                    settled.Add(path);
                }
                else if ((heldNames ??= FileNames(_host.ReferencedByVisibleDocuments())).Contains(Path.GetFileName(path)))
                {
                    _log.Event("hidden.leftoverHeld", $"'{path}' is held by a visible document; it stays a leftover");
                }
                else if (CloseOne(path, mine))
                {
                    _log.Event("hidden.leftoverClosed", $"'{path}'");
                    settled.Add(path);
                }
            }
            if (_leftovers.Forget(entryId, settled))
                _journal.Remove([entryId]);
        }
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
