using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SwAgent.Spikes.Spike05;

/// <summary>
/// Spike 5 (SPEC/00 spike 5), in three parts, each mixing automated steps with steps the user does in the spike's own
/// SolidWorks (<see cref="UserPrompt.Step"/>: instructions in the terminal, Enter when done, then one line on what
/// they saw):
/// <list type="bullet">
/// <item>A: the part opened hidden and read-only, as <c>HiddenDoc</c> does; the user opens it with File > Open, then
/// the assembly; then <c>QuitDoc</c> on the part.</item>
/// <item>B: the assembly opened hidden and read-only (dragging its parts in); the user opens one of those parts and
/// tries to save it; then <c>QuitDoc</c> on the assembly.</item>
/// <item>C: <c>DocumentVisible(false)</c> held for 30 s while the user opens a part (a) with File > Open and (b) by
/// double-clicking it in Explorer; for (b) which SolidWorks received it.</item>
/// <item>D (only when named): the follow-up P5-6 (D1 to D5), in <c>PartD.cs</c>.</item>
/// </list>
/// After every step the API's view is recorded (<c>state</c> events): every open document, visible and read-only
/// flags (<c>IsOpenedReadOnly</c>, <c>IsOpenedViewOnly</c>; the 2024 interop has no <c>GetReadOnlyState</c>), whether a
/// model view exists, the assembly's components, and the instance's windows. Nothing is ever closed while the user may
/// be acting without saying so first and waiting for Enter, and every close and QuitDoc goes through
/// <see cref="OwnOnly"/> (only while every open document is the spike's own).
/// </summary>
internal sealed partial class Runner(Options o, JsonLog log, Sta sta, string runId, string runDir, CancellationToken ct)
{
    public const string SummaryFile = "spike05-summary.json";

    private readonly JsonObject _summary = new() { ["runId"] = runId, ["started"] = JsonLog.Now() };
    private SwSession? _sw;
    private bool _userInvolved;

    private SwSession Sw => _sw ?? throw new InvalidOperationException("SolidWorks is not running.");

    private TimeSpan CallTimeout => TimeSpan.FromMinutes(o.CallTimeoutMinutes);

    public async Task<int> Run()
    {
        _summary["options"] = JsonLog.ToNode(o);
        log.Event("run.begin", new { runId, runDir, options = o });
        try
        {
            _sw = await SwSession.Start(sta, log, o.Policy, runId, o.Version, ct: ct);
            var fx = await Fixtures.Create(Sw, SpikePaths.FixturesFolder(runId), log,
                new FixtureOptions { HeavyFirstPerSide = 20, HeavyAttempts = 1 }, ct);
            _summary["fixtures"] = JsonLog.ToNode(fx);
            await Restart("a fresh instance for the user's steps, holding nothing from the fixture build");

            await Introduce(fx, "intro");
            if (o.Parts.Contains('A')) _summary["partA"] = await PartA(fx);
            if (o.Parts.Contains('B')) _summary["partB"] = await PartB(fx);
            if (o.Parts.Contains('C'))
            {
                _summary["partC_fileOpen"] = await PartCFileOpen(fx);
                _summary["partC_explorer"] = await PartCExplorer(fx);
            }
            if (o.Parts.Contains('D')) _summary["partD"] = await PartD(fx, o.Parts.Overlaps(['A', 'B', 'C']));
            _summary["outcome"] = "completed";
            return 0;
        }
        catch (Exception ex)
        {
            _summary["outcome"] = $"failed: {ex.GetType().Name}: {ex.Message}";
            throw;
        }
        finally
        {
            // Normally restored already; if it could not be, say so loudly before anything else.
            bool visibilityBack = VisibilityWindow.RestoreActiveBlocking(TimeSpan.FromMinutes(1));
            _summary["visibilityRestored"] = visibilityBack;
            if (!visibilityBack) VisibilityWindow.WarnNotRestored();
            if (_sw is not null)
            {
                await AnnounceStop();
                try { await _sw.Stop(); }
                catch (Exception ex) { log.Event("sw.stopFailed", new { pid = _sw.Pid, error = ex.Message }); }
            }
            _summary["finished"] = JsonLog.Now();
            await File.WriteAllTextAsync(Path.Combine(runDir, SummaryFile), _summary.ToJsonString(new() { WriteIndented = true }), CancellationToken.None);
            log.Event("run.summary", new { file = Path.Combine(runDir, SummaryFile) });
        }
    }

    // ---- the user ---------------------------------------------------------------------------------

    private async Task Introduce(FixtureSet fx, string what)
    {
        _userInvolved = true;
        await UserPrompt.Step(log, what,
            $"""
            The spike's SolidWorks {(int)o.Version} is running, minimised: PID {Sw.Pid}. The steps below happen in that
            window only. Bring it up yourself from the taskbar (the spike never moves the mouse or the focus). If more
            than one SolidWorks button is in the taskbar, this one is the SolidWorks {(int)o.Version} started last.

            The files you will open are the spike's own test files in:
              {fx.Folder}
            Please do not open any other file in this SolidWorks, and none of yours.
            """, askWhatYouSaw: false, ct);
    }

    private Task<string> User(string what, string instructions) =>
        UserPrompt.Step(log, what, instructions, askWhatYouSaw: true, ct);

    /// <summary>Says what the spike is about to close and waits for Enter, so nothing closes under the user's hands.</summary>
    private Task<string> Announce(string what, string text) =>
        UserPrompt.Step(log, what, text + "\nPlease keep your hands off SolidWorks until the spike asks for you again.", askWhatYouSaw: false, ct);

    private async Task AnnounceStop()
    {
        if (!_userInvolved || _sw is null || _sw.HasExited) return;
        if (ct.IsCancellationRequested)
        {
            await Console.Error.WriteLineAsync($"Stopping: the spike now closes its SolidWorks (PID {_sw.Pid}) without saving its test files.");
            return;
        }
        try
        {
            await Announce("stop",
                $"The spike is done with its SolidWorks (PID {_sw.Pid}) and will close it now, discarding any change to its " +
                "test files. If you opened a file of your own in it, save and close it first.");
        }
        catch (OperationCanceledException) { /* Ctrl+C at the prompt: close anyway, as asked */ }
        catch (EndOfStreamException)
        {
            // Nobody can answer the announcement. Stop closes only the spike's own documents and asks (in the terminal)
            // about anything else, so closing is still the safe end.
            await Console.Error.WriteLineAsync($"The terminal's input ended: the spike closes its SolidWorks (PID {_sw.Pid}) without the announcement.");
        }
    }

    // ---- part A ---------------------------------------------------------------------------------------

    private async Task<JsonObject> PartA(FixtureSet fx)
    {
        var a = new JsonObject();
        log.Event("partA.begin");
        a["hiddenOpen"] = JsonLog.ToNode(await HiddenOpen(fx.Part));
        a["afterHiddenOpen"] = await State("A.afterHiddenOpen", fx.Part);

        a["userOpensPart"] = await User("A1-open-part",
            $"""
            In the spike's SolidWorks (PID {Sw.Pid}), use File > Open to open this part, as you would open any file:
              {fx.Part}
            (The spike has it open already, hidden and read-only.) Change nothing yet. Look at the title bar and at
            any message SolidWorks shows.
            """);
        a["afterUserOpensPart"] = await State("A.afterUserOpensPart", fx.Part);

        a["partFileBefore"] = JsonLog.ToNode(Stamp(fx.Part));
        a["userSavesPart"] = await User("A1b-try-to-save-part",
            $"""
            Now, to see whether that part is read-only for you: make one small change (for example, rename a feature
            in the FeatureManager tree) and press Ctrl+S. Note what SolidWorks says, and whether the title bar
            changes. It is the spike's test file; saving it is fine.
            """);
        a["afterUserSavesPart"] = await State("A.afterUserSavesPart", fx.Part);
        a["partFileAfter"] = JsonLog.ToNode(Stamp(fx.Part));

        a["userOpensAssembly"] = await User("A2-open-assembly",
            $"""
            Now use File > Open to open the assembly that uses that part:
              {fx.Assembly}
            Change nothing. Look at the title bars and any message.
            """);
        a["afterUserOpensAssembly"] = await State("A.afterUserOpensAssembly", fx.Part, fx.Assembly);

        await Announce("A3-before-quitdoc",
            $"Next the spike calls QuitDoc on {Path.GetFileName(fx.Part)}, the document it opened hidden, as the product " +
            "does when it is done with one. A window may close in front of you: that is what is measured.");
        a["quitDoc"] = JsonLog.ToNode(await OwnOnly.Run(Sw, "spike 5 part A QuitDoc", app => QuitDoc(app, fx.Part), CallTimeout, ct));
        a["afterQuitDoc"] = await State("A.afterQuitDoc", fx.Part, fx.Assembly);
        a["userAfterQuitDoc"] = await User("A4-after-quitdoc",
            "Look at SolidWorks without changing anything: is the part's window still there? Is the assembly still open, and does it still show the part?");

        a["closed"] = await CloseAll(fx, "A5-close");
        return a;
    }

    // ---- part B ---------------------------------------------------------------------------------------

    private async Task<JsonObject> PartB(FixtureSet fx)
    {
        var b = new JsonObject();
        log.Event("partB.begin");
        string[] all = [fx.Assembly, fx.Part, fx.PartB, fx.ThirdPart];
        b["hiddenOpen"] = JsonLog.ToNode(await HiddenOpen(fx.Assembly));
        b["afterHiddenOpen"] = await State("B.afterHiddenOpen", all);
        b["partBFileBefore"] = JsonLog.ToNode(Stamp(fx.PartB));

        b["userOpensPartB"] = await User("B1-open-dragged-in-part",
            $"""
            The spike has opened the assembly hidden and read-only, which also loaded its parts. In the spike's
            SolidWorks (PID {Sw.Pid}), use File > Open to open one of those parts:
              {fx.PartB}
            Look at the title bar and any message. Then, to see whether you can save it: make one small change (for
            example, rename a feature in the FeatureManager tree) and press Ctrl+S. Note what SolidWorks says. It is
            the spike's test file; saving it is fine.
            """);
        b["afterUserOpensPartB"] = await State("B.afterUserOpensPartB", all);
        b["partBFileAfter"] = JsonLog.ToNode(Stamp(fx.PartB));

        await Announce("B2-before-quitdoc",
            $"Next the spike calls QuitDoc on {Path.GetFileName(fx.Assembly)}, the assembly it opened hidden. Your window " +
            $"of {Path.GetFileName(fx.PartB)} may change or close: that is what is measured.");
        b["quitDoc"] = JsonLog.ToNode(await OwnOnly.Run(Sw, "spike 5 part B QuitDoc", app => QuitDoc(app, fx.Assembly), CallTimeout, ct));
        b["afterQuitDoc"] = await State("B.afterQuitDoc", all);
        b["userAfterQuitDoc"] = await User("B3-after-quitdoc",
            $"Look at SolidWorks without changing anything: is {Path.GetFileName(fx.PartB)} still open in front of you, and does its title bar look as before?");

        b["closed"] = await CloseAll(fx, "B4-close");
        return b;
    }

    // ---- part C ---------------------------------------------------------------------------------------

    private async Task<JsonObject> PartCFileOpen(FixtureSet fx)
    {
        var c = new JsonObject();
        log.Event("partC.fileOpen.begin");
        await UserPrompt.Step(log, "C1-before-window",
            $"""
            When you press Enter, the spike makes its SolidWorks (PID {Sw.Pid}) open every new document hidden, for
            {o.RaceSeconds} seconds, and counts down here. Within those {o.RaceSeconds} seconds, use File > Open in
            that SolidWorks to open:
              {fx.PartB}
            Then watch SolidWorks until the countdown here ends.
            """, askWhatYouSaw: false, ct);
        c["window"] = await HiddenWindow("C.fileOpen");
        c["afterWindow"] = await State("C.fileOpen.afterWindow", fx.PartB);
        c["user"] = await User("C2-after-window",
            "Did the part open? Did you see its window during the countdown, or after it ended? (Change nothing.)");
        c["closed"] = await CloseAll(fx, "C3-close");
        return c;
    }

    private async Task<JsonObject> PartCExplorer(FixtureSet fx)
    {
        var c = new JsonObject();
        var attempts = new JsonArray();
        c["attempts"] = attempts;
        log.Event("partC.explorer.begin");
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            var result = new JsonObject { ["attempt"] = attempt };
            attempts.Add(result);
            await UserPrompt.Step(log, "C4-prepare-explorer",
                $"""
                Next, the same {o.RaceSeconds}-second window, but you open the file from Explorer. First open a File
                Explorer window yourself at:
                  {fx.Folder}
                and find {Path.GetFileName(fx.HeavyPart)} in it, but do not open it yet. Press Enter here; then, within
                {o.RaceSeconds} seconds, double-click {Path.GetFileName(fx.HeavyPart)} in Explorer, and wait here until
                the countdown ends. (With three SolidWorks versions installed, Windows may send the file to another
                SolidWorks or start a new one: which one receives it is what is recorded.)
                """, askWhatYouSaw: false, ct);

            var before = ProcessInfo.SolidWorksProcesses();
            result["solidWorksBefore"] = JsonLog.ToNode(before);
            result["window"] = await HiddenWindow("C.explorer");

            // The double-click may land late (a new SolidWorks takes a while): look for up to 30 s more, reading only.
            DocInfo? arrived = null;
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < TimeSpan.FromSeconds(30) && (arrived = await Call(app => Docs.Describe(app, fx.HeavyPart))) is null)
                await Task.Delay(1000, ct);
            var after = ProcessInfo.SolidWorksProcesses();
            var appeared = after.Where(p => before.All(b => b.Pid != p.Pid)).ToList();
            result["solidWorksAfter"] = JsonLog.ToNode(after);
            result["newSolidWorks"] = JsonLog.ToNode(appeared.Select(p => new { p.Pid, p.ImagePath, version = SwInstalls.FromImagePath(p.ImagePath)?.ToString() }));
            result["receivedBySpikeInstance"] = arrived is not null;
            result["afterWindow"] = await State("C.explorer.afterWindow", fx.HeavyPart);
            result["user"] = await User("C5-after-window",
                "Where did the part open: in the spike's SolidWorks, in another SolidWorks window, in a new SolidWorks, or nowhere? Did you see its window?");
            log.Event("partC.explorer.attempt", new { attempt, receivedBySpikeInstance = arrived is not null, newSolidWorks = appeared.Select(p => p.Pid) });

            if (arrived is not null)
            {
                result["closed"] = await CloseAll(fx, "C6-close");
                result["discarded"] = false;
                break;
            }

            // SPEC/00: a run that missed the test instance is discarded and repeated after the user sets the file
            // association to 2026. A SolidWorks the double-click started is not the spike's: it is never touched.
            result["discarded"] = true;
            if (appeared.Count > 0)
            {
                await Console.Error.WriteLineAsync(
                    "The file went to a SolidWorks the spike did not start: " +
                    string.Join(", ", appeared.Select(p => $"PID {p.Pid} ({p.ImagePath})")) +
                    ". The spike will never touch it; please close it yourself (the test file needs no saving).");
            }
            bool again = attempt < 3 && await UserPrompt.YesNo(log, "C-repeat",
                $"This attempt missed the spike's SolidWorks (PID {Sw.Pid}) and is discarded. To repeat it, first make " +
                ".SLDPRT files open with SolidWorks 2026 (in Explorer: right-click the file > Open with > Choose another " +
                "app > SOLIDWORKS 2026, with \"Always\"), and close any SolidWorks the double-click started. Repeat now?", ct);
            if (!again) break;
        }
        return c;
    }

    /// <summary>DocumentVisible(false) for <see cref="Options.RaceSeconds"/>, counted down in the terminal; always
    /// restored (<see cref="VisibilityWindow"/>). No other call is made meanwhile, so nothing queues ahead of the
    /// restore. If visibility cannot be given back, the run ends here: the next steps would have the user open files in
    /// a SolidWorks that opens everything hidden (the run's finally warns, announces and closes it).</summary>
    private async Task<JsonObject> HiddenWindow(string label)
    {
        var result = new JsonObject();
        var clock = Stopwatch.StartNew();
        var window = await VisibilityWindow.Begin(Sw, log, CallTimeout);
        await using (window)
        {
            result["hiddenAt"] = JsonLog.Now();
            for (int left = o.RaceSeconds; left > 0; left -= Math.Min(5, left))
            {
                await Console.Error.WriteLineAsync($"  New documents are hidden: {left} s left.");
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(5, left)), ct);
            }
            result["restoreRequestedAt"] = JsonLog.Now();
        }
        // DisposeAsync cannot return the outcome; Restore is idempotent and hands back the same one.
        bool visibilityBack = await window.Restore();
        result["visibilityBack"] = visibilityBack;
        result["restoredAt"] = JsonLog.Now();
        result["seconds"] = Math.Round(clock.Elapsed.TotalSeconds, 2);
        log.Event("visibility.window", new { label, window = result.DeepClone() });
        if (!visibilityBack)
        {
            throw new InvalidOperationException(
                $"Document visibility could not be given back after the hidden window ({label}) in the spike's SolidWorks " +
                $"(PID {Sw.Pid}); it may open every document hidden, so the run ends here.");
        }
        await Console.Error.WriteLineAsync("  The window is over: new documents are visible again.");
        return result;
    }

    // ---- SolidWorks work --------------------------------------------------------------------------------

    private Task<T> Call<T>(Func<ISldWorks, T> work) => Sw.Run(work).WaitAsync(CallTimeout, ct);

    private async Task Restart(string reason)
    {
        log.Event("sw.restart", new { reason });
        var old = _sw;
        _sw = null;
        if (old is not null) await old.Stop();
        ct.ThrowIfCancellationRequested();
        _sw = await SwSession.Start(sta, log, o.Policy, runId, o.Version, ct: ct);
    }

    /// <summary>
    /// As HiddenDoc: every document type hidden, OpenDoc6 silent and read-only, visibility restored, all in one STA work
    /// item (no window for anyone else to fall into). The document stays open; the pointer is released. Each type's
    /// restore is tried on its own and a failure is logged; if any failed, the restore is retried as the 30-second
    /// window's is (<see cref="VisibilityWindow.RestoreWithRetry"/>). An exception from the open itself is thrown only
    /// after that, unmasked.
    /// </summary>
    /// <remarks>
    /// The open is marked in progress (<see cref="VisibilityWindow.MarkHiddenOpen"/>) for as long as it truly runs, so a
    /// second Ctrl+C waits for it and warns if it does not end. If visibility cannot be given back, the run ends here:
    /// the user would otherwise be asked to File > Open in a SolidWorks that opens everything hidden. The finally block
    /// of <see cref="Run"/> then warns, announces, and closes the spike's SolidWorks through the normal safe path.
    /// </remarks>
    private async Task<OpenResult> HiddenOpen(string path) =>
        (await HiddenOpenCore(path, swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_ReadOnly, null)).Open;

    /// <summary>
    /// <see cref="HiddenOpen"/> with the open's options given, and for part D3: <paramref name="window"/> adds work done
    /// in the same STA work item (<see cref="HiddenWindowWork"/>): something said once every type is hidden, more work
    /// after the open while still hidden (the clock started at the hide), and a listing read right after the restore.
    /// Returns the open and what the window recorded (times, the extra work's result, the listing), or null without it.
    /// </summary>
    private async Task<(OpenResult Open, JsonObject? Window)> HiddenOpenCore(string path, swOpenDocOptions_e options, HiddenWindowWork? window)
    {
        var mark = VisibilityWindow.MarkHiddenOpen(Sw.Pid);
        var (result, error, visibilityBack, record) = await HiddenOpenToEnd(path, options, window, mark).WaitAsync(CallTimeout, ct);
        if (!visibilityBack)
        {
            log.Event("hiddenOpen.visibilityNotBack", new { path, pid = Sw.Pid, openError = error?.Message });
            throw new InvalidOperationException(
                $"Document visibility could not be given back after the hidden open of {Path.GetFileName(path)} in the spike's " +
                $"SolidWorks (PID {Sw.Pid}); it may open every document hidden, so the run ends here.");
        }
        if (error is not null) ExceptionDispatchInfo.Throw(error);
        return (result!, record);
    }

    /// <summary>Extra work inside a hidden open's window (part D3). <see cref="OnHidden"/> runs on the STA once every type
    /// is hidden, before the open (no COM call); <see cref="AfterOpen"/> after the open, still hidden, with a clock started
    /// at the hide; then, right after the restore, the open documents are listed in the same work item.</summary>
    private sealed record HiddenWindowWork(Action? OnHidden, Func<ISldWorks, Stopwatch, object?>? AfterOpen);

    /// <summary>The hidden open from start to end, not cancellable, so it always ends <paramref name="mark"/> when the
    /// STA work (and any retried restore) has really finished, even after the caller stopped waiting.</summary>
    private async Task<(OpenResult? Result, Exception? Error, bool VisibilityBack, JsonObject? Window)> HiddenOpenToEnd(
        string path, swOpenDocOptions_e options, HiddenWindowWork? window, VisibilityWindow.HiddenOpenMark mark)
    {
        bool back = false;
        try
        {
            var (result, before, failures, error, record) = await Sw.Run(app => HiddenOpenOnSta(app, path, options, window)).ConfigureAwait(false);
            back = failures.Count == 0;
            if (!back)
            {
                log.Event("hiddenOpen.restoreFailed", new { path, failures });
                back = await VisibilityWindow.RestoreWithRetry(Sw, log, before).ConfigureAwait(false);
            }
            if (record is not null) log.Event("hiddenOpen.window", new { path, window = record.DeepClone() });
            return (result, error, back, record);
        }
        catch (Exception ex) when (ex is COMException or InvalidComObjectException)
        {
            back = true; // thrown while reading the old values, before anything was hidden
            return (null, ex, true, null);
        }
        finally
        {
            mark.Finish(back);
        }
    }

    private static (OpenResult? Result, Dictionary<int, bool> Before, List<string> Failures, Exception? Error, JsonObject? Window) HiddenOpenOnSta(
        ISldWorks app, string path, swOpenDocOptions_e options, HiddenWindowWork? window)
    {
        var before = Snap.DocTypes.ToDictionary(t => t.Type, t => app.GetDocumentVisible(t.Type)); // nothing changed yet if this throws
        OpenResult? result = null;
        Exception? error = null;
        var record = window is null ? null : new JsonObject();
        var clock = new Stopwatch();
        try
        {
            foreach (var (_, type) in Snap.DocTypes) app.DocumentVisible(false, type);
            clock.Start();
            if (record is not null) record["hiddenAt"] = JsonLog.Now();
            window?.OnHidden?.Invoke();
            result = Docs.Open(app, path, options);
            if (record is not null) record["openReturnedAt"] = JsonLog.Now();
            if (window?.AfterOpen is { } more && record is not null) record["afterOpen"] = JsonLog.ToNode(more(app, clock));
        }
        catch (Exception ex)
        {
            error = ex;
        }
        var failures = new List<string>();
        foreach (var (type, visible) in before)
        {
            try { app.DocumentVisible(visible, type); }
            catch (Exception ex) when (ex is COMException or InvalidComObjectException)
            {
                failures.Add($"type {type}: 0x{ex.HResult:X8} {ex.Message}");
            }
        }
        if (record is not null)
        {
            record["restoredAt"] = JsonLog.Now();
            record["hiddenSeconds"] = Math.Round(clock.Elapsed.TotalSeconds, 3);
            // The listing P5-2's cut-off is about: read at once, in the same work item, as the product would.
            try { record["listingRightAfterRestore"] = JsonLog.ToNode(Snap.Of(app).Documents); }
            catch (Exception ex) when (ex is COMException or InvalidComObjectException) { record["listingError"] = ex.Message; }
            record["listedAt"] = JsonLog.Now();
        }
        return (result, before, failures, error, record);
    }

    /// <summary>QuitDoc by the document's title; what was open before and after is in the state events around it.</summary>
    private static object QuitDoc(ISldWorks app, string path)
    {
        var doc = Docs.Describe(app, path);
        if (doc is null) return new { path, wasOpen = false };
        var clock = Stopwatch.StartNew();
        app.QuitDoc(doc.Title);
        double seconds = clock.Elapsed.TotalSeconds;
        return new { path, wasOpen = true, doc.Title, seconds, stillOpen = Docs.Describe(app, path) is not null };
    }

    /// <summary>Announces, then closes every fixture document without saving.</summary>
    private async Task<JsonNode?> CloseAll(FixtureSet fx, string what)
    {
        await Announce(what, "The spike now closes every one of its test documents in its SolidWorks, without saving.");
        var left = await OwnOnly.Run(Sw, $"spike 5 closing its test documents ({what})", app => OwnOnly.CloseUnder(app, fx.Folder), CallTimeout, ct);
        log.Event("closed", new { what, leftOpen = left });
        return JsonLog.ToNode(new { leftOpen = left });
    }

    /// <summary>What the API sees now: every open document, the named ones in detail, assembly components, and the
    /// instance's visible windows (Win32, read only).</summary>
    private async Task<JsonObject> State(string label, params string[] paths)
    {
        var (snapshot, docs, components) = await Call(app =>
        {
            var s = Snap.Of(app);
            var d = paths.ToDictionary(p => Path.GetFileName(p), p => Docs.Describe(app, p));
            var c = paths.Where(p => Docs.TypeOf(p) == (int)swDocumentTypes_e.swDocASSEMBLY)
                .ToDictionary(p => Path.GetFileName(p), p => Docs.Components(app, p));
            return (s, d, c);
        });
        var windows = Win32Windows.TopLevelOf(Sw.Pid, visibleOnly: true).Select(w => new { w.Hwnd, w.Title, w.ClassName, w.Owner, w.Iconic });
        var state = new JsonObject
        {
            ["label"] = label,
            ["snapshot"] = JsonLog.ToNode(snapshot),
            ["documents"] = JsonLog.ToNode(docs),
            ["components"] = JsonLog.ToNode(components),
            ["windows"] = JsonLog.ToNode(windows),
        };
        log.Event("state", state.DeepClone());
        return state;
    }

    private static object Stamp(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? new { path, info.LastWriteTimeUtc, info.Length } : new { path, LastWriteTimeUtc = (DateTime?)null, Length = (long?)null };
    }
}
