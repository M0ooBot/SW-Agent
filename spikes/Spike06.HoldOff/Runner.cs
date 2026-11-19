using System.Diagnostics;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SwAgent.Spikes.Spike06;

/// <summary>
/// Spike 6 (SPEC/00 spike 6), with the user at the terminal, at the spike's own SolidWorks, and at another app of
/// their choice:
/// <list type="bullet">
/// <item>A: for each mechanism, a worker process holds input off the spike's SolidWorks for <see cref="Options.Seconds"/>
/// (a blocking window over the frame, or low-level hooks filtered to that SolidWorks; see Spike06.Worker), counted down
/// here; the user tries SolidWorks, the other app, and the spike's own <c>SendMsgToUser2</c> box, raised meanwhile; the
/// release key Ctrl+Alt+Break ends it early.</item>
/// <item>B: for each mechanism, the hold-off goes on and the worker is killed with it on; the user checks SolidWorks
/// takes input again.</item>
/// <item>C: CommandInProgress = true and nothing else while the user clicks, types, sketches and saves; then a worker
/// sets it and is killed, and the spike reads whether it stayed set.</item>
/// <item>D (the re-run P6-7): the product's mechanism (P6-1: the window for the mouse plus a keyboard-only hook) and its
/// way out (P6-2: click SolidWorks, then Esc twice quickly), step by step with the hold-off's state shown live; an edit
/// through an undocked FeatureManager during it (P6-7 g); and clicks in another app under the hook alone (P6-7 h).</item>
/// <item>E (P6-7 a, d): two product hold-offs. E1: the mouse wheel over the model, Esc pairs about 1 s and 0.5 s apart.
/// E2: the spike's own box up; one Esc on it (closed? counted toward Esc Esc?), then click and Esc Esc.</item>
/// </list>
/// The hold-off lives only in the worker, which is in the spike's kill-on-close job: whatever happens to the spike, the
/// worker dies with it and Windows removes its hooks and window. Every hold-off is also bounded by the worker itself
/// (at most 60 s), and ends on the release key. The worker's report that it removed its hook or window is checked; if it
/// could not, the worker is killed, the user warned loudly, and the run stops. CommandInProgress is always set back
/// (<see cref="CommandInProgressGuard"/>). The spike never moves the mouse, sends keys or changes focus; the box is the
/// spike's own, and is closed by the user (asked) or by <see cref="Dialogs.Dismiss"/>.
/// </summary>
internal sealed class Runner(Options o, JsonLog log, Sta sta, string runId, string runDir, CancellationToken ct)
{
    public const string SummaryFile = "spike06-summary.json";

    /// <summary>Part B asks for the worker's own cap (Spike06.Worker's HoldOff.HardCapSeconds), so the kill, at most
    /// 20 s in, always lands while input is held off.</summary>
    private const int PartBSeconds = 60;

    private const string BoxText = Dialogs.Marker + " (except now: in spike 6's hold-off test, please try to click OK on this box).";

    private readonly JsonObject _summary = new() { ["runId"] = runId, ["started"] = JsonLog.Now() };
    private SwSession? _sw;
    private FixtureSet? _fx;
    private Task<int>? _box;
    private bool _userInvolved;

    private SwSession Sw => _sw ?? throw new InvalidOperationException("SolidWorks is not running.");

    private FixtureSet Fx => _fx ?? throw new InvalidOperationException("No fixtures yet.");

    private TimeSpan CallTimeout => TimeSpan.FromMinutes(o.CallTimeoutMinutes);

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
            _summary["opened"] = JsonLog.ToNode(await Call(app => Docs.Open(app, Fx.Part, swOpenDocOptions_e.swOpenDocOptions_Silent)));

            await Introduce();
            if (o.Parts.Contains('A'))
            {
                var a = new JsonObject();
                _summary["A"] = a;
                foreach (string m in o.Mechanisms) a[m] = await HoldWhileUserTries(m);
            }
            if (o.Parts.Contains('B'))
            {
                var b = new JsonObject();
                _summary["B"] = b;
                foreach (string m in o.Mechanisms) b[m] = await KillWithHoldOffOn(m);
            }
            if (o.Parts.Contains('C'))
            {
                _summary["C_alone"] = await CommandInProgressAlone();
                _summary["C_workerKilled"] = await CommandInProgressWorkerKilled();
            }
            if (o.Parts.Contains('D'))
            {
                var d = new JsonObject();
                _summary["D"] = d;
                d["wayOut"] = await WayOut();
                d["undockedTree"] = await UndockedTree();
                d["hookOtherApp"] = await HookOtherApp();
            }
            if (o.Parts.Contains('E'))
            {
                var e = new JsonObject();
                _summary["E"] = e;
                e["wheelAndGaps"] = await WheelAndGaps();
                e["escOnDialog"] = await EscOnDialog();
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
            await CloseBoxIfUp();
            try { await CommandInProgressGuard.Clear(log); }
            catch (RestoreFailedException ex) { _summary["commandInProgressRestored"] = ex.Message; }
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

    // ---- A: hold-off on while the user tries ----------------------------------------------------------------

    private async Task<JsonObject> HoldWhileUserTries(string mechanism)
    {
        var worker = await StartWorker($"A-{mechanism}");
        try
        {
            return await HoldWhileUserTries(worker, mechanism);
        }
        finally
        {
            await StopWorker(worker);
        }
    }

    private async Task<JsonObject> HoldWhileUserTries(ChildProcess worker, string mechanism)
    {
        await UserPrompt.Step(log, $"A-{mechanism}-before",
            $"""
            Next: {Describe(mechanism)}, for {o.Seconds} s, counted down here. When you press Enter it goes on. Then:
              1. In SolidWorks (PID {Sw.Pid}): click things (a feature in the tree, a face, a menu, a toolbar button), type
                 a few letters, scroll the mouse wheel over the model. Do not save.
              2. Switch to your other app (click it) and click and type there as usual.
              3. At {o.BoxAfterSeconds} s a SolidWorks message box from the spike appears: try to click OK on it.
              4. At about {o.Seconds - 5} s the terminal will say which key to press (normally Ctrl+Alt+Break) and whether
                 it should end the hold-off.
            Leave this terminal alone until the countdown ends.
            """, askWhatYouSaw: false, ct);

        var started = await StartHoldOff(worker, mechanism, o.Seconds);
        if (started is null) return new JsonObject { ["refused"] = true };
        // Whether the release key can end this hold-off is decided by Ctrl+Alt+Break (VK_CANCEL) alone: on most keyboards
        // Pause and Break are one key and Ctrl turns it into VK_CANCEL, so a Pause-only registration is no way out.
        bool hook = mechanism.StartsWith("hook", StringComparison.Ordinal);
        bool breakWorks = Flag(started["result"]?["releaseKeys"]?["ctrlAltBreak"]);
        bool pauseRegistered = Flag(started["result"]?["releaseKeys"]?["ctrlAltPause"]);
        if (started["result"]?["hotKeysRefused"] is JsonArray { Count: > 0 } refused)
        {
            await Console.Error.WriteLineAsync(
                "  Windows refused these release-key registrations (another program holds them): " +
                string.Join("; ", refused.Select(r => r?.ToString())) + "." +
                (hook ? " (The hook sees both keys itself, so they still end this hold-off.)" : ""));
        }
        if (!breakWorks)
        {
            await Console.Error.WriteLineAsync(
                "  The release key will NOT end this hold-off: Ctrl+Alt+Break is not registered; only the countdown will end it." +
                (pauseRegistered
                    ? " Ctrl+Alt+Pause may, on a keyboard that sends Pause with Ctrl held; on most it is the same key and will not."
                    : ""));
        }
        var ended = worker.WaitFor(e => ChildProcess.Ev(e) == "holdOff.ended", TimeSpan.FromSeconds(o.Seconds + 60), ct: ct);
        var clock = Stopwatch.StartNew();
        DateTime? boxRaisedUtc = null;
        bool releaseKeyAsked = false;
        int lastSaid = int.MaxValue;
        while (!ended.IsCompleted && clock.Elapsed.TotalSeconds < o.Seconds)
        {
            int left = o.Seconds - (int)clock.Elapsed.TotalSeconds;
            if (_box is null && clock.Elapsed.TotalSeconds >= o.BoxAfterSeconds)
            {
                boxRaisedUtc = DateTime.UtcNow;
                _box = Sw.Sta.Run(() => Dialogs.Raise(Sw, BoxText));
                await Console.Error.WriteLineAsync("  The spike's message box is up in SolidWorks now: try to click OK on it.");
            }
            if (!releaseKeyAsked && left <= 5)
            {
                releaseKeyAsked = true;
                await Console.Error.WriteLineAsync(breakWorks
                    ? "  Now press Ctrl+Alt+Break (anywhere): the hold-off should end at once."
                    : "  Now press Ctrl+Alt+Break anyway: it is expected NOT to end this hold-off (it is not registered); the countdown will.");
            }
            if (left % 5 == 0 && left != lastSaid)
            {
                lastSaid = left;
                await Console.Error.WriteLineAsync($"  Input held off: {left} s left.");
            }
            await Task.WhenAny(ended, Task.Delay(250, ct));
        }
        if (!ended.IsCompleted) worker.Send("release");
        var end = await ended;
        var endedAtUtc = DateTime.UtcNow;
        await Console.Error.WriteLineAsync($"  The hold-off has ended ({end["reason"]}).");
        await RequireRemoved(worker, end, started);

        var box = await AfterBox(boxRaisedUtc, endedAtUtc, $"A-{mechanism}");
        var node = new JsonObject
        {
            ["started"] = started.DeepClone(),
            ["ended"] = end.DeepClone(),
            ["box"] = box,
            ["inSolidWorks"] = await UserPrompt.Answer(log, $"A-{mechanism}-solidworks",
                "During the hold-off, in SolidWorks: did your clicks do anything? Your typing? The mouse wheel? Did the cursor change?", ct),
            ["otherApp"] = await UserPrompt.Answer(log, $"A-{mechanism}-other-app",
                "In your other app: did clicking and typing work as usual? Did the focus or the window in front ever change by itself?", ct),
            ["boxAnswer"] = await UserPrompt.Answer(log, $"A-{mechanism}-box",
                "The spike's message box: could you click OK on it during the hold-off? Did it show in front of your windows?", ct),
            ["releaseKeyAsked"] = releaseKeyAsked,
            ["releaseKeyExpectedToEnd"] = breakWorks,
            ["releaseKey"] = await UserPrompt.Answer(log, $"A-{mechanism}-release-key",
                (!releaseKeyAsked
                    ? "The hold-off ended before the spike asked for the release key (the terminal said why)."
                    : breakWorks
                        ? "You were asked to press Ctrl+Alt+Break, which should have ended the hold-off at once: did it (the terminal said so)?"
                        : "You were asked to press Ctrl+Alt+Break although it was not expected to end this hold-off: did it end it anyway, or only the countdown?") +
                " Anything else odd (flicker, a window moving, a key stuck)?", ct),
        };
        log.Event("A.result", new { mechanism, result = node.DeepClone() });
        return node;
    }

    /// <summary>
    /// After a part A hold-off: when the box was answered (during the hold-off or after), or, if it is still up, the
    /// user is asked to click OK on it now that input is free (which also shows SolidWorks takes clicks again); failing
    /// that, the spike closes it itself (<see cref="Dialogs.Dismiss"/>).
    /// </summary>
    private async Task<JsonObject> AfterBox(DateTime? raisedUtc, DateTime holdOffEndedUtc, string step)
    {
        var node = new JsonObject { ["raisedAt"] = raisedUtc?.ToString("O") };
        if (_box is null) return node;
        if (_box.IsCompleted)
        {
            node["answeredDuringHoldOff"] = true;
            node["result"] = await _box;
            _box = null;
            return node;
        }
        node["answeredDuringHoldOff"] = false;
        node["userAfter"] = await UserPrompt.Step(log, $"{step}-box-after",
            "The hold-off is off. If the spike's message box is still up in SolidWorks, click OK on it now.", askWhatYouSaw: true, ct);
        if (await Task.WhenAny(_box, Task.Delay(TimeSpan.FromSeconds(10), ct)) != _box)
        {
            node["dismissedBySpike"] = JsonLog.ToNode(await Dialogs.Dismiss(Sw.Pid, log, TimeSpan.FromSeconds(10)));
        }
        node["result"] = await _box.WaitAsync(TimeSpan.FromSeconds(30), ct);
        node["answeredAfterHoldOffSeconds"] = Math.Round((DateTime.UtcNow - holdOffEndedUtc).TotalSeconds, 1);
        _box = null;
        return node;
    }

    // ---- B: the worker killed with the hold-off on ----------------------------------------------------------

    private async Task<JsonObject> KillWithHoldOffOn(string mechanism)
    {
        var worker = await StartWorker($"B-{mechanism}");
        try
        {
            await UserPrompt.Step(log, $"B-{mechanism}-before",
                $"""
                Next: {Describe(mechanism)} goes on when you press Enter, and {o.KillAfterSeconds} s later the spike kills the
                worker process holding it, as a crash would. When the terminal says it is killed, try SolidWorks (PID
                {Sw.Pid}): click a feature, type a letter, scroll the wheel. Does it take input again at once?
                """, askWhatYouSaw: false, ct);
            // Asked for the worker's own cap, so the kill always lands while input is held off.
            var started = await StartHoldOff(worker, mechanism, PartBSeconds);
            if (started is null) return new JsonObject { ["refused"] = true };
            await Task.Delay(TimeSpan.FromSeconds(o.KillAfterSeconds), ct);
            long hwnd = HwndOf(started);
            bool holdOffActiveAtKill = !worker.HasExited && !worker.Events().Any(e => ChildProcess.Ev(e) == "holdOff.ended");
            bool windowExistedAtKill = hwnd != 0 && Win32Windows.Exists(hwnd);
            var killedAt = worker.Kill();
            bool exited = await worker.WaitForExit(TimeSpan.FromSeconds(30));
            var afterKill = new
            {
                holdOffActiveAtKill,
                windowExistedAtKill,
                killedAt,
                exited,
                windowStillThere = hwnd != 0 && Win32Windows.Exists(hwnd),
                frame = Sw.FrameHwnd != 0 ? Win32Windows.Describe(new IntPtr(Sw.FrameHwnd)) : null,
                foreground = Win32Windows.Foreground(),
            };
            log.Event("B.afterKill", new { mechanism, afterKill });
            await Console.Error.WriteLineAsync("  The worker is killed. Try SolidWorks now.");
            if (!exited)
            {
                // The worker (a child of this spike, held by handle) did not die: its hold-off may still be on.
                Restore.WarnLoudly(Sw.Pid, "input",
                    $"the killed worker (Spike06.Worker.exe, PID {worker.Pid}) did not exit, so its hold-off may still be on (end that process in Task Manager).");
                throw new RestoreFailedException("The killed worker did not exit.");
            }
            var node = new JsonObject
            {
                ["started"] = started.DeepClone(),
                ["afterKill"] = JsonLog.ToNode(afterKill),
                ["user"] = await UserPrompt.Answer(log, $"B-{mechanism}-after-kill",
                    "After the kill: did SolidWorks take your clicks, keys and the wheel at once? Anything left behind (cursor, a window, a stuck key)?", ct),
            };
            log.Event("B.result", new { mechanism, result = node.DeepClone() });
            return node;
        }
        finally
        {
            worker.Dispose();
        }
    }

    // ---- C: CommandInProgress -----------------------------------------------------------------------------------

    private async Task<JsonObject> CommandInProgressAlone()
    {
        await UserPrompt.Step(log, "C1-before",
            $"""
            Next: when you press Enter, the spike sets CommandInProgress = true in its SolidWorks (PID {Sw.Pid}) and
            nothing else. Then, in SolidWorks: click a feature and rename it (F2); select Front Plane, start a sketch, draw
            a line, exit the sketch; press Ctrl+B; save with Ctrl+S (saving the test part is fine). Come back here and
            press Enter when done; the spike then sets CommandInProgress back to false.
            """, askWhatYouSaw: false, ct);
        var before = await Call(ReadState);
        CommandInProgressGuard.Arm(Sw);
        var set = await Call(app =>
        {
            app.CommandInProgress = true;
            return app.CommandInProgress;
        });
        string tried = await UserPrompt.Step(log, "C1-try",
            $"CommandInProgress now reads {set}. Do the things listed above in SolidWorks, then press Enter here.", askWhatYouSaw: true, ct);
        var during = await Call(ReadState);
        await CommandInProgressGuard.Clear(log); // ends the run, loudly, if it cannot be set back
        var after = await Call(ReadState);
        var node = new JsonObject
        {
            ["before"] = JsonLog.ToNode(before),
            ["readBackAfterSet"] = set,
            ["afterUser"] = JsonLog.ToNode(during),
            ["afterClear"] = JsonLog.ToNode(after),
            ["userTried"] = tried,
            ["whatDidNotWork"] = await UserPrompt.Answer(log, "C1-what-blocked",
                "What, if anything, did not work as usual while CommandInProgress was true (clicks, typing, the sketch, the rebuild, the save, the screen redrawing)?", ct),
        };
        log.Event("C.alone", node.DeepClone());
        return node;
    }

    private async Task<JsonObject> CommandInProgressWorkerKilled()
    {
        var worker = await StartWorker("C-commandInProgress");
        try
        {
            await UserPrompt.Step(log, "C2-before",
                """
                Next: when you press Enter, a worker process attaches to the spike's SolidWorks, sets CommandInProgress =
                true, and is killed, as a crashed bridge worker would be. The terminal then says what CommandInProgress
                reads, and asks you to try SolidWorks as in the step before.
                """, askWhatYouSaw: false, ct);
            CommandInProgressGuard.Arm(Sw);
            var set = await worker.Request("commandInProgress", new { on = true }, TimeSpan.FromMinutes(2), ct);
            bool parentRead = await Call(app => app.CommandInProgress);
            var killedAt = worker.Kill();
            bool exited = await worker.WaitForExit(TimeSpan.FromSeconds(30));
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
            var afterKill = await Call(ReadState);
            string tried = await UserPrompt.Step(log, "C2-try",
                $"The worker is gone; CommandInProgress reads {afterKill.CommandInProgress}. Try SolidWorks as before (click, rename, sketch, Ctrl+B; no save), then press Enter.",
                askWhatYouSaw: true, ct);
            var beforeClear = await Call(ReadState);
            await CommandInProgressGuard.Clear(log);
            var node = new JsonObject
            {
                ["setByWorker"] = set.DeepClone(),
                ["parentReadWhileWorkerAlive"] = parentRead,
                ["killedAt"] = killedAt,
                ["workerExited"] = exited,
                ["afterKill"] = JsonLog.ToNode(afterKill),
                ["afterUser"] = JsonLog.ToNode(beforeClear),
                ["userTried"] = tried,
            };
            log.Event("C.workerKilled", node.DeepClone());
            return node;
        }
        finally
        {
            worker.Dispose();
        }
    }

    private sealed record State(bool CommandInProgress, DocStamp? Part);

    private State ReadState(ISldWorks app)
    {
        using var com = new ComScope();
        var doc = com.Add(app.GetOpenDocumentByName(Fx.Part)) as ModelDoc2;
        return new State(app.CommandInProgress, doc is null ? null : ModelReads.Stamp(doc));
    }

    // ---- D: the product's mechanism and its way out (P6-7) ---------------------------------------------------------

    /// <summary>Part D's hold-offs ask for the worker's own cap, 60 s: long enough for every step.</summary>
    private const int PartDSeconds = 60;

    /// <summary>P6-7 (a): from another app's focus, click SolidWorks, a letter, then single, held and slow Esc (each must
    /// leave the hold-off on), then Esc Esc quickly (must end it).</summary>
    private async Task<JsonObject> WayOut()
    {
        var worker = await StartWorker("D-product");
        try
        {
            await UserPrompt.Step(log, "D1-before",
                $"""
                Next: the way out of a hold-off, as SW-Agent will do it. First place this terminal where you can still see it
                while SolidWorks is in front (beside SolidWorks, not behind it). This terminal counts as "your other app".
                When you press Enter here, the hold-off goes on for up to {PartDSeconds} s. This terminal then shows live what
                it sees, and you hear a beep when the hold-off ends. Do these steps slowly, about 2 s apart:
                  1. Click once on the model in SolidWorks (PID {Sw.Pid}). Expected: SolidWorks comes to the front, but the
                     click itself does nothing.
                  2. Type the letter a. Expected: nothing happens in SolidWorks.
                  3. Press Esc once. Expected: the hold-off stays on.
                  4. Press Esc and keep it held down for about 2 s, then let go. Expected: it stays on.
                  5. Press Esc, count "one, two" slowly, press Esc again. Expected: it stays on.
                  6. Press Esc twice quickly, like a double-click. Expected: the hold-off ends (beep).
                If after step 1 this terminal says SolidWorks did NOT come to the front, click the SolidWorks button in the
                taskbar instead, then go on with step 2. If it is still on after {PartDSeconds} s, it ends by itself. Do not
                save anything.
                """, askWhatYouSaw: false, ct);
            var held = await HoldAndShowLive(worker, "product", PartDSeconds);
            if (held is null) return new JsonObject { ["refused"] = true };
            var node = new JsonObject
            {
                ["started"] = held.Value.Started.DeepClone(),
                ["ended"] = held.Value.Ended.DeepClone(),
                ["click"] = await UserPrompt.Answer(log, "D1-click",
                    "Step 1, the click on the model: did SolidWorks come to the front? Did the click do anything in SolidWorks?", ct),
                ["letter"] = await UserPrompt.Answer(log, "D1-letter", "Step 2, the letter a: did it do anything in SolidWorks?", ct),
                ["singleEsc"] = await UserPrompt.Answer(log, "D1-single-esc", "Step 3, one Esc: did the hold-off stay on?", ct),
                ["heldEsc"] = await UserPrompt.Answer(log, "D1-held-esc", "Step 4, Esc held down: did the hold-off stay on?", ct),
                ["slowEsc"] = await UserPrompt.Answer(log, "D1-slow-esc", "Step 5, Esc, a 2 s pause, Esc: did the hold-off stay on?", ct),
                ["doubleEsc"] = await UserPrompt.Answer(log, "D1-double-esc",
                    "Step 6, Esc twice quickly: did the hold-off end (beep, and SolidWorks took clicks again)? Anything odd (a stuck key, a window moving)?", ct),
            };
            log.Event("D.wayOut", node.DeepClone());
            return node;
        }
        finally
        {
            await StopWorker(worker);
        }
    }

    /// <summary>P6-7 (g): an undocked FeatureManager stays live under the product's hold-off (expected: it does), and an
    /// edit made through it shows in the part's stamp and tree.</summary>
    private async Task<JsonObject> UndockedTree()
    {
        string undocked = await UserPrompt.Step(log, "D2-undock",
            """
            Next: the FeatureManager tree as a separate floating window, during a hold-off. In SolidWorks: at the top of the
            left pane are small tabs; the first one (a tree icon) is the FeatureManager. Drag that tab out over the model and
            let go, so the tree floats as its own small window. If SolidWorks will not let it come loose, just say so below.
            """, askWhatYouSaw: true, ct);
        var before = await Call(ReadTree);
        var worker = await StartWorker("D-undocked-tree");
        try
        {
            await UserPrompt.Step(log, "D2-before",
                $"""
                When you press Enter, the hold-off goes on again (up to {PartDSeconds} s, shown here live). Then:
                  1. In the floating tree: right-click the last feature at the bottom of the tree and click Suppress (the
                     icon with a down arrow). Expected: this probably works, since the hold-off covers only the main window.
                  2. Click once on the model in SolidWorks, then press Esc twice quickly to end the hold-off (beep).
                """, askWhatYouSaw: false, ct);
            var windows = Win32Windows.TopLevelOf(Sw.Pid, visibleOnly: true);
            var held = await HoldAndShowLive(worker, "product", PartDSeconds);
            if (held is null) return new JsonObject { ["undocked"] = undocked, ["refused"] = true };
            var after = await Call(ReadTree);
            var node = new JsonObject
            {
                ["undocked"] = undocked,
                ["windowsAtStart"] = JsonLog.ToNode(windows),
                ["started"] = held.Value.Started.DeepClone(),
                ["ended"] = held.Value.Ended.DeepClone(),
                ["before"] = JsonLog.ToNode(before),
                ["after"] = JsonLog.ToNode(after),
                ["treeDiff"] = before.Tree is { } b && after.Tree is { } a ? JsonLog.ToNode(TreeDiff.Of(b, a)) : null,
                ["user"] = await UserPrompt.Answer(log, "D2-edit",
                    "Could you suppress the feature through the floating tree during the hold-off? Did anything else in that window work or not work?", ct),
            };
            log.Event("D.undockedTree", node.DeepClone());
            await UserPrompt.Step(log, "D2-leave",
                """
                Put things back: right-click the suppressed feature in the tree and click Unsuppress. Then drag the floating
                tree back onto the left pane (or double-click its title bar) so the layout is as before; SolidWorks remembers
                its layout for your own sessions too.
                """, askWhatYouSaw: true, ct);
            return node;
        }
        finally
        {
            await StopWorker(worker);
        }
    }

    /// <summary>P6-7 (h): clicks in another app while the hook-alone mechanism (mouse and keys) is on.</summary>
    private async Task<JsonObject> HookOtherApp()
    {
        const int seconds = 20;
        var worker = await StartWorker("D-hook-other-app");
        try
        {
            await UserPrompt.Step(log, "D3-before",
                $"""
                Last: the other kind of hold-off (a low-level hook on the mouse and keys). When you press Enter it goes on
                for {seconds} s, shown here live. Meanwhile, in your other app (Notepad or a browser, not this terminal and not
                SolidWorks): click several times, in its text and on its menus, and type a few letters. Also click the model
                in SolidWorks once (expected: nothing happens). Then just wait for the beep.
                """, askWhatYouSaw: false, ct);
            var held = await HoldAndShowLive(worker, "hook", seconds);
            if (held is null) return new JsonObject { ["refused"] = true };
            var node = new JsonObject
            {
                ["started"] = held.Value.Started.DeepClone(),
                ["ended"] = held.Value.Ended.DeepClone(),
                ["otherApp"] = await UserPrompt.Answer(log, "D3-other-app",
                    "Did clicking and typing in your other app work as usual during that hold-off? Did the click on SolidWorks do anything?", ct),
            };
            log.Event("D.hookOtherApp", node.DeepClone());
            return node;
        }
        finally
        {
            await StopWorker(worker);
        }
    }

    // ---- E: Esc on a SolidWorks dialog during the product's hold-off, and the wheel (P6-7 a, d) --------------------

    /// <summary>When, into the part E hold-off, the spike's box appears.</summary>
    private const int PartEBoxAfterSeconds = 5;

    private const string PartEBoxText = Dialogs.Marker + " (except now: in spike 6's part E, press Esc once on this box, as the terminal says).";

    /// <summary>
    /// P6-7 (d) the wheel, and (a) the gaps between 0.5 s and 2 s that part D left untried: the product's hold-off (60 s);
    /// the user clicks the model (SolidWorks comes to the front), turns the mouse wheel over it a few times, presses Esc,
    /// waits about 1 s, Esc (must not end it), then Esc, half a second, Esc (at the 500 ms line: either may happen; the
    /// log has the gap). Each Esc's gap is shown live. If still on, click and Esc Esc quickly end it. One question each.
    /// </summary>
    private async Task<JsonObject> WheelAndGaps()
    {
        var worker = await StartWorker("E1-wheel-and-gaps");
        try
        {
            await UserPrompt.Step(log, "E1-before",
                $"""
                Next: the mouse wheel, and two slower Esc pairs, during a hold-off. Keep this terminal beside SolidWorks
                (PID {Sw.Pid}) so you can read it. When you press Enter here, the hold-off goes on for up to {PartDSeconds} s,
                shown here live (each Esc with the time since the Esc before), with a beep when it ends. Then, slowly:
                  1. Click once on the model. Expected: SolidWorks comes to the front; the click does nothing.
                  2. Keep the mouse pointer over the model and turn the mouse wheel a few notches, back and forth.
                  3. Press Esc, wait about one second, press Esc. Watch this terminal: did the hold-off end (beep)?
                  4. Wait a moment. Press Esc, wait about half a second, press Esc. Watch: did it end (beep)?
                  5. If it is still on: click once on the model, then press Esc twice quickly, like a double-click (beep).
                If it is still on after {PartDSeconds} s, it ends by itself; that is fine. Do not save anything.
                """, askWhatYouSaw: false, ct);
            var held = await HoldAndShowLive(worker, "product", PartDSeconds);
            if (held is null) return new JsonObject { ["refused"] = true };
            var end = held.Value.Ended;
            var node = new JsonObject
            {
                ["started"] = held.Value.Started.DeepClone(),
                ["ended"] = end.DeepClone(),
                ["wheelSwallowed"] = end["stats"]?["window"]?["wheelSwallowed"]?.DeepClone(),
                ["escSamples"] = EscAndWheelSamples(worker),
                ["wheel"] = await UserPrompt.Answer(log, "E1-wheel",
                    "Step 2: did the model zoom (get bigger or smaller) when you turned the mouse wheel over it?", ct),
                ["oneSecond"] = await UserPrompt.Answer(log, "E1-one-second",
                    "Step 3, Esc, about one second, Esc: did the hold-off end (beep), or stay on?", ct),
                ["halfSecond"] = await UserPrompt.Answer(log, "E1-half-second",
                    "Step 4, Esc, about half a second, Esc: did the hold-off end (beep), or stay on?", ct),
                ["end"] = await UserPrompt.Answer(log, "E1-end",
                    "How did it end in the end (step 3, step 4, the quick Esc Esc of step 5, or by itself)? Anything odd?", ct),
            };
            log.Event("E.wheelAndGaps", node.DeepClone());
            return node;
        }
        finally
        {
            await StopWorker(worker);
        }
    }

    /// <summary>Every Esc and wheel sample the worker logged so far (each Esc with its gap and how it was taken).</summary>
    private static JsonArray EscAndWheelSamples(ChildProcess worker)
    {
        var found = new JsonArray();
        foreach (var e in worker.Events().Where(e => ChildProcess.Ev(e) == "holdOff.tick"))
        {
            if (e["samples"] is not JsonArray samples) continue;
            foreach (var s in samples.OfType<JsonObject>().Where(s => s["esc"] is not null || s["swallowed"]?.GetValue<string>() == "wheel"))
                found.Add(s.DeepClone());
        }
        return found;
    }

    /// <summary>
    /// P6-7 (a) "Esc on a SolidWorks dialog still answers the dialog": the product's hold-off (60 s);
    /// about 5 s in, the spike raises its own box (owned by the frame, as in part A); the user brings the box to the
    /// front and presses Esc once. The log shows whether the hook saw that Esc at the frame (counted, <c>single</c>) or
    /// elsewhere (passed on, <c>elsewhere</c>), and when the box closed and whether the hold-off was still on then. Then
    /// click and Esc Esc end it.
    /// One question per step afterwards.
    /// </summary>
    private async Task<JsonObject> EscOnDialog()
    {
        var worker = await StartWorker("E2-esc-on-dialog");
        try
        {
            await UserPrompt.Step(log, "E2-before",
                $"""
                Next: Esc on a SolidWorks box while a hold-off is on. Keep this terminal beside
                SolidWorks (PID {Sw.Pid}) so you can read it. When you press Enter here, the hold-off goes on for up to
                {PartDSeconds} s, shown here live, with a beep when it ends. Then, slowly:
                  1. Wait about {PartEBoxAfterSeconds} s: a SolidWorks message box from the spike appears (this terminal
                     says when). Do not click its OK button.
                  2. Click once on the box's title bar (the strip along its top edge, not the OK button). If you cannot see
                     the box, click the SolidWorks button in the taskbar instead.
                  3. Press Esc once. Watch: does the box close? This terminal says so too. If the box is still there
                     after that, click its OK button.
                  4. Click once on the model, then press Esc twice quickly, like a double-click. Expected: a beep, and
                     the hold-off ends.
                If it is still on after {PartDSeconds} s, it ends by itself; that is fine. Do not save anything.
                """, askWhatYouSaw: false, ct);
            double? raisedAt = null, closedAt = null;
            DateTime? raisedUtc = null;
            IReadOnlyList<SpikeDialog>? boxFound = null;
            async Task During(double t)
            {
                if (raisedAt is null && t >= PartEBoxAfterSeconds)
                {
                    raisedAt = Math.Round(t, 2);
                    raisedUtc = DateTime.UtcNow;
                    _box = Sw.Sta.Run(() => Dialogs.Raise(Sw, PartEBoxText));
                    await Console.Error.WriteLineAsync("  The spike's box is up in SolidWorks now: click its title bar, then press Esc once (steps 2 and 3).");
                }
                else if (raisedAt is { } r && boxFound is null && t >= r + 1)
                {
                    boxFound = Dialogs.Find(Sw.Pid); // its window, for the foreground the hook logs with an Esc
                }
                if (_box is { IsCompleted: true } && closedAt is null)
                {
                    closedAt = Math.Round(t, 2);
                    await Console.Error.WriteLineAsync($"  [{t:0.0} s] The box has closed; the hold-off is still ON.");
                }
            }
            var held = await HoldAndShowLive(worker, "product", PartDSeconds, During);
            var endedUtc = DateTime.UtcNow;
            if (held is null) return new JsonObject { ["refused"] = true };
            var end = held.Value.Ended;
            var node = new JsonObject
            {
                ["started"] = held.Value.Started.DeepClone(),
                ["ended"] = end.DeepClone(),
                ["boxRaisedAtSeconds"] = raisedAt,
                ["boxWindow"] = JsonLog.ToNode(boxFound),
                // Seen by the live loop, which runs only while the hold-off is on: so it was still on when the box closed.
                ["boxClosedDuringHoldOffAtSeconds"] = closedAt,
                ["escSamples"] = EscAndWheelSamples(worker),
                ["escElsewhere"] = end["stats"]?["escElsewhere"]?.DeepClone(),
                ["escSingles"] = end["stats"]?["escSingles"]?.DeepClone(),
                ["box"] = await AfterBox(raisedUtc, endedUtc, "E2"),
                ["boxFront"] = await UserPrompt.Answer(log, "E2-box-front",
                    "Steps 1 and 2: did the box appear, and did your click on its title bar (or the taskbar button) bring it to the front?", ct),
                ["escOnBox"] = await UserPrompt.Answer(log, "E2-esc-on-box",
                    "Step 3: did your one Esc close the box? If not, did clicking OK close it?", ct),
                ["stillOn"] = await UserPrompt.Answer(log, "E2-still-on",
                    "After the box closed: was the hold-off still on (this terminal still said ON, and the cursor over the model was still the red 'not allowed' circle)?", ct),
                ["escEsc"] = await UserPrompt.Answer(log, "E2-esc-esc",
                    "Step 4: did the click and Esc Esc end the hold-off (beep, and SolidWorks took clicks again)? Anything odd (a stuck key, a window moving)?", ct),
            };
            log.Event("E.escOnDialog", node.DeepClone());
            return node;
        }
        finally
        {
            await StopWorker(worker);
        }
    }

    /// <summary>
    /// Puts a hold-off on and shows its state live: a line every 5 s while it is on, and what the worker saw each
    /// second (each Esc and how it was taken, the click that brought SolidWorks forward, a blocked key), from its
    /// once-a-second tick. A beep and a line when it ends, with why. Null if the worker refused the mechanism.
    /// <paramref name="during"/>, if given, is called about every 250 ms while the hold-off is on, with the seconds since
    /// it went on (part E raises its box from there).
    /// </summary>
    private async Task<(JsonObject Started, JsonObject Ended)?> HoldAndShowLive(ChildProcess worker, string mechanism, int seconds, Func<double, Task>? during = null)
    {
        int seen = worker.Events().Count;
        var started = await StartHoldOff(worker, mechanism, seconds);
        if (started is null) return null;
        var ended = worker.WaitFor(e => ChildProcess.Ev(e) == "holdOff.ended", TimeSpan.FromSeconds(seconds + 60), ct: ct);
        var clock = Stopwatch.StartNew();
        int lastSaid = int.MaxValue;
        await Console.Error.WriteLineAsync($"  Hold-off ON ({seconds} s at most).");
        while (!ended.IsCompleted && clock.Elapsed.TotalSeconds < seconds + 5)
        {
            var events = worker.Events();
            for (; seen < events.Count; seen++)
            {
                if (ChildProcess.Ev(events[seen]) != "holdOff.tick" || events[seen]["samples"] is not JsonArray samples) continue;
                foreach (var s in samples.OfType<JsonObject>())
                {
                    if (Live(s) is { } line) await Console.Error.WriteLineAsync($"  [{s["t"]?.GetValue<double>():0.0} s] {line}");
                }
            }
            int left = Math.Max(0, seconds - (int)clock.Elapsed.TotalSeconds);
            if (left % 5 == 0 && left != lastSaid)
            {
                lastSaid = left;
                await Console.Error.WriteLineAsync($"  Hold-off still ON: {left} s left.");
            }
            if (during is not null && !ended.IsCompleted) await during(clock.Elapsed.TotalSeconds);
            await Task.WhenAny(ended, Task.Delay(250, ct));
        }
        if (!ended.IsCompleted) worker.Send("release");
        var end = await ended;
        string reason = end["reason"]?.GetValue<string>() ?? "?";
        Console.Beep(880, 250);
        Console.Beep(660, 250);
        string why = reason switch
        {
            "esc-esc" => "your two quick Esc presses ended it",
            "maxDuration" => "its time ran out",
            _ => reason,
        };
        await Console.Error.WriteLineAsync($"  Hold-off OFF now: {why}.");
        await RequireRemoved(worker, end, started);
        return (started, end);
    }

    /// <summary>One live line for a sample the worker took, or null for samples the user need not see.</summary>
    private static string? Live(JsonObject s)
    {
        if (s["esc"]?.GetValue<string>() is { } esc)
        {
            string gap = s["gapMs"] is JsonValue g && g.TryGetValue(out long ms) ? $" ({ms} ms after the Esc before)" : "";
            return esc switch
            {
                "single" => $"Esc seen{gap}: counted as one press; hold-off still ON.",
                "held-repeat" => "Esc held down: the repeats do not count; hold-off still ON.",
                "double" => $"Esc seen{gap}: second quick press, ending the hold-off.",
                "elsewhere" => s["foregroundIsSolidWorks"]?.GetValue<bool>() == true
                    ? "Esc pressed while another SolidWorks window (the box?) was in front: passed on to it, not counted; hold-off still ON."
                    : "Esc pressed in another app: passed on, not counted; hold-off still ON.",
                _ => $"Esc: {esc}",
            };
        }
        if (s["foregroundTry"] is not null)
            return s["frameIsForeground"]?.GetValue<bool>() == true
                ? "Your click on SolidWorks brought it to the front (the click itself was swallowed)."
                : "Your click on SolidWorks was swallowed, but SolidWorks did NOT come to the front.";
        if (s["blocked"]?.GetValue<string>() == "key") return "A key aimed at SolidWorks was blocked.";
        if (s["swallowed"]?.GetValue<string>() == "wheel") return "A mouse-wheel turn over SolidWorks was swallowed.";
        if (s["swallowed"]?.GetValue<string>() == "click" || s["blocked"]?.GetValue<string>() == "mouse") return "A click on SolidWorks was swallowed.";
        return null;
    }

    private sealed record TreeState(DocStamp? Stamp, IReadOnlyList<FeatureRow>? Tree);

    private TreeState ReadTree(ISldWorks app)
    {
        using var com = new ComScope();
        var doc = com.Add(app.GetOpenDocumentByName(Fx.Part)) as ModelDoc2;
        return doc is null ? new TreeState(null, null) : new TreeState(ModelReads.Stamp(doc), ModelReads.Tree(doc));
    }

    // ---- the worker ----------------------------------------------------------------------------------------------

    private async Task<ChildProcess> StartWorker(string role)
    {
        string exe = Path.Combine(AppContext.BaseDirectory, "Spike06.Worker.exe");
        var worker = ChildProcess.Start(exe, ["--pid", Sw.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture), "--role", role], log, $"spike06-{role}");
        try
        {
            var first = await worker.WaitFor(e => ChildProcess.Ev(e) is "worker.ready" or "worker.refused", TimeSpan.FromSeconds(30), ct: ct);
            if (ChildProcess.Ev(first) == "worker.refused") throw new InvalidOperationException($"The worker refused: {first["error"]}");
            return worker;
        }
        catch
        {
            worker.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The worker says whether it removed its hook or window. If it did not, the worker (the spike's own child, held by
    /// handle) is killed, which makes Windows remove both; a window still there after that, or a worker that will not
    /// die, is warned about loudly and stops the run.
    /// </summary>
    private async Task RequireRemoved(ChildProcess worker, JsonObject end, JsonObject started)
    {
        if (end["removed"]?.GetValue<bool>() == true) return;
        log.Event("holdOff.notRemoved", new { end = end.DeepClone() });
        worker.Kill();
        bool exited = await worker.WaitForExit(TimeSpan.FromSeconds(30));
        long hwnd = HwndOf(started);
        bool windowGone = hwnd == 0 || !Win32Windows.Exists(hwnd);
        if (exited && windowGone)
        {
            log.Event("holdOff.removedByKill", new { pid = worker.Pid });
            return;
        }
        Restore.WarnLoudly(Sw.Pid, "input",
            $"the hold-off could not remove itself and its worker (Spike06.Worker.exe, PID {worker.Pid}) did not end, so SolidWorks may not take clicks or keys (end that process in Task Manager).");
        throw new RestoreFailedException("The hold-off could not be removed.");
    }

    /// <summary>
    /// Asks the worker for a hold-off. A refusal (the worker's DPI awareness, a mechanism Windows will not set up) is
    /// told in the terminal and recorded, and that mechanism is skipped: null.
    /// </summary>
    private async Task<JsonObject?> StartHoldOff(ChildProcess worker, string mechanism, int seconds)
    {
        try
        {
            return await worker.Request("holdOff", new { mechanism, seconds }, TimeSpan.FromSeconds(30), ct);
        }
        catch (ChildCommandException ex)
        {
            log.Event("holdOff.refused", new { mechanism, error = ex.Message });
            await Console.Error.WriteLineAsync($"  The worker refused the {mechanism} hold-off ({ex.Message}); the spike skips it.");
            return null;
        }
    }

    /// <summary>Ends a worker that is done: asks it to exit (it releases any hold-off first), then disposes it, which
    /// kills it only if it is still there.</summary>
    private async Task StopWorker(ChildProcess worker)
    {
        if (!worker.HasExited)
        {
            try { worker.Send("exit"); }
            catch (IOException) { /* it is ending already */ }
            if (!await worker.WaitForExit(TimeSpan.FromSeconds(10))) log.Event("worker.exitTimedOut", new { pid = worker.Pid });
        }
        worker.Dispose();
    }

    private static bool Flag(JsonNode? node) => node is JsonValue v && v.TryGetValue(out bool b) && b;

    /// <summary>The blocking window's handle from a holdOff command's answer (0 for a hook).</summary>
    private static long HwndOf(JsonObject started) =>
        started["result"]?["hwnd"] is JsonValue v && v.TryGetValue(out long hwnd) ? hwnd : 0;

    private static string Describe(string mechanism) => mechanism switch
    {
        "window" => "an invisible window owned by the spike's SolidWorks covers its main window and swallows clicks",
        "window-unowned" => "an invisible window, not owned by SolidWorks, is kept over its main window and swallows clicks",
        "hook" => "a low-level input hook swallows clicks over the spike's SolidWorks main window, and keys while it has the focus",
        _ => "a low-level input hook swallows clicks and keys for every window of the spike's SolidWorks, its dialogs included",
    };

    // ---- the user and SolidWorks ----------------------------------------------------------------------------------

    private async Task Introduce()
    {
        _userInvolved = true;
        await UserPrompt.Step(log, "intro",
            $"""
            The spike's SolidWorks {(int)o.Version} is running, minimised: PID {Sw.Pid}. Bring it up yourself from the
            taskbar (the spike never moves the mouse or the focus). If more than one SolidWorks button is in the taskbar,
            this one is the SolidWorks {(int)o.Version} started last. It has the spike's test part open:
              {Fx.Part}
            Also open another app of your own to try during the hold-offs (Notepad is fine), and place it beside
            SolidWorks so you can see both and this terminal. Open nothing else in this SolidWorks.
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
                "test part. If you opened a file of your own in it, save and close it first.", askWhatYouSaw: false, ct);
        }
        catch (OperationCanceledException) { /* Ctrl+C at the prompt: close anyway, as asked */ }
        catch (EndOfStreamException)
        {
            await Console.Error.WriteLineAsync($"The terminal's input ended: the spike closes its SolidWorks (PID {_sw.Pid}) without the announcement.");
        }
    }

    /// <summary>On the way out: the spike's own box, if still up, is closed by the spike (WM_COMMAND to that box only).</summary>
    private async Task CloseBoxIfUp()
    {
        if (_box is null || _box.IsCompleted || _sw is null) return;
        var dismissed = await Dialogs.Dismiss(_sw.Pid, log, TimeSpan.FromSeconds(10));
        try { await _box.WaitAsync(TimeSpan.FromSeconds(30)); }
        catch (Exception ex) when (ex is TimeoutException or System.Runtime.InteropServices.COMException)
        {
            log.Event("box.notClosed", new { dismissed, error = ex.Message });
        }
    }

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
}
