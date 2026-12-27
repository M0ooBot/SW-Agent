using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Host.Verification;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

internal enum CleanDocumentMode
{
    /// <summary>Nothing is subscribed, computed or logged. The default.</summary>
    Off,

    /// <summary>The rule computes its answer beside today's full reads, which run and decide as before.</summary>
    Shadow,

    /// <summary>A read the rule answers for is not made.</summary>
    On,
}

/// <summary>
/// The settings of <see cref="CleanDocumentMode"/>, each a file in the data root holding <c>off</c>, <c>shadow</c> or <c>on</c>
/// (any case). No file, a file that cannot be read and any other value are <c>off</c>. <see cref="SessionFile"/> is for the
/// session reads; <see cref="ProtectedPartsFile"/>, for the second read of the parts an assembly edit protects, is read only by a
/// Debug build, which is what test instances run. The worker reads each once.
/// </summary>
internal static class CleanDocumentSetting
{
    internal const string SessionFile = "clean-documents.txt";
    internal const string ProtectedPartsFile = "clean-protected-parts.txt";

    private static readonly ConditionalWeakTable<DataRoot, ConcurrentDictionary<string, CleanDocumentMode>> Modes = [];

    internal static CleanDocumentMode Session(DataRoot data, Action<string> log) => For(data, SessionFile, log);

    internal static CleanDocumentMode ProtectedParts(DataRoot data, Action<string> log) =>
#if DEBUG
        For(data, ProtectedPartsFile, log);
#else
        CleanDocumentMode.Off;
#endif

    private static CleanDocumentMode For(DataRoot data, string file, Action<string> log) =>
        Modes.GetValue(data, static _ => new()).GetOrAdd(file, name => Read(data, name, CleanDocuments.Safely(log)));

    private static CleanDocumentMode Read(DataRoot data, string file, Action<string> log)
    {
        var path = Path.Combine(data.Root, file);
        try
        {
            if (!File.Exists(path))
                return CleanDocumentMode.Off;
            var text = File.ReadAllText(path).Trim();
            if (text.Equals("shadow", StringComparison.OrdinalIgnoreCase))
                return CleanDocumentMode.Shadow;
            if (text.Equals("on", StringComparison.OrdinalIgnoreCase))
                return CleanDocumentMode.On;
            if (!text.Equals("off", StringComparison.OrdinalIgnoreCase))
                log(file + " must hold off, shadow or on, so it is off.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            log($"{file} could not be read, so it is off ({error.GetType().Name}).");
        }
        return CleanDocumentMode.Off;
    }
}

/// <summary>
/// SPEC/12 "clean documents": may the later reads of a checked write be left out for a document that was clean at the start?
/// The rule (docs/spikes/12-change-notices.md) takes a document as untouched only when its save flag was false at the write's
/// first read, under the input hold and already subscribed; no notice has arrived on it and delivery has not failed anywhere; its
/// save flag is still false and its update stamp, configuration, visibility, selection and path are unchanged; the active document
/// is unchanged; input is still held; and the set of open documents changed only by what the write opened or closed. A document
/// the write is expected to change is never taken so.
/// <para><see cref="ClosedStepAct.CaptureSession"/> tells it of each document of a session read. In shadow the full read runs
/// and decides as before, and one log line per write says what the rule would have done. On, a later read the rule answers for is
/// not made: the first read's answer stands, the window and the open documents are looked at again after the last document, and
/// whatever no longer holds is read in full after all. Both ask <see cref="Refusal"/>, so what shadow runs show holds for on.
/// </para>
/// <para>A second instance, kept by a live assembly edit, asks the same of each part it protects before the second read of its
/// content (<see cref="AskPart"/>), with <c>SketchSolveNotify</c> subscribed as well. Nothing here names a document in the log,
/// and nothing that fails here can fail a write: it only means the full read.</para>
/// </summary>
internal sealed class CleanDocuments : IDisposable
{
    [ThreadStatic] private static CleanDocuments? _current;

    /// <summary>The rule for the session reads of the write on this thread, if it has one.</summary>
    internal static CleanDocuments? Current => _current;

    internal CleanDocumentMode Mode { get; }

    private readonly bool _parts;
    private readonly Dictionary<Guid, string> _unchanged = [];
    private readonly ISldWorks _app;
    private readonly IWriteInputHold _hold;
    private readonly Action<string> _log;
    private readonly Dictionary<Guid, Watched> _documents = [];
    private readonly List<Capture> _captures = [];
    private readonly HashSet<Guid> _excluded = [];
    private readonly HashSet<string> _excludedPaths = new(PathIdentity.Comparer);
    private readonly HashSet<Guid> _opened = [];
    private readonly HashSet<Guid> _closed = [];
    private HashSet<Guid>? _firstOpen;
    // Shows' answers, until what they rest on changes.
    private readonly Dictionary<Guid, string?> _shows = [];
    private Guid? _firstActive;
    private double _cheapMs, _subscribeMs;
    private string? _broken;
    private bool _disposed;

    private readonly Func<object, IDisposable> _retain;
    private readonly List<IDisposable> _held = [];
    private double _unsubscribeMs;
    private string? _unsubscribeFailed;

    private CleanDocuments(ISldWorks app, IWriteInputHold hold, Action<string> log, Func<object, IDisposable> retain,
        CleanDocumentMode mode, bool parts)
    {
        Mode = mode;
        _parts = parts;
        _app = app;
        _hold = hold;
        _log = Safely(log);
        _retain = retain;
    }

    /// <summary>A log that cannot fail its caller.</summary>
    internal static Action<string> Safely(Action<string> log) => line =>
    {
#pragma warning disable CA1031 // A line that cannot be written must not fail a write.
        try { log(line); }
        catch (Exception) { }
#pragma warning restore CA1031
    };

    /// <summary>
    /// One more reference to the document's COM wrapper, given back by disposing. The session read releases its own right after the
    /// read, while our event subscription lasts to the end of the write, and a wrapper released before its subscription is
    /// disposed gets a second one (<see cref="Interop.SolidWorksEvents"/>).
    /// </summary>
    internal static IDisposable Retain(object model)
    {
        if (!Marshal.IsComObject(model))
            return new Reference(null);
        var pointer = Marshal.GetIUnknownForObject(model);
        try { return new Reference(Marshal.GetObjectForIUnknown(pointer)); }
        finally { Marshal.Release(pointer); }
    }

    private sealed class Reference(object? wrapper) : IDisposable
    {
        private object? _wrapper = wrapper;

        public void Dispose()
        {
            ComObjects.Release(_wrapper);
            _wrapper = null;
        }
    }

    /// <summary>The subscriptions, from the first session read on.</summary>
    internal ReadSessionNotices? Notices { get; private set; }

    // retain: tests stand in for the COM reference taken for each subscribed document.
    internal static CleanDocuments Enter(ISldWorks app, IWriteInputHold hold, Action<string> log,
        Func<object, IDisposable>? retain = null, CleanDocumentMode mode = CleanDocumentMode.Shadow) =>
        _current = new(app, hold, log, retain ?? Retain, mode, parts: false);

    /// <summary>The rule for the protected parts of one assembly edit. It is not <see cref="Current"/>: the edit holds it.</summary>
    internal static CleanDocuments ForParts(ISldWorks app, IWriteInputHold hold, Action<string> log, CleanDocumentMode mode,
        Func<object, IDisposable>? retain = null) => new(app, hold, log, retain ?? Retain, mode, parts: true);

    /// <summary>
    /// The documents whose last read was left out because the rule judged them unchanged, by path, or title while they have none.
    /// </summary>
    internal IReadOnlyCollection<string> Unchanged => [.. _unchanged.Values.Order(StringComparer.OrdinalIgnoreCase)];

    /// <summary>A document is being read in full: whatever was left out before, its last read was not.</summary>
    internal void Reading(Guid identity) => _unchanged.Remove(identity);

    /// <summary>A document the write is expected to change: it keeps today's comparison.</summary>
    internal void Exclude(Guid identity)
    {
        if (_excluded.Add(identity))
            _shows.Clear();
    }
    /// <summary>The same, by the document's path, or its title while it has none.</summary>
    internal void Exclude(string path, string title = "")
    {
        if (path.Length != 0 || title.Length != 0)
        {
            if (_excludedPaths.Add(Key(path, title)))
                _shows.Clear();
        }
    }

    private static string Key(string path, string title) => path.Length != 0 ? path : "doc:" + title;

    /// <summary>A document the write itself opened or created.</summary>
    internal void Opened(Guid identity) => _opened.Add(identity);
    /// <summary>A document the write itself closed, or unloaded by what it did.</summary>
    internal void Closed(Guid identity) => _closed.Add(identity);

    // The one place the rule answers: the reason a document is read in full, or null when its later read may be left out.
    // own: what was found on the document itself; everyone: what voids them all; unexplained: the open documents changed by
    // something else than the write.
    private string? Refusal(Guid identity, string key, string? own, string? everyone, bool unexplained) =>
        _excluded.Contains(identity) || _excludedPaths.Contains(key) ? "expected-to-change"
        : own ?? everyone ?? Shows(identity) ?? (unexplained ? "open-set" : null);

    // A drawing shows dimensions of its model, and a derived part holds its base's: what is displayed or held can change with no
    // flag, stamp or notice of its own. So a document that depends, directly or through another, on one the write edits or
    // rebuilds is read in full, as is one whose dependencies could not be read. The answer is kept until the set of written
    // documents, or of documents asked about, changes.
    private string? Shows(Guid identity)
    {
        if (!_documents.TryGetValue(identity, out var document))
            return null;
        if (_shows.TryGetValue(identity, out var known))
            return known;
        var clock = Stopwatch.StartNew();
        var answer = Walk(document);
        _shows[identity] = answer;
        _cheapMs += clock.Elapsed.TotalMilliseconds;
        return answer;
    }

    private string? Walk(Watched document)
    {
        if (document.Dependencies is not { } dependencies)
            return "dependencies-unread";
        var written = new HashSet<string>(_excludedPaths.Where(key => !key.StartsWith("doc:", StringComparison.Ordinal)),
            PathIdentity.Comparer);
        // A written document without a path cannot be found among dependencies, which are paths.
        var untitled = _excludedPaths.Any(key => key.StartsWith("doc:", StringComparison.Ordinal));
        foreach (var id in _excluded)
        {
            if (_documents.TryGetValue(id, out var excluded) && excluded.Path.Length != 0)
                written.Add(excluded.Path);
            else if (_firstOpen?.Contains(id) == true)
                untitled = true;
        }
        if (untitled && document.MayShow)
            return "shows-written";
        if (written.Count == 0)
            return null;
        // By file name as well as by path: a copied project's drawing can still list the folder it was copied from. Matching
        // more only means more full reads.
        var names = written.Select(System.IO.Path.GetFileName).ToHashSet(PathIdentity.Comparer);
        var seen = new HashSet<string>(PathIdentity.Comparer);
        var next = new Stack<string>(dependencies);
        while (next.TryPop(out var path))
        {
            var name = System.IO.Path.GetFileName(path);
            if (written.Contains(path) || names.Contains(name))
                return "shows-written";
            if (!seen.Add(path))
                continue;
            foreach (var held in _documents.Values.Where(held =>
                         PathIdentity.Comparer.Equals(System.IO.Path.GetFileName(held.Path), name)))
            {
                if (held.Dependencies is not { } deeper)
                    return "dependencies-unread";
                foreach (var item in deeper)
                    next.Push(item);
            }
        }
        return null;
    }

    // Every file the document depends on, at any depth; null when that cannot be established. A drawing names its model, and a
    // document with external references names them, so an empty answer from either is no answer.
    private static string[]? Dependencies(ModelDoc2 model)
    {
        var extension = model.Extension;
        try
        {
            var pairs = ComObjects.AsStrings(extension.GetDependencies(true, false, false, true, false));
            string[] paths = [.. pairs.Where((_, index) => (index & 1) == 1)];
            return paths.Length != 0 || (model.GetType() != (int)swDocumentTypes_e.swDocDRAWING &&
                extension.ListExternalFileReferencesCount() == 0) ? paths : null;
        }
        finally { ComObjects.Release(extension); }
    }

    private bool Unexplained(HashSet<Guid> open) => _firstOpen is { } firstOpen &&
        (firstOpen.Except(open).Except(_closed).Except(_opened).Any() || open.Except(firstOpen).Except(_opened).Any());

    // What holds for every document as things stand: input, delivery, the active window and the open documents.
    private (string? Everyone, HashSet<Guid>? Open) Now(UiDocumentScope ui)
    {
        var everyone = Lapsed();
        HashSet<Guid>? open = null;
        var clock = Stopwatch.StartNew();
#pragma warning disable CA1031 // As every cheap read: one that fails means the full read.
        try
        {
            var active = ui.Active(_app)?.Identity;
            open = ui.Inventory(_app).Select(document => document.Identity).ToHashSet();
            if (active != _firstActive)
                everyone ??= "active-document";
        }
        catch (Exception) { everyone ??= "cheap-read-failed"; }
#pragma warning restore CA1031
        _cheapMs += clock.Elapsed.TotalMilliseconds;
        return (everyone, open);
    }

    // ---- the protected parts of an assembly edit ---------------------------------------------

    /// <summary>Before the first read of a protected part's content: subscribes it and notes what it is now.</summary>
    internal void WatchPart(UiDocumentScope ui, ModelDoc2 model) => Guard(() =>
    {
        var identity = ui.Identify(model);
        if (_firstOpen is null)
        {
            (_firstOpen, _firstActive) = (ui.Inventory(_app).Select(document => document.Identity).ToHashSet(), ui.Active(_app)?.Identity);
            Subscribing(() => Notices = new ReadSessionNotices(_app, applicationEvents: false));
        }
        if (_documents.ContainsKey(identity.Identity))
            return;
        var watched = new Watched { Path = identity.Path, Key = Key(identity.Path, identity.Title) };
        _documents.Add(identity.Identity, watched);
        _shows.Clear();
        Watch(model, identity, watched);
        if (watched.Ineligible is null)
            watched.Baseline = new(model.GetUpdateStamp(),
                KitReader.ActiveConfigurationOf(model, DocTypes.FromSolidWorks(model.GetType())), model.Visible,
                UiSelection.Capture(ui, model));
    });

    /// <summary>Before the second read of a protected part's content. Null once the rule has failed.</summary>
    internal PartQuestion? AskPart(UiDocumentScope ui, ModelDoc2 model)
    {
        PartQuestion? question = null;
        Guard(() =>
        {
            var identity = ui.Identify(model);
            var (everyone, open) = Now(ui);
            var (key, own) = _documents.TryGetValue(identity.Identity, out var watched)
                ? (watched.Key, Ask(ui, model, identity, watched)) : (Key(identity.Path, identity.Title), "no-first-read");
            var capture = new Capture(this, ui, first: false, open ?? [], CancellationToken.None) { Everyone = everyone };
            _captures.Add(capture);
            question = new(identity.Identity, key,
                Refusal(identity.Identity, key, own, everyone, open is null || Unexplained(open)), capture);
        });
        return question;
    }

    /// <summary>Whether that read is left out: only when on, and only when nothing refused.</summary>
    internal bool Skip(PartQuestion? question)
    {
        if (Mode != CleanDocumentMode.On || question is not { Reason: null } || _broken is not null)
            return false;
        question.At.Verdicts.Add(new(question.Identity, question.Key, null, null, 0, Skipped: true));
        _unchanged[question.Identity] = Name(question.Key);
        return true;
    }

    /// <summary>After a read that was made: whether it found the content changed.</summary>
    internal void Read(PartQuestion? question, bool differs, double readMs) => Guard(() => question?.At.Verdicts.Add(
        new(question.Identity, question.Key, question.Reason, question.Reason is null && differs ? "content" : null, readMs)));

    internal sealed record PartQuestion(Guid Identity, string Key, string? Reason, Capture At);

    private static string Name(string key) => key.StartsWith("doc:", StringComparison.Ordinal) ? key["doc:".Length..] : key;

    // ---- the session reads -------------------------------------------------------------------

    /// <summary>Starts one session read over the open documents. Null once the rule has failed.</summary>
    internal Capture? Begin(UiDocumentScope ui, UiDocument? active, IEnumerable<object?> documents, CancellationToken cancel)
    {
        Capture? capture = null;
        Guard(() =>
        {
            var open = documents.OfType<ModelDoc2>().Select(model => ui.Identify(model).Identity).ToHashSet();
            var first = _firstOpen is null;
            if (first)
            {
                (_firstOpen, _firstActive) = (open, active?.Identity);
                Subscribing(() => Notices = new ReadSessionNotices(_app, applicationEvents: false));
            }
            capture = new(this, ui, first, open, cancel);
            if (!first)
            {
                capture.Everyone = Lapsed() ?? (active?.Identity != _firstActive ? "active-document" : null);
                _captures.Add(capture);
            }
        });
        return capture;
    }

    // What voids every document at once. A failed delivery that belongs to no document moves no document's notice count, so it is
    // asked for by itself.
    private string? Lapsed()
    {
        if (!_hold.IsHolding || _hold.WasReleasedByUser)
            return "input-released";
        if (Notices is not { } notices)
            return "subscribe-failed";
        var observed = notices.Observation;
        return observed.Lost is not null ? "delivery-failed" : observed.Overflowed ? "overflow" : null;
    }

    private void Subscribing(Action subscribe)
    {
        var clock = Stopwatch.StartNew();
        try { subscribe(); }
        finally { _subscribeMs += clock.Elapsed.TotalMilliseconds; }
    }

    private void Guard(Action work)
    {
        if (_broken is not null || _disposed)
            return;
#pragma warning disable CA1031 // The shadow observes: whatever it cannot do, the write goes on as without it.
        try { work(); }
        catch (Exception error) { _broken = error.GetType().Name; }
#pragma warning restore CA1031
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (ReferenceEquals(_current, this))
            _current = null;
#pragma warning disable CA1031 // As above: neither the report nor the unsubscribing may fail a write.
        var clock = Stopwatch.StartNew();
        try { Notices?.Dispose(); }
        catch (Exception error) { _unsubscribeFailed = error.GetType().Name; }
        // Only now that nothing is subscribed through them.
        foreach (var held in _held)
        {
            try { held.Dispose(); }
            catch (Exception error) { _unsubscribeFailed ??= error.GetType().Name; }
        }
        _held.Clear();
        _unsubscribeMs = clock.Elapsed.TotalMilliseconds;
        try
        {
            if (Line() is { } line)
                _log(line);
        }
        catch (Exception error) { _log("shadow failed while reporting: " + error.GetType().Name); }
#pragma warning restore CA1031
    }

    /// <summary>
    /// The write's line, or null when it read no session. A shadow that failed part way says so after what it had found by then:
    /// a disagreement already seen is never dropped.
    /// </summary>
    internal string? Line()
    {
        if (_firstOpen is not { } firstOpen)
            return _broken is null ? null : "shadow failed: " + _broken;
        var reads = 0;
        var skip = 0;
        var fell = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var disagreed = new SortedDictionary<string, int>(StringComparer.Ordinal);
        double rereadMs = 0, skippableMs = 0;
        foreach (var capture in _captures)
        {
            var unexplained = Unexplained(capture.Open) || capture.OpenAtEnd is { } atEnd && Unexplained(atEnd);
            foreach (var verdict in capture.Verdicts)
            {
                reads++;
                rereadMs += verdict.ReadMs;
                // A read that was left out was judged when it was; a later exclusion does not take it back.
                var reason = verdict.Skipped ? null
                    : Refusal(verdict.Identity, verdict.Key, verdict.Reason, capture.Everyone, unexplained);
                if (reason is not null)
                {
                    fell[reason] = fell.GetValueOrDefault(reason) + 1;
                    continue;
                }
                skip++;
                skippableMs += verdict.ReadMs;
                if (verdict.Differs is { } what)
                    disagreed[what] = disagreed.GetValueOrDefault(what) + 1;
            }
        }
        var clean = _documents.Count(item => item.Value.Ineligible is null && !_excluded.Contains(item.Key) &&
            !_excludedPaths.Contains(item.Value.Key));
        static string Counts(SortedDictionary<string, int> counts) =>
            counts.Count == 0 ? "" : "(" + string.Join(",", counts.Select(item => $"{item.Key}={item.Value}")) + ")";
        var line = string.Create(CultureInfo.InvariantCulture,
            $"documents={_documents.Count} clean={clean} later_reads={reads} would_skip={skip} fell_back={reads - skip}{Counts(fell)} " +
            $"disagreements={disagreed.Values.Sum()}{Counts(disagreed)} reread_ms={rereadMs:F0} skippable_ms={skippableMs:F0} " +
            $"cheap_ms={_cheapMs:F0} subscribe_ms={_subscribeMs:F0} unsubscribe_ms={_unsubscribeMs:F0}");
        if (Mode == CleanDocumentMode.On)
            line += " mode=on";
        if (_broken is not null)
            line += " failed=" + _broken;
        if (_unsubscribeFailed is not null)
            line += " unsubscribe_failed=" + _unsubscribeFailed;
        return disagreed.Count == 0 ? line : "DISAGREEMENT " + line;
    }

    // What a document was at the first read, and its notice counts taken before that read.
    private sealed class Watched
    {
        internal string Path = "";
        internal string Key = "";
        internal string[]? Dependencies;
        /// <summary>A drawing or an assembly, which can show a document that has no path.</summary>
        internal bool MayShow;
        internal string? Ineligible;
        internal long Notices;
        internal long PartSelections;
        internal Baseline? Baseline;
        /// <summary>The first session read, which stands for a later one that is left out.</summary>
        internal ClosedStepAct.SessionModel? First;
    }

    // What the cheap reads answered at the first read.
    private sealed record Baseline(int Stamp, string? Configuration, bool Visible, UiSelection Selection);

    internal readonly record struct Verdict(Guid Identity, string Key, string? Reason, string? Differs, double ReadMs,
        bool Skipped = false);

    internal sealed record Probe(Guid Identity, ModelDoc2 Model, bool First, string? Reason);

    /// <summary>One session read.</summary>
    internal sealed class Capture(CleanDocuments shadow, UiDocumentScope ui, bool first, HashSet<Guid> open,
        CancellationToken cancel)
    {
        // Asked about, and not yet told what the full read found.
        private readonly Dictionary<Guid, Probe> _pending = [];
        // Left unread so far, until the look after the last document.
        private readonly List<Probe> _kept = [];
        private bool _concluded;
        internal HashSet<Guid> Open => open;
        /// <summary>The open documents after the last one was read.</summary>
        internal HashSet<Guid>? OpenAtEnd { get; private set; }
        internal string? Everyone { get; set; }
        internal List<Verdict> Verdicts { get; } = [];

        /// <summary>Before the document's full read: subscribes a document seen for the first time, and otherwise asks the rule.</summary>
        internal Probe? Before(ModelDoc2 model)
        {
            Probe? probe = null;
            shadow.Guard(() =>
            {
                var identity = ui.Identify(model);
                if (!shadow._documents.TryGetValue(identity.Identity, out var watched))
                {
                    shadow._documents.Add(identity.Identity, watched = new() { Path = identity.Path, Key = Key(identity.Path, identity.Title) });
                    shadow._shows.Clear();
                    shadow.Watch(model, identity, watched);
                    probe = new(identity.Identity, model, First: true, null);
                    return;
                }
                probe = new(identity.Identity, model, First: false, shadow.Ask(ui, model, identity, watched));
                if (!first)
                    _pending[identity.Identity] = probe;
            });
            return probe;
        }

        /// <summary>
        /// The first read's answer where this read may be left out, or null where the document is to be read. Only when on.
        /// </summary>
        internal ClosedStepAct.SessionModel? Keep(Probe? probe)
        {
            if (shadow.Mode != CleanDocumentMode.On || first || probe is not { First: false })
                return null;
            ClosedStepAct.SessionModel? kept = null;
            shadow.Guard(() =>
            {
                var watched = shadow._documents[probe.Identity];
                if (watched.First is { } earlier && shadow.Refusal(probe.Identity, watched.Key, probe.Reason, Everyone,
                        shadow.Unexplained(open)) is null)
                {
                    kept = earlier;
                    _kept.Add(probe);
                    _pending.Remove(probe.Identity);
                }
            });
            return kept;
        }

        /// <summary>
        /// After the last document: looks again at input, delivery, the window and the open documents, and returns the documents
        /// left unread that are now to be read after all.
        /// </summary>
        internal IReadOnlyList<Probe> Conclude()
        {
            if (_concluded || first)
                return [];
            _concluded = true;
            var again = new List<Probe>();
            shadow.Guard(() =>
            {
                var (everyone, atEnd) = shadow.Now(ui);
                Everyone ??= everyone;
                OpenAtEnd = atEnd;
            });
            foreach (var probe in _kept)
            {
                string? reason = "cheap-read-failed";
                string key = "";
                shadow.Guard(() =>
                {
                    key = shadow._documents[probe.Identity].Key;
                    reason = shadow.Refusal(probe.Identity, key, probe.Reason, Everyone,
                        shadow.Unexplained(open) || OpenAtEnd is { } end && shadow.Unexplained(end));
                });
                if (reason is null && shadow._broken is null)
                {
                    Verdicts.Add(new(probe.Identity, key, null, null, 0, Skipped: true));
                    shadow._unchanged[probe.Identity] = Name(key);
                    continue;
                }
                var refused = probe with { Reason = reason ?? "cheap-read-failed" };
                _pending[probe.Identity] = refused;
                again.Add(refused);
            }
            _kept.Clear();
            return again;
        }

        /// <summary>After the document's full read, which took <paramref name="readMs"/>.</summary>
        internal void After(Probe? probe, ClosedStepAct.SessionModel read, double readMs)
        {
            if (probe is null)
                return;
            shadow.Guard(() =>
            {
                if (!shadow._documents.TryGetValue(probe.Identity, out var watched))
                    return;
                if (probe.First)
                {
                    watched.First = read;
                    watched.Baseline = new(read.State.Stamp, read.State.Configuration, read.Visible, read.Selection);
                    if (read.State.Dirty)
                        watched.Ineligible ??= "unsaved-at-start";
                    // A first read without the content cannot stand for a later one that compares it.
                    if (read.State.Content is null)
                        watched.Ineligible ??= "no-first-read";
                    return;
                }
                string? differs = null;
                if (probe.Reason is null && watched.First is { } earlier)
                    differs = !earlier.State.SameAs(read.State) ? "content"
                        : earlier.Visible != read.Visible ? "visibility"
                        : !earlier.Selection.SameAs(read.Selection) && !earlier.Selection.Matches(ui, read.Selection, probe.Model)
                            ? "selection" : null;
                if (first)
                    return;
                Verdicts.Add(new(probe.Identity, watched.Key, probe.Reason, differs, readMs));
                _pending.Remove(probe.Identity);
            });
        }

        /// <summary>
        /// After the last document, or after the read that failed: input, delivery, the active window and the open set may all
        /// have changed while the documents were read, and today's read checks the last two again here. A document that was asked
        /// about and never read counts too: where the rule would have skipped it, the full read it would have saved failed. One
        /// left unread because the write was cancelled says nothing about the rule, and is counted as cancelled.
        /// </summary>
        internal void End()
        {
            // Kept whatever else has failed, since these are answers already given.
            foreach (var probe in _pending.Values)
            {
                var reason = probe.Reason ?? (cancel.IsCancellationRequested ? "cancelled" : null);
                Verdicts.Add(new(probe.Identity, shadow._documents[probe.Identity].Key, reason,
                    reason is null ? "read-failed" : null, 0));
            }
            _pending.Clear();
            // A read that broke off before the last document used none of the answers that stood for a read.
            if (!_concluded)
            {
                _kept.Clear();
                _ = Conclude();
            }
        }
    }

    // The order the rule needs: subscribe, take the notice count, then the first full read.
    private void Watch(ModelDoc2 model, UiDocument identity, Watched watched)
    {
        if (!_hold.IsHolding || _hold.WasReleasedByUser)
            watched.Ineligible = "input-not-held-at-start";
        else if (model.GetSaveFlag())
            watched.Ineligible = "unsaved-at-start";
        else if (Notices is not { } notices)
            watched.Ineligible = "subscribe-failed";
        else
        {
#pragma warning disable CA1031 // A document that cannot be subscribed is read in full; the others are still asked about.
            try
            {
                _held.Add(_retain(model));
                watched.MayShow = model.GetType() != (int)swDocumentTypes_e.swDocPART;
                Subscribing(() => notices.Track(_app, model, identity, allModelItems: true, reloads: true, sketchSolves: _parts));
                watched.Notices = notices.ModelEpoch(identity.Identity);
                watched.PartSelections = notices.PartSample(identity.Identity)?.UserSelectionNotices ?? 0;
            }
            catch (Exception) { watched.Ineligible = "subscribe-failed"; }
#pragma warning restore CA1031
            var clock = Stopwatch.StartNew();
#pragma warning disable CA1031 // Dependencies that cannot be read mean the full read.
            try { watched.Dependencies = Dependencies(model); }
            catch (Exception) { watched.Dependencies = null; }
#pragma warning restore CA1031
            _cheapMs += clock.Elapsed.TotalMilliseconds;
        }
    }

    // The cheap reads first and the notice count last, so that a notice for a change they just saw has had every chance to arrive.
    private string? Ask(UiDocumentScope ui, ModelDoc2 model, UiDocument identity, Watched watched)
    {
        if (watched.Ineligible is { } never)
            return never;
        if (watched.Baseline is not { } first || Notices is not { } notices)
            return "no-first-read";
        var clock = Stopwatch.StartNew();
#pragma warning disable CA1031 // A cheap read that fails means the full read.
        try
        {
            if (model.GetSaveFlag())
                return "save-flag";
            if (model.GetUpdateStamp() != first.Stamp)
                return "stamp";
            if (KitReader.ActiveConfigurationOf(model, DocTypes.FromSolidWorks(model.GetType())) != first.Configuration)
                return "configuration";
            if (model.Visible != first.Visible)
                return "visibility";
            if (!PathIdentity.Comparer.Equals(model.GetPathName() ?? "", watched.Path) || identity.Title != first.Selection.Document.Title)
                return "path";
            var selection = UiSelection.Capture(ui, model);
            if (!first.Selection.SameAs(selection) && !first.Selection.Matches(ui, selection, model))
                return "selection";
            return notices.ModelEpoch(identity.Identity) != watched.Notices ||
                (notices.PartSample(identity.Identity)?.UserSelectionNotices ?? 0) != watched.PartSelections ? "notice" : null;
        }
        catch (Exception) { return "cheap-read-failed"; }
#pragma warning restore CA1031
        finally { _cheapMs += clock.Elapsed.TotalMilliseconds; }
    }
}
