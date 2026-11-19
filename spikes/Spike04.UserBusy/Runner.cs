using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SwAgent.Spikes.Spike04;

/// <summary>
/// Spike 4 (SPEC/00 spike 4), with the user at the terminal and at the spike's own SolidWorks:
/// <list type="bullet">
/// <item>For each state (idle, a selection, in a sketch, a sketch tool mid-use, the Extrude PropertyManager, Measure, a
/// modal dialog), the user puts SolidWorks in it, comes back to the terminal and presses Enter; the spike polls every
/// detection route (<see cref="Probes"/>) a number of times, each call timed, plus the Win32 view of the instance and,
/// if SolidWorks delivers them, its command events (<see cref="CommandEvents"/>). The polls run with the message
/// filter's retry window at zero, so a call SolidWorks refuses shows as refused at once instead of retrying.</item>
/// <item>Then, with the user mid-command (a sketch tool, the Extrude PropertyManager, Measure), the spike does the
/// product's open-use-close of another fixture (part-b, hidden and read-only, read, QuitDoc) in one work item, polling
/// before and after; the user says what changed and whether the command still works.</item>
/// </list>
/// The spike opens one test part itself (visible) and closes nothing while the user may be acting without saying so
/// and waiting for Enter; the QuitDoc of the hidden part-b is announced in the step before it, and goes through
/// <see cref="OwnOnly"/>.
/// </summary>
internal sealed class Runner(Options o, JsonLog log, Sta sta, string runId, string runDir, CancellationToken ct)
{
    public const string SummaryFile = "spike04-summary.json";

    /// <summary>A poll that has not answered by then is recorded as blocked, and the user asked to leave the state.</summary>
    private static readonly TimeSpan PollTimeout = TimeSpan.FromSeconds(20);

    private readonly JsonObject _summary = new() { ["runId"] = runId, ["started"] = JsonLog.Now() };
    private SwSession? _sw;
    private FixtureSet? _fx;
    private CommandEvents? _events;
    private string _state = "setup";
    private bool _userInvolved;

    /// <summary>The fixture the spike last opened and made active (the user may switch windows; the steps say which).</summary>
    private TestDocument _activeDoc;

    private SwSession Sw => _sw ?? throw new InvalidOperationException("SolidWorks is not running.");

    private FixtureSet Fx => _fx ?? throw new InvalidOperationException("No fixtures yet.");

    private TimeSpan CallTimeout => TimeSpan.FromMinutes(o.CallTimeoutMinutes);

    private string State
    {
        get => Volatile.Read(ref _state);
        set
        {
            Volatile.Write(ref _state, value);
            log.Event("state", new { state = value });
        }
    }

    public async Task<int> Run()
    {
        _summary["options"] = JsonLog.ToNode(o);
        log.Event("run.begin", new { runId, runDir, options = o });
        try
        {
            _sw = await SwSession.Start(sta, log, o.Policy, runId, o.Version, ct: ct);
            _fx = await Fixtures.Create(Sw, SpikePaths.FixturesFolder(runId), log,
                new FixtureOptions { HeavyFirstPerSide = 20, HeavyAttempts = 1 }, ct);
            _summary["fixtures"] = JsonLog.ToNode(_fx);
            await Restart("a fresh instance for the user's steps, holding nothing from the fixture build");

            // The first state's document (the test part, or for --preset p47d the assembly), opened before the user is involved.
            _activeDoc = States.Named(o.States[0]).Document;
            _summary["opened"] = JsonLog.ToNode(await Call(app => OpenVisibleAndActivate(app, PathOf(_activeDoc))));
            if (o.Events) _events = await Call(app => CommandEvents.TrySubscribe(app, log, () => State));
            _summary["eventsSubscribed"] = _events is not null;

            State = "untouched";
            _summary["untouched"] = await Poll("untouched");

            await Introduce();
            var states = new JsonObject();
            _summary["states"] = states;
            foreach (string name in o.States) states[name] = await PollState(States.Named(name));
            var disturbed = new JsonObject();
            _summary["disturbed"] = disturbed;
            foreach (string name in o.Disturb)
            {
                // The same state may be tried more than once (--preset p47 does Measure twice): measure, measure#2.
                string key = name;
                for (int n = 2; disturbed.ContainsKey(key); n++) key = $"{name}#{n}";
                disturbed[key] = await Disturb(States.Named(name), key);
            }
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
            State = "end";
            _summary["eventsReceived"] = _events?.Count;
            await Unsubscribe();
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

    // ---- states ---------------------------------------------------------------------------------------

    private async Task<JsonObject> PollState(UserState s)
    {
        var switched = await EnsureDocument(s.Document);
        var result = s.Timed ? await PollTimed(s) : await PollNormal(s);
        result["document"] = s.Document.ToString();
        if (switched is not null) result["opened"] = switched;
        return result;
    }

    private async Task<JsonObject> PollNormal(UserState s)
    {
        State = $"{s.Name}:entering";
        string entered = await UserPrompt.Step(log, $"{s.Name}-enter",
            $"""
            In the spike's SolidWorks (PID {Sw.Pid}): {s.Enter}
            Then come back to this terminal without clicking in SolidWorks again (Alt+Tab or the taskbar), press Enter,
            and keep your hands off SolidWorks while the spike polls it ({PollSeconds()}).
            """, askWhatYouSaw: true, ct);
        State = s.Name;
        await Console.Error.WriteLineAsync($"  Polling SolidWorks in state '{s.Name}'; hands off, please...");
        var polls = await Poll(s.Name, s);
        await Console.Error.WriteLineAsync("  Done polling.");
        State = $"{s.Name}:leaving";
        string left = await UserPrompt.Step(log, $"{s.Name}-leave", s.Leave, askWhatYouSaw: true, ct);
        return new JsonObject { ["entered"] = entered, ["polls"] = polls, ["left"] = left };
    }

    /// <summary>
    /// A timed state (P4-7 c, e): one that would not survive the user coming back to the terminal to press Enter (a
    /// context menu, an in-place rename, the Modify box), or one the user must watch (the half-drawn line). The user sets
    /// up, presses Enter, gets into the state in SolidWorks during a countdown, and the polls run between two beeps.
    /// </summary>
    private async Task<JsonObject> PollTimed(UserState s)
    {
        State = $"{s.Name}:preparing";
        string prepare = s.Prepare is null ? "" : $"First, in the spike's SolidWorks (PID {Sw.Pid}): {s.Prepare}\n";
        string prepared = await UserPrompt.Step(log, $"{s.Name}-prepare",
            $"""
            {prepare}When you press Enter here, you have {o.LeadSeconds} s (counted down here) to do this in SolidWorks:
              {s.Enter}
            Then keep your hands still, with SolidWorks in front, from the first beep until the second beep (about
            {PollSeconds()} later). Then come back to this terminal.
            """, askWhatYouSaw: s.Prepare is not null, ct);
        State = $"{s.Name}:entering";
        for (int left = o.LeadSeconds; left > 0; left--)
        {
            await Console.Error.WriteLineAsync($"  {left}...");
            await Task.Delay(1000, ct);
        }
        State = s.Name;
        Console.Beep(880, 250);
        await Console.Error.WriteLineAsync($"  Polling SolidWorks in state '{s.Name}'; hands still, please...");
        var polls = await Poll(s.Name, s);
        Console.Beep(660, 250);
        Console.Beep(660, 250);
        await Console.Error.WriteLineAsync("  Done polling (second beep).");
        string saw = await UserPrompt.Answer(log, $"{s.Name}-what-you-saw",
            s.Question ?? "Between the beeps: what happened in SolidWorks? Did anything close, vanish, flicker or come to the front?", ct);
        State = $"{s.Name}:leaving";
        string left2 = await UserPrompt.Step(log, $"{s.Name}-leave", s.Leave, askWhatYouSaw: true, ct);
        return new JsonObject { ["timed"] = true, ["prepared"] = prepared, ["polls"] = polls, ["sawDuringPolls"] = saw, ["left"] = left2 };
    }

    private string PollSeconds() =>
        $"about {Math.Max(1, (int)Math.Ceiling(o.Polls * (o.PollIntervalMs + 100) / 1000.0))} s";

    /// <summary>
    /// <see cref="Options.Polls"/> polls of every route, the message filter's retry window at zero meanwhile. A poll
    /// still unanswered after <see cref="PollTimeout"/> is recorded as blocked; the user is then asked to leave the state
    /// (<paramref name="leaving"/>), and the poll is awaited (up to the call timeout) before anything else is sent.
    /// </summary>
    private async Task<JsonObject> Poll(string label, UserState? leaving = null)
    {
        var polls = new List<(List<RouteResult>? Routes, WindowsView Windows, double Ms)>();
        bool blocked = false;
        var retryWindow = Sw.Sta.Filter.RetryWindow;
        Sw.Sta.Filter.RetryWindow = TimeSpan.Zero;
        try
        {
            for (int i = 1; i <= o.Polls; i++)
            {
                var clock = Stopwatch.StartNew();
                var task = Sw.Run(Probes.All);
                var first = await Task.WhenAny(task, Task.Delay(PollTimeout, ct));
                var windows = Probes.Windows(Sw.Pid, Sw.FrameHwnd);
                if (first != task)
                {
                    ct.ThrowIfCancellationRequested();
                    blocked = true;
                    log.Event("poll.blocked", new { label, poll = i, seconds = PollTimeout.TotalSeconds, windows });
                    polls.Add((null, windows, clock.Elapsed.TotalMilliseconds));
                    await Console.Error.WriteLineAsync(
                        $"  SolidWorks has not answered the spike for {PollTimeout.TotalSeconds:0} s in this state (that is a result)." +
                        (leaving is null ? "" : $" Please leave the state now: {leaving.Leave}"));
                    var late = await task.WaitAsync(CallTimeout, ct);
                    log.Event("poll.lateAnswer", new { label, poll = i, ms = clock.Elapsed.TotalMilliseconds, routes = late });
                    break;
                }
                var routes = await task;
                double ms = clock.Elapsed.TotalMilliseconds;
                log.Event("poll", new { label, poll = i, ms, routes, windows });
                polls.Add((routes, windows, ms));
                await Task.Delay(o.PollIntervalMs, ct);
            }
        }
        finally
        {
            Sw.Sta.Filter.RetryWindow = retryWindow;
        }
        var summary = Summarise(label, polls, blocked);
        log.Event("poll.summary", summary.DeepClone());
        return summary;
    }

    /// <summary>Per route: how many answers and errors, the time per call (min, median, max) and every distinct value.</summary>
    private static JsonObject Summarise(string label, List<(List<RouteResult>? Routes, WindowsView Windows, double Ms)> polls, bool blocked)
    {
        var routes = new JsonObject();
        foreach (var group in polls.Where(p => p.Routes is not null).SelectMany(p => p.Routes!).GroupBy(r => r.Route))
        {
            var ms = group.Select(r => r.Ms).Order().ToList();
            routes[group.Key] = new JsonObject
            {
                ["answers"] = group.Count(r => r.Error is null),
                ["errors"] = JsonLog.ToNode(group.Where(r => r.Error is not null).Select(r => r.Error).Distinct().ToList()),
                ["msMin"] = ms[0],
                ["msMedian"] = ms[ms.Count / 2],
                ["msMax"] = ms[^1],
                ["values"] = JsonLog.ToNode(group.Where(r => r.Error is null).Select(r => JsonLog.Serialize(r.Value ?? "null")).Distinct().ToList()),
            };
        }
        return new JsonObject
        {
            ["label"] = label,
            ["polls"] = polls.Count,
            ["blocked"] = blocked,
            ["pollMsMedian"] = polls.Count == 0 ? null : polls.Select(p => p.Ms).Order().ElementAt(polls.Count / 2),
            ["frameEnabled"] = JsonLog.ToNode(polls.Select(p => p.Windows.FrameEnabled).Distinct().ToList()),
            ["windows"] = JsonLog.ToNode(polls.SelectMany(p => p.Windows.Windows).Select(w => JsonSerializer.Serialize(w)).Distinct().ToList()),
            ["gui"] = JsonLog.ToNode(polls.Select(p => JsonSerializer.Serialize(p.Windows.Gui)).Distinct().ToList()),
            ["routes"] = routes,
        };
    }

    // ---- a hidden open while the user is mid-command ------------------------------------------------------

    private async Task<JsonObject> Disturb(UserState s, string key)
    {
        await EnsureDocument(s.Document);
        State = $"{key}:disturb-entering";
        string watch = o.WatchSeconds > 0
            ? $"""
              Then come back to this terminal without clicking in SolidWorks again and press Enter. Now you have
              {o.WatchSeconds} s (counted down here): click the SolidWorks button in the taskbar to bring it to the front (do
              not click inside SolidWorks){(s.Name == "sketchTool" ? ", move the mouse back over the view without clicking," : "")}
              and look at SolidWorks, not at this terminal. At the beep the spike opens {Path.GetFileName(Fx.PartB)}
              hidden and read-only (nothing should appear), reads it, and closes it again (QuitDoc on that hidden document
              only; your part stays as it is). It takes well under a second; a second beep follows. Keep watching
              SolidWorks for a few seconds after that, without touching it, then come back here.
              """
            : $"""
              Then come back to this terminal without clicking in SolidWorks again and press Enter. Within a few seconds
              the spike then opens {Path.GetFileName(Fx.PartB)} hidden and read-only (nothing should appear), reads it, and
              closes it again (QuitDoc on that hidden document only; your part stays as it is). Watch SolidWorks while it
              does, without touching it.
              """;
        string entered = await UserPrompt.Step(log, $"{key}-disturb-enter",
            $"""
            Next: does a hidden open disturb a command you are in the middle of? In the spike's SolidWorks (PID {Sw.Pid}):
            {s.FromIdle}
            {watch}
            """, askWhatYouSaw: o.WatchSeconds == 0, ct);
        for (int n = o.WatchSeconds; n > 0; n--)
        {
            await Console.Error.WriteLineAsync($"  {n}... (look at SolidWorks)");
            await Task.Delay(1000, ct);
        }
        if (o.WatchSeconds > 0) Console.Beep(880, 250);
        State = $"{key}:disturb";
        var windowsBefore = Probes.Windows(Sw.Pid, Sw.FrameHwnd);
        var (outcome, detail) = await OwnOnly.Run(Sw, "spike 4 hidden open of part-b while you are mid-command", app =>
        {
            var foregroundBefore = Win32Windows.Foreground();
            var before = Probes.All(app);
            var clock = Stopwatch.StartNew();
            var opened = HiddenOpen.OnSta(app, Fx.PartB);
            double openMs = clock.Elapsed.TotalMilliseconds;
            DocInfo? read = opened.Result is { Ok: true } ? Docs.Describe(app, Fx.PartB) : null;
            object? quit = null;
            if (read is not null)
            {
                clock.Restart();
                try
                {
                    app.QuitDoc(read.Title);
                    quit = new { ms = clock.Elapsed.TotalMilliseconds, stillOpen = Docs.Describe(app, Fx.PartB) is not null };
                }
                catch (COMException ex) { quit = new { error = $"0x{ex.HResult:X8} {ex.Message}" }; }
            }
            var after = Probes.All(app);
            return (opened, (object)new
            {
                foregroundBefore,
                before,
                openMs,
                open = opened.Result,
                openError = opened.Error?.Message,
                restoreFailures = opened.RestoreFailures,
                read,
                quit,
                after,
                foregroundAfter = Win32Windows.Foreground(),
            });
        }, CallTimeout, ct);
        string? settleError = null;
        try { await HiddenOpen.Settle(Sw, log, Fx.PartB, outcome); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { settleError = ex.Message; }
        var windowsAfter = Probes.Windows(Sw.Pid, Sw.FrameHwnd);
        if (o.WatchSeconds > 0)
        {
            Console.Beep(660, 250);
            Console.Beep(660, 250);
            await Console.Error.WriteLineAsync("  Done: part-b was opened and closed (second beep). Keep watching SolidWorks a few seconds, then come back here.");
        }
        log.Event("disturb", new { state = s.Name, key, watchSeconds = o.WatchSeconds, detail, settleError, windowsBefore, windowsAfter });

        string changed = await UserPrompt.Answer(log, $"{key}-disturb-what-changed",
            "Without clicking yet: did anything change in SolidWorks while the spike opened and closed part-b? Did your " +
            "command or its window close, did the preview or the half-drawn line disappear, did another window come to the " +
            "front, did anything flicker?" + (o.WatchSeconds > 0 ? " Were you looking at SolidWorks at the beep?" : ""), ct);
        string? extra = s.DisturbQuestion is null ? null : await UserPrompt.Answer(log, $"{key}-disturb-question", s.DisturbQuestion, ct);
        State = $"{key}:disturb-carry-on";
        string carryOn = s.Name switch
        {
            "sketchTool" => "click once in the view to end the line",
            "extrude" => "click the green check (OK) in the Extrude PropertyManager",
            "measure" => "click another face of the model; the Measure window should show its result",
            _ => "carry on with it as you normally would",
        };
        string carriedOn = await UserPrompt.Step(log, $"{key}-disturb-carry-on",
            $"Now carry on with the command, and only this one: {carryOn}. Does it still work normally?", askWhatYouSaw: true, ct);
        State = $"{key}:disturb-leaving";
        string left = await UserPrompt.Step(log, $"{key}-disturb-leave",
            $"Leave the command if it is still open: {s.Leave}", askWhatYouSaw: true, ct);
        return new JsonObject
        {
            ["entered"] = entered,
            ["detail"] = JsonLog.ToNode(detail),
            ["settleError"] = settleError,
            ["windowsBefore"] = JsonLog.ToNode(windowsBefore),
            ["windowsAfter"] = JsonLog.ToNode(windowsAfter),
            ["watchSeconds"] = o.WatchSeconds,
            ["userSawChange"] = changed,
            ["userAnswer"] = extra,
            ["userCarriedOn"] = carriedOn,
            ["left"] = left,
        };
    }

    // ---- the test documents -------------------------------------------------------------------------------

    private string PathOf(TestDocument d) => d switch
    {
        TestDocument.Part => Fx.Part,
        TestDocument.Assembly => Fx.Assembly,
        TestDocument.Drawing => Fx.Drawing,
        _ => throw new ArgumentOutOfRangeException(nameof(d)),
    };

    private static string Describe(TestDocument d) => d switch
    {
        TestDocument.Part => "test part",
        TestDocument.Assembly => "test assembly",
        TestDocument.Drawing => "test drawing (of the test assembly)",
        _ => throw new ArgumentOutOfRangeException(nameof(d)),
    };

    /// <summary>
    /// P4-7 (d): before a state in another fixture, the spike opens that fixture visibly in its SolidWorks and makes it
    /// the active document, announced first (the user leaves whatever they are in and presses Enter). It closes nothing;
    /// every document stays open until the end, when the harness closes its own documents without saving. Null when the
    /// document was already the one in front.
    /// </summary>
    private async Task<JsonNode?> EnsureDocument(TestDocument d)
    {
        if (d == _activeDoc) return null;
        string path = PathOf(d);
        State = $"open-{d}:announced";
        await UserPrompt.Step(log, $"open-{d}",
            $"""
            Next, the spike opens its {Describe(d)} in its SolidWorks (PID {Sw.Pid}), visible, and makes it the document in
            front inside SolidWorks:
              {path}
            It closes nothing: the {Describe(_activeDoc)} stays open behind it. Nothing is saved, now or at the end.
            First make sure SolidWorks is not in the middle of anything (no command, panel or box open; press Esc in
            SolidWorks if unsure), then press Enter here and wait for the line "Opened".
            """, askWhatYouSaw: false, ct);
        State = $"open-{d}";
        var opened = await Call(app => OpenVisibleAndActivate(app, path));
        log.Event("doc.open", new { document = d.ToString(), opened });
        if (!opened.Opened.Ok)
            throw new InvalidOperationException($"SolidWorks did not open {path} (errors {opened.Opened.Errors}, warnings {opened.Opened.Warnings}).");
        _activeDoc = d;
        await Console.Error.WriteLineAsync(opened.IsActive
            ? $"  Opened: {opened.Opened.Title} is now the document in front in SolidWorks."
            : $"  Opened {opened.Opened.Title}, but SolidWorks shows {opened.Active ?? "no document"} in front. In SolidWorks, click " +
              $"Window in the menu at the top (hover over the SolidWorks logo at the top left if the menu is hidden) and click {opened.Opened.Title}.");
        return JsonLog.ToNode(opened);
    }

    /// <summary>On the STA: OpenDoc6 (visible, silent) and ActivateDoc3, then which document SolidWorks says is active.</summary>
    private static DocShown OpenVisibleAndActivate(ISldWorks app, string path)
    {
        using var com = new ComScope();
        var opened = Docs.Open(app, path, swOpenDocOptions_e.swOpenDocOptions_Silent);
        int activateErrors = 0;
        string? active = null;
        if (opened.Ok)
        {
            com.Add(app.ActivateDoc3(opened.Title, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activateErrors));
            active = (com.Add(app.ActiveDoc) as ModelDoc2)?.GetTitle();
        }
        return new DocShown(opened, activateErrors, active, opened.Ok && string.Equals(active, opened.Title, StringComparison.OrdinalIgnoreCase));
    }

    // ---- the user ---------------------------------------------------------------------------------------

    private async Task Introduce()
    {
        _userInvolved = true;
        await UserPrompt.Step(log, "intro",
            $"""
            The spike's SolidWorks {(int)o.Version} is running, minimised: PID {Sw.Pid}. Bring it up yourself from the
            taskbar (the spike never moves the mouse or the focus). If more than one SolidWorks button is in the taskbar,
            this one is the SolidWorks {(int)o.Version} started last. It has the spike's {Describe(_activeDoc)} open:
              {PathOf(_activeDoc)}
            Work only in that document{(o.States.Any(n => States.Named(n).Document != _activeDoc) ? " (and later in the other test documents the spike opens for you)" : "")},
            and open nothing else in this SolidWorks yourself. Do not save.{(o.WatchSeconds > 0 || o.States.Any(n => States.Named(n).Timed)
                ? "\nPlace this terminal beside SolidWorks (not behind it), so you can read it while SolidWorks is in front."
                : "")}
            """, askWhatYouSaw: false, ct);
    }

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
            await UserPrompt.Step(log, "stop",
                $"The spike is done with its SolidWorks (PID {_sw.Pid}) and will close it now, discarding your changes to its " +
                "test files. If you opened a file of your own in it, save and close it first; leave any dialog closed.",
                askWhatYouSaw: false, ct);
        }
        catch (OperationCanceledException) { /* Ctrl+C at the prompt: close anyway, as asked */ }
        catch (EndOfStreamException)
        {
            // Nobody can answer. Stop closes only the spike's own documents and asks about anything else.
            await Console.Error.WriteLineAsync($"The terminal's input ended: the spike closes its SolidWorks (PID {_sw.Pid}) without the announcement.");
        }
    }

    // ---- SolidWorks work ----------------------------------------------------------------------------------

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

    /// <summary>Unsubscribes the command events on the STA (bounded: a SolidWorks behind a dialog may not answer).</summary>
    private async Task Unsubscribe()
    {
        var events = _events;
        _events = null;
        if (events is null || _sw is null) return;
        try { await _sw.Sta.Run(events.Dispose).WaitAsync(TimeSpan.FromSeconds(30)); }
        catch (Exception ex) when (ex is TimeoutException or COMException or InvalidComObjectException or InvalidCastException)
        {
            log.Event("events.unsubscribeFailed", new { error = ex.Message });
        }
    }
}

/// <summary>A test document the spike opened visibly: the open, ActivateDoc3's errors, and the document SolidWorks then
/// reports as active.</summary>
internal sealed record DocShown(OpenResult Opened, int ActivateErrors, string? Active, bool IsActive);
