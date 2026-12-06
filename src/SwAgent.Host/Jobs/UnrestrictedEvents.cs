using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Host.Interop;

namespace SwAgent.Host.Jobs;

/// <summary>
/// What an unrestricted snippet did to the open documents, as SolidWorks notified it (SPEC/11 §7.3 item 4), and the save veto of
/// §7.4: a save of a document that had unsaved changes before the job and is not a declared target is cancelled from the
/// pre-save notification (S0b: no dialog on 2024 SP5 or 2026 SP1.1). Every document is subscribed through
/// <see cref="SolidWorksEvents"/>, one connection-point sink per document (#51), never one <c>+=</c> per event.
/// </summary>
/// <remarks>
/// Notifications arrive on COM RPC threads: the handlers only record, under a lock, and never call SolidWorks. A cancelled save
/// still reports success from <c>RunCommand(swCommands_Save)</c> and an assembly's <c>Save3</c> (S0b), so the act checks the
/// documents themselves afterwards; this record says which saves were refused and why.
/// </remarks>
internal sealed class UnrestrictedEvents : IDisposable
{
    /// <summary>The most notices kept; later ones only set <see cref="Overflowed"/>.</summary>
    internal const int Limit = 1024;

    internal const string Saved = "saved";
    internal const string SaveVetoed = "saveVetoed";
    internal const string SaveAsVetoed = "saveAsVetoed";
    internal const string Closed = "closed";
    internal const string Hidden = "hidden";
    internal const string Modified = "modified";
    internal const string Opened = "opened";

    private readonly List<IDisposable> _subscriptions = [];
    private readonly Lock _gate = new();
    private readonly List<Notice> _notices = [];
    private readonly HashSet<(string, string)> _modified = [];
    private readonly TimeProvider _time;
    private bool _overflowed;

    internal UnrestrictedEvents(TimeProvider time) => _time = time;

    /// <summary>One notification.</summary>
    /// <param name="DocumentRef">The document's worker reference; empty for an application notice (an open).</param>
    /// <param name="Title">The window title when the job started, or the opened file's name.</param>
    /// <param name="Kind">One of the kinds above.</param>
    /// <param name="FileName">The file SolidWorks named, when it named one.</param>
    /// <param name="At">When it arrived.</param>
    internal sealed record Notice(string DocumentRef, string Title, string Kind, string? FileName, DateTimeOffset At);

    internal bool Overflowed { get { lock (_gate) return _overflowed; } }

    internal Notice[] Notices { get { lock (_gate) return [.. _notices]; } }

    /// <summary>
    /// Subscribes the application and every open document. <paramref name="veto"/> names the documents whose saves are refused.
    /// A document whose events cannot be subscribed is reported through <paramref name="unobserved"/> and the job goes on.
    /// </summary>
    internal static UnrestrictedEvents Subscribe(ISldWorks app, IReadOnlyList<AgentDocument> documents, IReadOnlySet<string> veto,
        Action<AgentDocumentState, Exception> unobserved, TimeProvider? time = null)
    {
        var events = new UnrestrictedEvents(time ?? TimeProvider.System);
        try
        {
            events._subscriptions.Add(SolidWorksEvents.Subscribe(app, typeof(DSldWorksEvents),
                [("FileOpenPostNotify", (Func<string, int>)(path => events.Record(new("", Path.GetFileName(path), Opened, path, events.Now))))]));
            foreach (var document in documents)
            {
                try { events._subscriptions.Add(events.Track(document.Model, document.State, veto.Contains(document.State.DocumentRef))); }
                catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException or ArgumentException)
                {
                    unobserved(document.State, error);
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

    private IDisposable Track(ModelDoc2 model, AgentDocumentState state, bool vetoSaves)
    {
        var events = SolidWorksEvents.DocumentInterface(model)
            ?? throw new InvalidOperationException($"Event observation is unavailable for '{state.Title}'.");
        return SolidWorksEvents.Subscribe(model, events, Handlers(events, state, vetoSaves));
    }

    /// <summary>The handlers of one document: the save veto, saves, closes and the first modification.</summary>
    internal List<(string Event, Delegate Handler)> Handlers(Type events, AgentDocumentState state, bool vetoSaves)
    {
        List<(string, Delegate)> handlers =
        [
            ("FileSaveNotify", (Func<string, int>)(file => Refuse(SaveVetoed, file))),
            ("FileSaveAsNotify", (Func<string, int>)(file => Refuse(SaveAsVetoed, file))),
            ("FileSavePostNotify", (Func<int, string, int>)((_, file) => Record(new(state.DocumentRef, state.Title, Saved, file, Now)))),
            // DestroyNotify2 type 0 is a close; type 1 only hides a component's model, which stays loaded.
            ("DestroyNotify2", (Func<int, int>)(type => Record(new(state.DocumentRef, state.Title, type == 0 ? Closed : Hidden, null, Now)))),
            ("ModifyNotify", (Func<int>)(() => FirstModification())),
        ];
        // SaveAs3 raised FileSaveAsNotify, not FileSaveAsNotify2, in S0b; the second is refused too wherever it exists.
        if (events.GetMethod("FileSaveAsNotify2") is not null)
            handlers.Add(("FileSaveAsNotify2", (Func<string, int>)(file => Refuse(SaveAsVetoed, file))));
        return handlers;

        int Refuse(string kind, string file)
        {
            if (!vetoSaves)
                return 0;
            Record(new(state.DocumentRef, state.Title, kind, file, Now));
            return 1;
        }

        int FirstModification()
        {
            lock (_gate)
            {
                if (!_modified.Add((state.DocumentRef, Modified)))
                    return 0;
            }
            return Record(new(state.DocumentRef, state.Title, Modified, null, Now));
        }
    }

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

    public void Dispose()
    {
        for (var index = _subscriptions.Count - 1; index >= 0; index--)
        {
            // A document the snippet closed may refuse its Unadvise; its sink is deactivated either way.
            try { _subscriptions[index].Dispose(); }
            catch (Exception error) when (error is System.Runtime.InteropServices.COMException or System.Runtime.InteropServices.InvalidComObjectException)
            {
            }
        }
        _subscriptions.Clear();
    }
}
