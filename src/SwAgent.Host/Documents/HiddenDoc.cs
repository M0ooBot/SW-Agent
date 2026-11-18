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
/// appeared during this call, it is invisible, and no visible document references it, the same rule
/// as the journal's replay. Anything else is treated as the user's and left alone: a document open
/// before the call (matched by file name, since SolidWorks holds one document per file name), one
/// that became visible (the user may open it during a long read), one a visible document needs. A
/// close asks SolidWorks by the document's exact path, then by the title the document itself
/// reports, and never by a name a document open before the call could answer to (its path, title,
/// file name or name without extension).</para>
/// <para>Order: retry closing the worker's own earlier leftovers; refuse when a document with the
/// same file name is open; journal a <see cref="DocumentVisibleEntry"/> for each type still visible
/// (one write); hide those types; journal a <see cref="HiddenOpenEntry"/>; open; run the work; release
/// the document; sweep, newest first until a pass closes nothing; remove the open's entry; restore
/// visibility; remove the visibility entries.</para>
/// <para>Documents of the worker's own that will not close are kept in <see cref="LeftoverDocuments"/>
/// with their open's journal entry (so they are never mistaken for the user's, and a replay can close
/// them), and the read fails with <see cref="HiddenDocumentsLeftOpenException"/>: results have no
/// warning field (DESIGN.md §10.1), and a read that leaves SolidWorks changed must not pass as clean.</para>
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
    /// <exception cref="HiddenDocumentsLeftOpenException">The work succeeded but documents the call opened would not close.</exception>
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
        var mine = _leftovers.Paths;
        if (before.Where(d => SameFileName(d, path)).Select(d => (OpenDocument?)d).FirstOrDefault() is { } conflict)
            throw new DocumentNameConflictException(path, conflict.Path.Length > 0 ? conflict.Path : conflict.Title, mine.Contains(conflict.Path));
        var users = before.Where(d => !mine.Contains(d.Path)).ToList();

        // Hide every document type, not just this one's: an in-context part drags its context
        // assembly in, and a drawing its models; each would otherwise open in a window.
        var hide = new List<DocumentVisibleEntry>(DocTypes.SolidWorksTypes.Count);
        foreach (var t in DocTypes.SolidWorksTypes)
        {
            if (ReadVisible(t))
                hide.Add(new DocumentVisibleEntry(JournalEntry.NewId(), _time.GetUtcNow(), t, Old: true));
        }
        _journal.Append(hide); // write-ahead: nothing has changed if this throws

        T result;
        try
        {
            foreach (var entry in hide)
                _host.SetDocumentVisible(false, entry.Type);
            result = OpenUseClose(path, type, users, mine, work, cancel);
        }
        catch (Exception primary)
        {
            RestoreVisibility(hide, primary);
            throw;
        }
        RestoreVisibility(hide, primary: null);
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

    private T OpenUseClose<T>(string path, int type, List<OpenDocument> users, IReadOnlySet<string> earlierLeftovers, Func<TDoc, T> work, CancellationToken cancel)
    {
        var openEntry = new HiddenOpenEntry(JournalEntry.NewId(), _time.GetUtcNow(), path, [.. users.Where(d => d.Path.Length > 0).Select(d => d.Path)]);
        _journal.Append([openEntry]);

        TDoc? document = null;

        // Not this call's to close: earlier leftovers (retried on their own, never the user's) and a
        // document the open hands back already open.
        var notMine = new HashSet<string>(earlierLeftovers, StringComparer.OrdinalIgnoreCase);
        T result;
        try
        {
            cancel.ThrowIfCancellationRequested();
            document = Open(path, type, cancel, out var alreadyOpen);
            if (alreadyOpen)
            {
                // Checked against above, so a race with the user: the document is theirs, never closed.
                notMine.Add(path);
                _log.Event("hidden.alreadyOpen", $"'{path}' was already open; it is read but never closed");
            }
            cancel.ThrowIfCancellationRequested();
            result = work(document);
        }
        catch (Exception primary)
        {
            Cleanup(document, path, users, notMine, openEntry, primary);
            throw;
        }

        var left = Cleanup(document, path, users, notMine, openEntry, primary: null);
        if (left.Count > 0)
            throw new HiddenDocumentsLeftOpenException(path, left);
        return result;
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

    // Releases the document and sweeps what the call opened; removes the open's journal entry when
    // nothing of the worker's own is left, else records the leftovers. With a primary failure in
    // flight a cleanup failure is logged, never thrown over it.
    private List<string> Cleanup(TDoc? document, string path, List<OpenDocument> users, HashSet<string> notMine, HiddenOpenEntry openEntry, Exception? primary)
    {
        try
        {
            // Drop our own pointer first: SolidWorks will not close a document a client still holds.
            if (document is not null)
                _host.Release(document);
            var left = Sweep(users, notMine);
            if (left.Count == 0)
            {
                _journal.Remove([openEntry.Id]);
                return [];
            }
            _leftovers.Add(openEntry.Id, left);
            _log.Event("hidden.leftOpen", $"after '{path}': {string.Join(", ", left)} would not close; they stay open hidden, recorded as the worker's own, and the journal keeps the open");
            return left;
        }
        catch (Exception cleanup) when (primary is not null)
        {
            _log.Event("hidden.closeFailed", $"'{path}': {cleanup.GetType().Name}: {cleanup.Message} (after {primary.GetType().Name}); the journal keeps the open");
            return [];
        }
    }

    /// <summary>
    /// Closes the documents the call provably opened. One still held by another open document refuses
    /// to close, and which holds which is not known up front (an in-context part holds its context
    /// assembly, which holds the part's siblings), so sweep newest first until a pass closes nothing.
    /// If a pass closes nothing, wrappers not yet released are let go once and the sweep goes on.
    /// </summary>
    /// <returns>The worker's own documents still open.</returns>
    private List<string> Sweep(List<OpenDocument> users, HashSet<string> notMine)
    {
        var userNames = FileNames(users);
        var protectedNames = ProtectedNames(users);
        var collected = false;
        for (var pass = 0; pass < MaxSweepPasses; pass++)
        {
            var mine = ProvablyMine(userNames, notMine);
            if (mine.Count == 0)
                return [];

            var closed = mine.Count(p => CloseOne(p, protectedNames));
            if (closed > 0)
                continue;
            if (!collected)
            {
                // Needs verification: whether a wrapper the work leaked is what holds them.
                _log.Event("hidden.collect", $"none of {string.Join(", ", mine.Select(Path.GetFileName))} closed; releasing unreferenced wrappers and sweeping again");
                _host.CollectReleasedWrappers();
                collected = true;
                continue;
            }
            return mine;
        }
        return ProvablyMine(userNames, notMine);
    }

    /// <summary>
    /// The documents that are provably the call's own, newest first: saved, not open before the call
    /// (by file name), invisible, and not referenced by a visible document.
    /// </summary>
    private List<string> ProvablyMine(HashSet<string> userNames, HashSet<string> notMine)
    {
        var appeared = _host.OpenDocuments()
            .Where(d => d.Path.Length > 0 && !userNames.Contains(Path.GetFileName(d.Path)) && !notMine.Contains(d.Path))
            .ToList();
        foreach (var visible in appeared.Where(d => d.Visible))
            _log.Event("hidden.skipVisible", $"'{visible.Path}' appeared during the call but is visible: the user's, left open");
        var invisible = appeared.Where(d => !d.Visible).ToList();
        if (invisible.Count == 0)
            return [];

        var referenced = FileNames(_host.ReferencedByVisibleDocuments());
        var mine = new List<string>(invisible.Count);
        foreach (var doc in invisible)
        {
            if (referenced.Contains(Path.GetFileName(doc.Path)))
                _log.Event("hidden.skipReferenced", $"'{doc.Path}' is referenced by a visible document: left open");
            else
                mine.Add(doc.Path);
        }
        mine.Reverse();
        return mine;
    }

    /// <summary>
    /// Closes one of the worker's own documents without saving (<c>QuitDoc</c>: <c>CloseDoc</c> refuses
    /// a dirty document, and rebuilding a dependent dirties what it pulled in; every document reached
    /// here was opened by this worker, read-only). SolidWorks answers to the full path for a document
    /// opened by path, but to a title of its own choosing for one pulled in as a reference, so ask by
    /// path, then by the title the document reports. A name a document of the user's could answer to
    /// is never used.
    /// </summary>
    private bool CloseOne(string path, HashSet<string> protectedNames)
    {
        foreach (var name in new[] { path, _host.LiveTitle(path) })
        {
            if (name.Length == 0 || AnswerKeys(name).Any(protectedNames.Contains))
                continue;
            _host.QuitDoc(name);
            if (!_host.IsOpen(path))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Tries again to close the worker's own leftovers from earlier calls. One that is gone, became
    /// visible or is now referenced by a visible document is no longer the worker's to close; an open
    /// whose leftovers are all settled loses its journal entry.
    /// </summary>
    private void RetryLeftovers()
    {
        var docs = _host.OpenDocuments();
        var mine = _leftovers.Paths;
        var protectedNames = ProtectedNames(docs.Where(d => !mine.Contains(d.Path)));
        HashSet<string>? referenced = null;
        foreach (var (entryId, paths) in _leftovers.Entries)
        {
            var settled = new List<string>();
            foreach (var path in paths)
            {
                var doc = docs.Where(d => d.Path.Equals(path, StringComparison.OrdinalIgnoreCase)).Select(d => (OpenDocument?)d).FirstOrDefault();
                referenced ??= doc is { Visible: false } ? FileNames(_host.ReferencedByVisibleDocuments()) : null;
                if (doc is null)
                {
                    settled.Add(path);
                }
                else if (doc.Value.Visible || (referenced?.Contains(Path.GetFileName(path)) ?? false))
                {
                    _log.Event("hidden.leftoverTaken", $"'{path}' is visible or needed by a visible document now; no longer the worker's to close");
                    settled.Add(path);
                }
                else if (CloseOne(path, protectedNames))
                {
                    _log.Event("hidden.leftoverClosed", $"'{path}'");
                    settled.Add(path);
                }
            }
            if (_leftovers.Forget(entryId, settled))
                _journal.Remove([entryId]);
        }
    }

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

    private void RestoreVisibility(List<DocumentVisibleEntry> hidden, Exception? primary)
    {
        if (hidden.Count == 0)
            return;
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

        try
        {
            if (failure is null)
                _journal.Remove(hidden.Select(e => e.Id).ToList());
        }
        catch (Exception ex) when (primary is not null)
        {
            _log.Event("hidden.journalRemoveFailed", $"{ex.GetType().Name}: {ex.Message}");
        }

        if (failure is not null && primary is null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
