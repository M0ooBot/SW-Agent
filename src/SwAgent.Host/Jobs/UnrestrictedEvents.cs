using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Host.Interop;

namespace SwAgent.Host.Jobs;

/// <summary>
/// What an unrestricted snippet did to the open documents, as SolidWorks notified it (SPEC/11 §7.3 item 4), and the vetoes of
/// §7.4: a save of a document that had unsaved changes before the job and is not a declared target is cancelled from the
/// pre-save notification (S0b: no dialog on 2024 SP5 or 2026 SP1.1), and so is a save-as onto an existing file that is not a
/// declared target (floor.overwrite-undeclared). Every document is subscribed through <see cref="SolidWorksEvents"/>, one
/// connection-point sink per document (#51), never one <c>+=</c> per event.
/// </summary>
/// <remarks>
/// Notifications arrive on COM RPC threads: the handlers only record, under a lock, and never call SolidWorks. A cancelled save
/// still reports success from <c>RunCommand(swCommands_Save)</c> and an assembly's <c>Save3</c> (S0b), so the act checks the
/// documents themselves afterwards; this record says which saves were refused and why. A handler that fails is reported
/// through the subscription's <c>failed</c> callback as lost coverage of that document.
/// </remarks>
internal sealed class UnrestrictedEvents : IDisposable
{
    /// <summary>The most notices kept; later ones only set <see cref="Overflowed"/>.</summary>
    internal const int Limit = 1024;

    internal const string Saved = "saved";
    internal const string SavedAs = "savedAs";
    internal const string WroteCopy = "wroteCopy";
    internal const string SaveVetoed = "saveVetoed";
    internal const string SaveAsVetoed = "saveAsVetoed";
    internal const string OverwriteVetoed = "overwriteVetoed";
    internal const string Closed = "closed";
    internal const string Hidden = "hidden";
    internal const string Modified = "modified";
    internal const string Opened = "opened";

    // swFileSaveTypes_e: a plain save, a save-as that renames the document, and the two copy kinds that leave it where it was.
    private const int PlainSave = 1;
    private const int SaveAsRename = 2;

    private readonly List<IDisposable> _subscriptions = [];
    private readonly List<string> _releaseFailures = [];
    private readonly Lock _gate = new();
    private readonly List<Notice> _notices = [];
    private readonly HashSet<string> _modified = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;
    private readonly Func<string, bool> _refusesOverwrite;
    private bool _overflowed;

    /// <param name="time">The clock of the notices.</param>
    /// <param name="refusesOverwrite">True for a save-as destination that is an existing file and not a declared target.</param>
    internal UnrestrictedEvents(TimeProvider time, Func<string, bool>? refusesOverwrite = null)
    {
        _time = time;
        _refusesOverwrite = refusesOverwrite ?? (_ => false);
    }

    /// <summary>One notification.</summary>
    /// <param name="DocumentRef">The document's worker reference; empty for an application notice (an open).</param>
    /// <param name="Title">The window title when the job started, or the opened file's name.</param>
    /// <param name="Kind">One of the kinds above.</param>
    /// <param name="FileName">The file SolidWorks named, when it named one.</param>
    /// <param name="At">When it arrived.</param>
    internal sealed record Notice(string DocumentRef, string Title, string Kind, string? FileName, DateTimeOffset At);

    internal bool Overflowed { get { lock (_gate) return _overflowed; } }

    internal Notice[] Notices { get { lock (_gate) return [.. _notices]; } }

    /// <summary>Subscriptions that could not be released (a closed document, or a release off the STA); never thrown.</summary>
    internal string[] ReleaseFailures { get { lock (_gate) return [.. _releaseFailures]; } }

    /// <summary>
    /// Subscribes the application and every open document. <paramref name="veto"/> names the documents whose saves are refused.
    /// A document whose events cannot be subscribed, or whose handler later fails, is reported through
    /// <paramref name="unobserved"/> (its display name and the error) and the job goes on.
    /// </summary>
    internal static UnrestrictedEvents Subscribe(ISldWorks app, IReadOnlyList<AgentDocument> documents, IReadOnlySet<string> veto,
        Func<string, bool> refusesOverwrite, Action<string, Exception> unobserved, TimeProvider? time = null)
    {
        var events = new UnrestrictedEvents(time ?? TimeProvider.System, refusesOverwrite);
        try
        {
            events.Keep(SolidWorksEvents.Subscribe(app, typeof(DSldWorksEvents),
                [("FileOpenPostNotify", (Func<string, int>)(path => events.Record(new("", Path.GetFileName(path), Opened, path, events.Now))))],
                failed: error => unobserved("(SolidWorks)", error)));
            foreach (var document in documents)
            {
                var display = document.State.Path.Length != 0 ? document.State.Path : "doc:" + document.State.Title;
                try { events.Keep(events.Track(document.Model, document.State, veto.Contains(document.State.DocumentRef), error => unobserved(display, error))); }
                catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException or ArgumentException)
                {
                    unobserved(display, error);
                }
            }
            return events;
        }
        catch
        {
            events.Dispose();
            throw;
        }
    }

    private DateTimeOffset Now => _time.GetUtcNow();

    /// <summary>Keeps a subscription for <see cref="Dispose"/>.</summary>
    internal void Keep(IDisposable subscription) => _subscriptions.Add(subscription);

    private IDisposable Track(ModelDoc2 model, AgentDocumentState state, bool vetoSaves, Action<Exception> failed)
    {
        var events = SolidWorksEvents.DocumentInterface(model)
            ?? throw new InvalidOperationException($"Event observation is unavailable for '{state.Title}'.");
        return SolidWorksEvents.Subscribe(model, events, Handlers(events, state, vetoSaves), failed);
    }

    /// <summary>The handlers of one document: the save and overwrite vetoes, saves, closes and the first modification.</summary>
    internal List<(string Event, Delegate Handler)> Handlers(Type events, AgentDocumentState state, bool vetoSaves)
    {
        List<(string, Delegate)> handlers =
        [
            ("FileSaveNotify", (Func<string, int>)(file => vetoSaves ? Refuse(SaveVetoed, file) : 0)),
            ("FileSaveAsNotify", (Func<string, int>)(file => RefuseSaveAs(file))),
            ("FileSavePostNotify", (Func<int, string, int>)((type, file) => Record(new(state.DocumentRef, state.Title, SaveKind(type, file), file, Now)))),
            // DestroyNotify2 type 0 is a close; type 1 only hides a component's model, which stays loaded.
            ("DestroyNotify2", (Func<int, int>)(type => Record(new(state.DocumentRef, state.Title, type == 0 ? Closed : Hidden, null, Now)))),
            ("ModifyNotify", (Func<int>)(() => FirstModification())),
        ];
        // SaveAs3 raised FileSaveAsNotify, not FileSaveAsNotify2, in S0b; the second is refused too wherever it exists.
        if (events.GetMethod("FileSaveAsNotify2") is not null)
            handlers.Add(("FileSaveAsNotify2", (Func<string, int>)(file => RefuseSaveAs(file))));
        return handlers;

        int RefuseSaveAs(string file)
        {
            if (vetoSaves)
                return Refuse(SaveAsVetoed, file);
            if (!string.IsNullOrEmpty(file) && _refusesOverwrite(file))
                return Refuse(OverwriteVetoed, file);
            return 0;
        }

        int Refuse(string kind, string file)
        {
            Record(new(state.DocumentRef, state.Title, kind, file, Now));
            return 1;
        }

        // A copy or an export leaves the document where it was: it is not a save of the document (SPEC/11 §7.3 item 4).
        string SaveKind(int type, string file) => type switch
        {
            PlainSave => Saved,
            SaveAsRename when state.Path.Length == 0 || IsNative(file) => SavedAs,
            _ => WroteCopy,
        };

        int FirstModification()
        {
            lock (_gate)
            {
                if (!_modified.Add(state.DocumentRef))
                    return 0;
            }
            return Record(new(state.DocumentRef, state.Title, Modified, null, Now));
        }
    }

    private static bool IsNative(string file) =>
        Path.GetExtension(file).ToUpperInvariant() is ".SLDPRT" or ".SLDASM" or ".SLDDRW";

    private int Record(Notice notice)
    {
        lock (_gate)
        {
            // FileSaveAsNotify and FileSaveAsNotify2 can both arrive for one save: keep one row.
            if (_notices.Count != 0 && _notices[^1] is var last && last.DocumentRef == notice.DocumentRef &&
                last.Kind == notice.Kind && last.FileName == notice.FileName)
                return 0;
            if (_notices.Count < Limit)
                _notices.Add(notice);
            else
                _overflowed = true;
        }
        return 0;
    }

    /// <summary>Releases every subscription. Never throws, so a failure here cannot hide the job's own exception.</summary>
    public void Dispose()
    {
        for (var index = _subscriptions.Count - 1; index >= 0; index--)
        {
            // A document the snippet closed may refuse its Unadvise; a release off the STA is refused before it counts. Either is
            // recorded, never thrown: the sink no longer answers for a document that is gone, and the act reports the rest.
            try { _subscriptions[index].Dispose(); }
#pragma warning disable CA1031 // Dispose runs in finally blocks behind the snippet's own exception, which must stay the one thrown.
            catch (Exception error)
#pragma warning restore CA1031
            {
                lock (_gate)
                    _releaseFailures.Add($"{error.GetType().Name}: {error.Message}");
            }
        }
        _subscriptions.Clear();
    }
}
