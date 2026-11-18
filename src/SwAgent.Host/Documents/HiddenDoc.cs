using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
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
/// Opens a closed document hidden and read-only, runs one piece of work on it, and closes it and
/// everything the open dragged in (DESIGN.md §8.3). Ported from SW File Manager's <c>HiddenDoc</c>,
/// with the journal (SPEC/01 §6): every <c>DocumentVisible</c> toggle and the open are written to
/// the journal before they happen, and removed once undone, so a killed worker's successor can undo
/// them. STA thread only.
/// </summary>
/// <remarks>
/// <para>Order: read the visibility defaults and the open documents; journal a
/// <see cref="DocumentVisibleEntry"/> for each type still visible (one write); hide those types;
/// journal a <see cref="HiddenOpenEntry"/>; open; run the work; release the document; close it and
/// sweep, newest first until a pass closes nothing, every document that was not open before; remove
/// the open's entry; restore visibility; remove the visibility entries. A step that fails keeps its
/// entry, so the state it left is still on record.</para>
/// <para>Changes from SW File Manager: failures throw (the work's own exception passes through
/// unchanged) instead of returning a result, so a job can tell a lost SolidWorks from a refused
/// call; a document that was already open is refused (it must be read in place, and closing it
/// would close the user's document); a type already hidden is left alone; and the sweep never asks
/// SolidWorks to close a name that a document open before the call answers to, so a fallback by
/// file name can never close the user's document.</para>
/// </remarks>
/// <typeparam name="TDoc">The document type (<c>ModelDoc2</c>).</typeparam>
internal sealed class HiddenDoc<TDoc>
    where TDoc : class
{
    private const int MaxSweepPasses = 8;

    private readonly IHiddenDocHost<TDoc> _host;
    private readonly IWorkerJournal _journal;
    private readonly IWorkerLog _log;
    private readonly TimeProvider _time;
    private readonly HiddenDocOptions _options;

    public HiddenDoc(IHiddenDocHost<TDoc> host, IWorkerJournal journal, IWorkerLog log, TimeProvider time, HiddenDocOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(time);
        _host = host;
        _journal = journal;
        _log = log;
        _time = time;
        _options = options ?? new HiddenDocOptions();
    }

    /// <summary>Runs <paramref name="work"/> on <paramref name="path"/> opened hidden and read-only, then closes it and what it dragged in.</summary>
    /// <typeparam name="T">The work's result: plain data, never a COM object.</typeparam>
    /// <param name="path">The document's Windows path; it must not be open already.</param>
    /// <param name="work">The work.</param>
    /// <param name="cancel">Checked before the open and before the work.</param>
    /// <returns>What the work returned.</returns>
    /// <exception cref="ArgumentException">Not a SolidWorks document.</exception>
    /// <exception cref="InvalidOperationException">The document is already open.</exception>
    /// <exception cref="DocumentOpenException">SolidWorks could not open it.</exception>
    /// <exception cref="IOException">The journal could not be written.</exception>
    public T With<T>(string path, Func<TDoc, T> work, CancellationToken cancel)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(work);
        var type = DocTypes.ToSolidWorks(DocTypes.FromPath(path));
        if (type == DocTypes.SwNone)
            throw new ArgumentException($"'{path}' is not a SolidWorks part, assembly or drawing.", nameof(path));
        cancel.ThrowIfCancellationRequested();

        var before = _host.OpenDocuments();
        if (before.Any(d => d.Path.Equals(path, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"'{path}' is already open in SolidWorks; it is read in place, never opened hidden.");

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
            result = OpenUseClose(path, type, before, work, cancel);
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

    private T OpenUseClose<T>(string path, int type, IReadOnlyList<OpenDocument> before, Func<TDoc, T> work, CancellationToken cancel)
    {
        var openBefore = before.Where(d => d.Path.Length > 0).Select(d => d.Path).ToList();
        var openEntry = new HiddenOpenEntry(JournalEntry.NewId(), _time.GetUtcNow(), path, openBefore);
        _journal.Append([openEntry]);

        TDoc? document = null;
        var title = Path.GetFileName(path);
        T result;
        try
        {
            cancel.ThrowIfCancellationRequested();
            document = Open(path, type, cancel);
            title = SafeTitle(document, title);
            cancel.ThrowIfCancellationRequested();
            result = work(document);
        }
        catch (Exception primary)
        {
            CloseAfter(document, path, title, before, openEntry, primary);
            throw;
        }
        CloseAfter(document, path, title, before, openEntry, primary: null);
        return result;
    }

    private TDoc Open(string path, int type, CancellationToken cancel)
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
            _log.Event("hidden.open", $"'{path}' opened={document is not null} errors={errors} warnings={warnings}");
            return document ?? throw new DocumentOpenException(path, errors, LoadErrors.Describe(errors));
        }
        finally
        {
            _options.OnOpening?.Invoke(false);
        }
    }

    private string SafeTitle(TDoc document, string fallback)
    {
        try
        {
            return _host.TitleOf(document) is { Length: > 0 } title ? title : fallback;
        }
        catch (COMException ex) when (!ComErrors.IsDisconnect(ex.HResult))
        {
            return fallback;
        }
    }

    // Releases the document, closes it and sweeps what it dragged in; then removes the open's
    // journal entry if nothing it opened is left. With a primary failure in flight a cleanup
    // failure is logged, never thrown over it.
    private void CloseAfter(TDoc? document, string path, string title, IReadOnlyList<OpenDocument> before, HiddenOpenEntry openEntry, Exception? primary)
    {
        try
        {
            // Drop our own pointer first: SolidWorks will not close a document a client still holds.
            if (document is not null)
                _host.Release(document);
            if (Close(path, title, before))
                _journal.Remove([openEntry.Id]);
        }
        catch (Exception cleanup) when (primary is not null)
        {
            _log.Event("hidden.closeFailed", $"'{path}': {cleanup.GetType().Name}: {cleanup.Message} (after {primary.GetType().Name}); the journal keeps the open");
        }
    }

    /// <summary>
    /// Closes the document and everything the open pulled in, leaving the session as it was found.
    /// A document still held by another open document refuses to close, and which holds which is
    /// not known up front (an in-context part holds its context assembly, which holds the part's
    /// siblings), so sweep newest first until a pass closes nothing more. If a pass closes nothing,
    /// wrappers not yet released are let go once and the sweep goes on.
    /// </summary>
    /// <returns>Whether everything the call opened is closed.</returns>
    private bool Close(string path, string title, IReadOnlyList<OpenDocument> before)
    {
        var openBefore = new HashSet<string>(before.Where(d => d.Path.Length > 0).Select(d => d.Path), StringComparer.OrdinalIgnoreCase);
        var protectedNames = new HashSet<string>(before.SelectMany(d => new[] { d.Path, d.Title }).Where(n => n.Length > 0), StringComparer.OrdinalIgnoreCase);

        CloseOne(path, title, protectedNames);
        var collected = false;
        for (var pass = 0; pass < MaxSweepPasses; pass++)
        {
            var stray = _host.OpenDocuments().Where(d => d.Path.Length > 0 && !openBefore.Contains(d.Path)).Select(d => d.Path).Reverse().ToList();
            if (stray.Count == 0)
                return true;

            var closed = stray.Count(p => CloseOne(p, _host.LiveTitle(p), protectedNames));
            if (closed > 0)
                continue;
            if (!collected)
            {
                // Needs verification: whether a wrapper the work leaked is what holds them.
                _log.Event("hidden.collect", $"no stray closed of {string.Join(", ", stray.Select(Path.GetFileName))}; releasing unreferenced wrappers and sweeping again");
                _host.CollectReleasedWrappers();
                collected = true;
                continue;
            }
            _log.Event("hidden.leftOpen", $"could not close {string.Join(", ", stray.Select(Path.GetFileName))}; they stay open hidden and the journal keeps the open");
            return false;
        }
        var left = _host.OpenDocuments().Where(d => d.Path.Length > 0 && !openBefore.Contains(d.Path)).ToList();
        if (left.Count > 0)
            _log.Event("hidden.leftOpen", $"still open after {MaxSweepPasses} passes: {string.Join(", ", left.Select(d => Path.GetFileName(d.Path)))}");
        return left.Count == 0;
    }

    /// <summary>
    /// Closes one document without saving (<c>QuitDoc</c>: <c>CloseDoc</c> refuses a dirty document,
    /// and rebuilding a dependent dirties what it pulled in; every document reached here was opened
    /// by this call, read-only). SolidWorks answers to the full path for a document opened by path,
    /// but to a title of its own choosing for one pulled in as a reference, so ask by path, then by
    /// the title it reports, then by both spellings of the file name. A name that a document open
    /// before the call answers to is never used.
    /// </summary>
    private bool CloseOne(string path, string title, HashSet<string> protectedNames)
    {
        foreach (var name in new[] { path, title, Path.GetFileName(path), Path.GetFileNameWithoutExtension(path) })
        {
            if (name.Length == 0 || protectedNames.Contains(name))
                continue;
            _host.QuitDoc(name);
            if (!_host.IsOpen(path))
                return true;
        }
        return false;
    }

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
