using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SwAgent.Spikes.Spike01.Worker;

/// <summary>
/// The worker's commands. Every SolidWorks call runs on the session's STA; the line <c>call.entered</c> is written on
/// that thread immediately before the call under study and <c>call.returned</c> immediately after, so the parent can
/// kill inside the call and can tell whether it returned (SPEC/00 spike 1 step 2: "a kill counts only if returned
/// never appears").
/// </summary>
internal sealed class Commands(SwSession session, JsonLog log)
{
    private const int OpenOptions = (int)swOpenDocOptions_e.swOpenDocOptions_Silent;
    private const int HiddenOptions = (int)(swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_ReadOnly);

    /// <summary>Documents this worker opened and keeps a pointer to, by title. STA only.</summary>
    private readonly Dictionary<string, ModelDoc2> _docs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Other pointers held on purpose (the held-reference test's features). STA only.</summary>
    private readonly List<object> _held = [];

    private readonly Sta _sta = session.Sta;

    public async Task<object?> Handle(string cmd, JsonObject args)
    {
        int? id = ChildProcess.IdOf(args);
        return cmd switch
        {
            "open" => await _sta.Run(() => Open(id, Str(args, "path"), Bool(args, "hidden"))),
            "rebuild" => await _sta.Run(() => Rebuild(id, Str(args, "title"))),
            "close" => await _sta.Run(() => Close(Str(args, "title"))),
            "calibrate" => await Calibrate(id, Str(args, "path"), Int(args, "runs", 10)),
            "hold" => await _sta.Run(() => Hold(Str(args, "path"), Int(args, "features", 5))),
            "release-all" => await ReleaseAll(),
            "snap" => await session.Run(Snap.Of),
            "probe" => await Probe(Int(args, "intervalMs", 250), Int(args, "maxSeconds", 600), Bool(args, "stopOnAnswer", true)),
            "close-retry" => await CloseRetry(Strs(args, "paths"), Int(args, "intervalSeconds", 10), Int(args, "maxSeconds", 900)),
            "cleanup" => await Cleanup(),
            "heartbeat" => await Heartbeat(Target(args), Int(args, "seconds", 3)),
            "dialog" => await Dialog(id, Str(args, "text"), Target(args)),
            _ => throw new ArgumentException($"unknown command '{cmd}'"),
        };
    }

    // ---- open / rebuild / close ----------------------------------------------------------------

    /// <summary>
    /// OpenDoc6. Hidden means as HiddenDoc does it: <c>DocumentVisible(false)</c> for every type first (logged, so
    /// a kill inside the call leaves it false and the probe can see that), read-only, restored after the call.
    /// </summary>
    private OpenResult Open(int? id, string path, bool hidden)
    {
        var app = session.App;
        Dictionary<string, bool>? before = null;
        if (hidden)
        {
            before = Snap.DocTypes.ToDictionary(t => t.Name, t => app.GetDocumentVisible(t.Type));
            foreach (var (_, type) in Snap.DocTypes) app.DocumentVisible(false, type);
            log.Event("docVisible.set", new { id, value = false, before });
        }

        int errors = 0, warnings = 0;
        ModelDoc2? doc;
        double ms;
        try
        {
            log.Event("call.entered", new { id, call = "OpenDoc6", path, hidden });
            var clock = Stopwatch.StartNew();
            doc = app.OpenDoc6(path, DocType(path), hidden ? HiddenOptions : OpenOptions, "", ref errors, ref warnings);
            ms = clock.Elapsed.TotalMilliseconds;
            log.Event("call.returned", new { id, call = "OpenDoc6", ms, errors, warnings, opened = doc is not null });
        }
        finally
        {
            // Also when OpenDoc6 throws: only a kill (the case under study) may leave DocumentVisible off.
            if (before is not null)
            {
                foreach (var (name, type) in Snap.DocTypes) app.DocumentVisible(before[name], type);
                log.Event("docVisible.restored", new { id, before });
            }
        }
        if (doc is null) throw new InvalidOperationException($"OpenDoc6 opened nothing (errors {errors}, warnings {warnings}).");
        string title = doc.GetTitle();
        if (!_docs.TryAdd(title, doc)) Snap.Release(doc); // already held: keep one pointer
        return new OpenResult(title, ms, errors, warnings);
    }

    private RebuildResult Rebuild(int? id, string title)
    {
        var doc = _docs.TryGetValue(title, out var d) ? d : throw new InvalidOperationException($"{title} is not held by this worker.");
        log.Event("call.entered", new { id, call = "ForceRebuild3", title });
        var clock = Stopwatch.StartNew();
        bool ok = doc.ForceRebuild3(false);
        double ms = clock.Elapsed.TotalMilliseconds;
        log.Event("call.returned", new { id, call = "ForceRebuild3", ms, ok });
        return new RebuildResult(title, ms, ok);
    }

    /// <summary>Drops this worker's pointer first (SolidWorks will not close a document a client holds), then QuitDoc.</summary>
    private object Close(string title)
    {
        var app = session.App;
        string path = "";
        if (_docs.Remove(title, out var doc))
        {
            path = doc.GetPathName();
            ReleaseFully(doc);
        }
        app.QuitDoc(title);
        bool open = path.Length > 0 ? IsOpen(app, path) : IsOpen(app, title);
        return new { title, closed = !open };
    }

    // ---- step 1: calibration -------------------------------------------------------------------

    private async Task<object> Calibrate(int? id, string path, int runs)
    {
        var samples = new Dictionary<string, List<double>> { ["openHidden"] = [], ["openVisible"] = [], ["rebuild"] = [] };
        foreach (var (kind, hidden) in new[] { ("openHidden", true), ("openVisible", false) })
        {
            for (int i = 1; i <= runs; i++)
            {
                double ms = await _sta.Run(() =>
                {
                    var opened = Open(id, path, hidden);
                    Close(opened.Title);
                    return opened.Ms;
                });
                samples[kind].Add(ms);
                log.Event("calibrate.sample", new { id, kind, i, ms });
            }
        }

        string heavyTitle = await _sta.Run(() => Open(id, path, false).Title);
        for (int i = 1; i <= runs; i++)
        {
            double ms = await _sta.Run(() => Rebuild(id, heavyTitle).Ms);
            samples["rebuild"].Add(ms);
            log.Event("calibrate.sample", new { id, kind = "rebuild", i, ms });
        }
        await _sta.Run(() => Close(heavyTitle));

        return new
        {
            medianMs = samples.ToDictionary(s => s.Key, s => Median(s.Value)),
            samples,
        };
    }

    private static double Median(List<double> values)
    {
        var sorted = values.Order().ToList();
        int n = sorted.Count;
        return n == 0 ? double.NaN : n % 2 == 1 ? sorted[n / 2] : (sorted[(n / 2) - 1] + sorted[n / 2]) / 2;
    }

    // ---- step 3: held reference ----------------------------------------------------------------

    /// <summary>
    /// Opens the assembly hidden and read-only and keeps the ModelDoc2 and its first few features. Returns the paths
    /// the open added to the session (the assembly first, then what it dragged in), for the closer.
    /// </summary>
    private object Hold(string path, int featureCount)
    {
        var app = session.App;
        var before = Snap.Of(app).Documents.Select(d => d.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string title = Open(null, path, hidden: true).Title;
        var doc = _docs[title];

        var names = new List<string>();
        var f = doc.FirstFeature() as Feature;
        while (f is not null && names.Count < featureCount)
        {
            _held.Add(f);
            names.Add($"{f.Name} ({f.GetTypeName2()})");
            f = f.GetNextFeature() as Feature;
        }
        Snap.Release(f); // the one after the last kept

        // Only the spike's own files: something else that appeared meanwhile (a user's file sent to this instance)
        // is never handed to the closer.
        var after = Snap.Of(app);
        var added = after.Documents.Where(d => d.Path.Length > 0 && !before.Contains(d.Path) && OwnDocuments.IsOwnPath(d.Path))
            .Select(d => d.Path).ToList();
        added.Sort((a, b) => string.Equals(a, path, StringComparison.OrdinalIgnoreCase) ? -1
                           : string.Equals(b, path, StringComparison.OrdinalIgnoreCase) ? 1 : 0);
        log.Event("hold.holding", new { title, features = names, documentsAdded = added });
        return new { title, features = names, documentsAdded = added, snapshot = after };
    }

    /// <summary>Releases every pointer this worker holds, then runs the finalizers so nothing is left to the GC.</summary>
    public async Task<object> ReleaseAll()
    {
        int count = await _sta.Run(() =>
        {
            int n = _held.Count + _docs.Count;
            foreach (var o in _held) ReleaseFully(o);
            foreach (var d in _docs.Values) ReleaseFully(d);
            _held.Clear();
            _docs.Clear();
            return n;
        });
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        log.Event("released", new { pointers = count });
        return new { pointers = count };
    }

    /// <summary>
    /// The new client's closing loop: QuitDoc on every still-open path, in the order given (the assembly first),
    /// at once and then every <paramref name="intervalSeconds"/> until all are closed or <paramref name="maxSeconds"/>
    /// have passed. Openness is read with GetOpenDocumentByName and the pointer released at once, so the probe never
    /// holds what it waits to close.
    /// </summary>
    private async Task<object> CloseRetry(IReadOnlyList<string> requested, int intervalSeconds, int maxSeconds)
    {
        // QuitDoc discards: only the spike's own files are ever closed, whatever the parent asked for.
        var paths = requested.Where(OwnDocuments.IsOwnPath).ToList();
        var refused = requested.Where(p => !OwnDocuments.IsOwnPath(p)).ToList();
        if (refused.Count > 0) log.Event("close.refusedForeign", new { paths = refused });
        var closedAt = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in paths) closedAt[p] = null;
        var clock = Stopwatch.StartNew();
        for (int round = 1; ; round++)
        {
            var results = await _sta.Run(() =>
            {
                var app = session.App;
                var rows = new List<object>();
                foreach (var p in paths.Where(p => closedAt[p] is null))
                {
                    bool wasOpen = IsOpen(app, p);
                    string? title = wasOpen ? TitleOf(app, p) : null;
                    string? error = null;
                    if (wasOpen)
                    {
                        try
                        {
                            app.QuitDoc(p);
                            if (IsOpen(app, p) && title is not null) app.QuitDoc(title);
                        }
                        catch (COMException ex) { error = ComErrors.Hex(ex.HResult); }
                    }
                    bool open = IsOpen(app, p);
                    if (!open) closedAt[p] = JsonLog.Now();
                    rows.Add(new { path = p, title, wasOpen, closedNow = wasOpen && !open, error });
                }
                return rows;
            });
            log.Event("close.round", new { round, seconds = Math.Round(clock.Elapsed.TotalSeconds, 1), results });
            if (closedAt.Values.All(v => v is not null) || clock.Elapsed.TotalSeconds >= maxSeconds) break;
            await Task.Delay(TimeSpan.FromSeconds(intervalSeconds));
        }
        return new
        {
            closedAt,
            stillOpen = closedAt.Where(kv => kv.Value is null).Select(kv => kv.Key).ToList(),
            refused,
            seconds = clock.Elapsed.TotalSeconds,
        };
    }

    // ---- probing and cleanup -------------------------------------------------------------------

    /// <summary>
    /// <c>RevisionNumber</c> every <paramref name="intervalMs"/>: each attempt's start and end are logged, so an
    /// attempt that blocks shows as a start with no end. Run with a zero retry window, a rejection fails the attempt
    /// at once instead of being retried inside it.
    /// </summary>
    private async Task<object> Probe(int intervalMs, int maxSeconds, bool stopOnAnswer)
    {
        var clock = Stopwatch.StartNew();
        string? firstAnswer = null;
        int attempts = 0, answered = 0;
        while (clock.Elapsed.TotalSeconds < maxSeconds)
        {
            int n = ++attempts;
            var started = Stopwatch.StartNew();
            log.Event("probe.attempt.start", new { n });
            try
            {
                string revision = await _sta.Run(() => session.App.RevisionNumber());
                answered++;
                firstAnswer ??= JsonLog.Now();
                log.Event("probe.attempt.end", new { n, ok = true, ms = started.Elapsed.TotalMilliseconds, revision });
                if (stopOnAnswer) break;
            }
            catch (COMException ex)
            {
                log.Event("probe.attempt.end", new { n, ok = false, ms = started.Elapsed.TotalMilliseconds, hresult = ComErrors.Hex(ex.HResult) });
            }
            int wait = intervalMs - (int)started.ElapsedMilliseconds;
            if (wait > 0) await Task.Delay(wait);
        }
        return new { firstAnswer, attempts, answered, seconds = clock.Elapsed.TotalSeconds };
    }

    /// <summary>
    /// What a journal replay would do after a kill (DESIGN.md §7.5): close the harness's own documents (QuitDoc, no
    /// save) and set DocumentVisible back to true for every type. Only ever run in the harness's own instance, and
    /// only documents under the spikes' folder are closed: anything else open there (a user's file an Explorer
    /// double-click sent to this instance) is left exactly as it is and reported as <c>foreign</c>, for the parent to
    /// ask the user about. If the open documents cannot all be read, <c>foreign</c> is null, <c>readable</c> false and
    /// <c>clean</c> false: unknown counts as foreign.
    /// </summary>
    private async Task<object> Cleanup()
    {
        await ReleaseAll();
        return await _sta.Run(() =>
        {
            var app = session.App;
            OwnedInstances.Require(session.Pid);
            var before = Snap.Of(app);
            foreach (var (_, type) in Snap.DocTypes) app.DocumentVisible(true, type);
            for (int pass = 0; pass < 3; pass++)
            {
                var now = Snap.Of(app);
                var own = now.Documents.Where(d => OwnDocuments.IsOwnIn(d, now.Pid)).ToList();
                if (own.Count == 0) break;
                foreach (var d in own.OrderByDescending(d => d.Type == (int)swDocumentTypes_e.swDocDRAWING)
                                     .ThenByDescending(d => d.Type == (int)swDocumentTypes_e.swDocASSEMBLY))
                {
                    try { app.QuitDoc(d.Title); }
                    catch (COMException ex) { log.Event("cleanup.quitDocFailed", new { d.Title, hresult = ComErrors.Hex(ex.HResult) }); }
                }
            }
            var after = Snap.Of(app);
            bool readable = after.Readable && after.Pid == session.Pid;
            var foreign = readable ? OwnDocuments.ForeignOrUnknown(after) : null;
            bool clean = readable
                         && after.Documents.All(d => !OwnDocuments.IsOwnIn(d, after.Pid))
                         && after.DocumentVisible.Values.All(v => v == true);
            return new { before, after, readable, foreign, clean };
        });
    }

    // ---- step 4 and 5: behind a dialog ---------------------------------------------------------

    /// <summary>A control: heartbeats while the STA is idle, which the pump should take within milliseconds.</summary>
    private async Task<object> Heartbeat(HeartbeatTarget target, int seconds)
    {
        _sta.Filter.TakeStats();
        int posted = await PostHeartbeats(target, TimeSpan.FromSeconds(seconds), CancellationToken.None);
        return new { target = target.ToString(), posted, filter = _sta.Filter.TakeStats() };
    }

    /// <summary>
    /// <c>Dialogs.Raise</c> on the STA, with another thread posting a heartbeat to the STA every second (one
    /// outstanding at a time) until the call returns. The filter logs every MessagePending and RetryRejectedCall.
    /// </summary>
    private async Task<object> Dialog(int? id, string text, HeartbeatTarget target)
    {
        _sta.Filter.TakeStats();
        using var stop = new CancellationTokenSource();
        var poster = target == HeartbeatTarget.None
            ? Task.FromResult(0)
            : Task.Run(() => PostHeartbeats(target, Timeout.InfiniteTimeSpan, stop.Token));
        var clock = Stopwatch.StartNew();
        int result;
        try
        {
            result = await _sta.Run(() =>
            {
                log.Event("call.entered", new { id, call = "SendMsgToUser2", heartbeat = target.ToString() });
                int r = Dialogs.Raise(session, text);
                log.Event("call.returned", new { id, call = "SendMsgToUser2", result = r, resultName = ((swMessageBoxResult_e)r).ToString() });
                return r;
            });
        }
        finally
        {
            await stop.CancelAsync();
        }
        int posted = await poster;
        double seconds = clock.Elapsed.TotalSeconds;
        var stats = _sta.Filter.TakeStats();
        return new
        {
            result,
            heartbeat = target.ToString(),
            seconds,
            heartbeatsPosted = posted,
            filter = stats,
            messagePendingPerSecond = seconds > 0 ? stats.MessagePending / seconds : 0,
        };
    }

    private async Task<int> PostHeartbeats(HeartbeatTarget target, TimeSpan duration, CancellationToken ct)
    {
        int posted = 0;
        var clock = Stopwatch.StartNew();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (duration == Timeout.InfiniteTimeSpan || clock.Elapsed < duration)
            {
                if (_sta.PostHeartbeat(target)) posted++;
                if (!await timer.WaitForNextTickAsync(ct)) break;
            }
        }
        catch (OperationCanceledException) { }
        return posted;
    }

    // ---- helpers -------------------------------------------------------------------------------

    private static int DocType(string path) => Path.GetExtension(path).ToUpperInvariant() switch
    {
        ".SLDPRT" => (int)swDocumentTypes_e.swDocPART,
        ".SLDASM" => (int)swDocumentTypes_e.swDocASSEMBLY,
        ".SLDDRW" => (int)swDocumentTypes_e.swDocDRAWING,
        _ => throw new ArgumentException($"Not a SolidWorks document: {path}"),
    };

    /// <summary>HiddenDoc.IsOpen: the pointer GetOpenDocumentByName returns is released at once.</summary>
    private static bool IsOpen(ISldWorks app, string name)
    {
        object? doc = null;
        try { return (doc = app.GetOpenDocumentByName(name)) is not null; }
        finally { Snap.Release(doc); }
    }

    private static string? TitleOf(ISldWorks app, string path)
    {
        object? doc = null;
        try { return (doc = app.GetOpenDocumentByName(path)) is ModelDoc2 m ? m.GetTitle() : null; }
        finally { Snap.Release(doc); }
    }

    private static void ReleaseFully(object o)
    {
        if (Marshal.IsComObject(o)) Marshal.FinalReleaseComObject(o);
    }

    private static string Str(JsonObject a, string key) =>
        a[key]?.GetValue<string>() ?? throw new ArgumentException($"missing '{key}'");

    private static bool Bool(JsonObject a, string key, bool fallback = false) => a[key]?.GetValue<bool>() ?? fallback;

    private static int Int(JsonObject a, string key, int fallback) => a[key]?.GetValue<int>() ?? fallback;

    private static List<string> Strs(JsonObject a, string key) =>
        a[key] is JsonArray arr ? arr.Select(n => n!.GetValue<string>()).ToList() : throw new ArgumentException($"missing '{key}'");

    private static HeartbeatTarget Target(JsonObject a) =>
        Enum.Parse<HeartbeatTarget>(a["heartbeat"]?.GetValue<string>() ?? "None", ignoreCase: true);
}

internal sealed record OpenResult(string Title, double Ms, int Errors, int Warnings);

internal sealed record RebuildResult(string Title, double Ms, bool Ok);
