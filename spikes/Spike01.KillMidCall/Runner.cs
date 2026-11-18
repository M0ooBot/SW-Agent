using System.Globalization;
using System.Text.Json.Nodes;

namespace SwAgent.Spikes.Spike01;

/// <summary>
/// Spike 1's five steps (SPEC/00 spike 1). The parent never holds a document pointer: every SolidWorks call under
/// study runs in a worker child (<c>Spike01.Worker.exe</c>), and every "new client" is a fresh worker process, as the
/// product's replacement worker would be. Results go to the JSON log as they happen and to a summary file at the end.
/// The SolidWorks instance is the run's own; it is restarted whenever a step could not leave it clean, and closed
/// at the end whatever happens.
/// </summary>
internal sealed class Runner(Options o, JsonLog log, Sta sta, string runId, string runDir, CancellationToken ct)
{
    public const string SummaryFile = "spike01-summary.json";

    private readonly string _workerExe = Path.Combine(AppContext.BaseDirectory, "Spike01.Worker.exe");
    private readonly List<ChildProcess> _children = [];
    private readonly JsonObject _summary = new() { ["runId"] = runId, ["started"] = JsonLog.Now() };
    private SwSession? _sw;

    private SwSession Sw => _sw ?? throw new InvalidOperationException("SolidWorks is not running.");

    public async Task<int> Run()
    {
        _summary["options"] = JsonLog.ToNode(o);
        log.Event("run.begin", new { runId, runDir, options = o, os = Environment.OSVersion.VersionString, dotnet = Environment.Version.ToString() });
        if (!File.Exists(_workerExe)) throw new FileNotFoundException("The worker executable is not beside the spike.", _workerExe);
        if (o.Steps.Contains(2) && !o.Steps.Contains(1)) throw new ArgumentException("Step 2 needs step 1's calibration (T).");
        try
        {
            _sw = await StartSolidWorks();
            FixtureSet? fx = null;
            if (o.Steps.Overlaps([1, 2, 3]))
            {
                fx = await Fixtures.Create(Sw, SpikePaths.FixturesFolder(runId), log, new FixtureOptions { HeavyTargetSeconds = o.HeavyTargetSeconds }, ct);
                _summary["fixtures"] = JsonLog.ToNode(fx);
                await Restart("a fresh instance for the measurements, holding nothing from the fixture build");
            }

            IReadOnlyDictionary<string, double>? t = null;
            if (o.Steps.Contains(1)) t = await Step1Calibrate(fx!);
            if (o.Steps.Contains(2)) await Step2KillInsideCall(fx!, t!);
            if (o.Steps.Contains(3)) await Step3HeldReference(fx!);
            if (o.Steps.Contains(4)) await Step4BehindDialog();
            if (o.Steps.Contains(5)) await Step5KillBehindDialog();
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
            // The spike's own box first (Ctrl+C during step 4 or 5): while it is up, SolidWorks cannot answer the
            // calls Stop makes to check for foreign documents and close the spike's own.
            await DismissLeftoverBox();
            foreach (var child in _children.Where(c => !c.HasExited)) child.Kill();
            if (_sw is not null)
            {
                try { await _sw.Stop(); }
                catch (Exception ex) { log.Event("sw.stopFailed", new { pid = _sw.Pid, error = ex.Message }); }
            }
            _summary["finished"] = JsonLog.Now();
            await File.WriteAllTextAsync(Path.Combine(runDir, SummaryFile), _summary.ToJsonString(new() { WriteIndented = true }), CancellationToken.None);
            log.Event("run.summary", new { file = Path.Combine(runDir, SummaryFile) });
        }
    }

    // ---- step 1 --------------------------------------------------------------------------------

    /// <summary>OpenDoc6 hidden, OpenDoc6 visible and ForceRebuild3 of the heavy part, ten times each; T is the median.</summary>
    private async Task<IReadOnlyDictionary<string, double>> Step1Calibrate(FixtureSet fx)
    {
        log.Event("step1.begin", new { fx.HeavyPart, runs = o.CalibrationRuns });
        var w = await Worker("calibrate");
        var done = await w.Request("calibrate", new { path = fx.HeavyPart, runs = o.CalibrationRuns }, TimeSpan.FromHours(1), ct);
        await Exit(w);
        var medians = done["result"]!["medianMs"]!.AsObject();
        var t = new Dictionary<string, double>
        {
            ["open-hidden"] = medians["openHidden"]!.GetValue<double>(),
            ["open-visible"] = medians["openVisible"]!.GetValue<double>(),
            ["rebuild"] = medians["rebuild"]!.GetValue<double>(),
        };
        _summary["step1"] = new JsonObject { ["tMs"] = JsonLog.ToNode(t), ["calibration"] = done["result"]!.DeepClone() };
        _summary["tMsPerCall"] = JsonLog.ToNode(t); // open-hidden, open-visible, rebuild: the T each step 2 kill is a fraction of
        log.Event("step1.done", new { tMs = t });
        return t;
    }

    // ---- step 2 --------------------------------------------------------------------------------

    /// <summary>For each call and fraction: the child starts the call, the parent kills it at that fraction of T,
    /// and a new client probes until SolidWorks answers.</summary>
    private async Task Step2KillInsideCall(FixtureSet fx, IReadOnlyDictionary<string, double> t)
    {
        var trials = new JsonArray();
        _summary["step2"] = trials;
        foreach (var call in o.Calls)
        {
            foreach (var fraction in o.Fractions)
                trials.Add(await CountedTrial(fx, call, fraction, t[call]));
        }
    }

    /// <summary>
    /// One kill point, repeated (up to <see cref="Options.UncountedRetries"/> more times) only while the call returned
    /// before the kill landed: such an attempt says nothing about a kill inside the call. Every attempt is kept.
    /// </summary>
    private async Task<JsonObject> CountedTrial(FixtureSet fx, string call, double fraction, double tMs)
    {
        var attempts = new JsonArray();
        bool counted = false, retry = true;
        for (int attempt = 1; attempt <= 1 + o.UncountedRetries && retry; attempt++)
        {
            var result = await Guarded($"step 2 {call} at {fraction:0.##} T, attempt {attempt}", () => KillTrial(fx, call, fraction, tMs));
            result["attempt"] = attempt;
            attempts.Add(result);
            counted = result["counted"]?.GetValue<bool>() == true;
            // Only a call that returned before the kill is tried again; a failed trial is recorded once (Guarded
            // has already restarted SolidWorks for it) and not repeated.
            retry = !counted && result["returnedBeforeKill"] is JsonObject;
            log.Event("step2.attempt", new { call, fraction, attempt, counted, failed = result["failed"]?.DeepClone(), retry });
        }
        return new JsonObject
        {
            ["call"] = call,
            ["fraction"] = fraction,
            ["tMs"] = tMs,
            ["counted"] = counted,
            ["attempts"] = attempts,
        };
    }

    private async Task<JsonObject> KillTrial(FixtureSet fx, string call, double fraction, double tMs)
    {
        log.Event("step2.trial.begin", new { call, fraction, tMs });
        var victim = await Worker("victim");
        string? heavyTitle = null;
        if (call == "rebuild")
        {
            var opened = await victim.Request("open", new { path = fx.HeavyPart, hidden = false }, TimeSpan.FromMinutes(10), ct);
            heavyTitle = opened["result"]!["title"]!.GetValue<string>();
        }

        int id = call == "rebuild"
            ? victim.Send("rebuild", new { title = heavyTitle })
            : victim.Send("open", new { path = fx.HeavyPart, hidden = call == "open-hidden" });
        var entered = await victim.WaitFor(e => ChildProcess.IdOf(e) == id && ChildProcess.Ev(e) is "call.entered" or "cmd.failed",
            TimeSpan.FromMinutes(5), failOn: true, ct);
        var enteredAt = Time(entered);
        var killedAt = await KillAt(victim, enteredAt + TimeSpan.FromMilliseconds(tMs * fraction));
        await victim.WaitForExit(TimeSpan.FromSeconds(30));
        var returned = victim.Events().FirstOrDefault(e => ChildProcess.IdOf(e) == id && ChildProcess.Ev(e) == "call.returned");

        var probe = await NewClientProbe(TimeSpan.FromMinutes(o.ProbeLimitMinutes), killedAt);
        var trial = new JsonObject
        {
            ["call"] = call,
            ["fraction"] = fraction,
            ["tMs"] = tMs,
            ["enteredAt"] = Iso(enteredAt),
            ["killedAt"] = Iso(killedAt),
            ["killAfterEnteredMs"] = (killedAt - enteredAt).TotalMilliseconds,
            ["counted"] = returned is null,
            ["returnedBeforeKill"] = returned?.DeepClone(),
            ["probe"] = probe,
        };
        trial["documentAfter"] = DocumentState(probe["snapshot"] as JsonObject, fx.HeavyPart);
        log.Event("step2.trial", trial.DeepClone());
        return trial;
    }

    // ---- step 3 --------------------------------------------------------------------------------

    /// <summary>
    /// The child opens the fixture assembly hidden and keeps the ModelDoc2 and a few features; it is killed (holding,
    /// then, in the repeat, after releasing everything) and a new client tries QuitDoc on every document at once and
    /// every 10 s for up to <see cref="Options.HoldMinutes"/>. First, as a control not in the spec, the same close is
    /// tried once while the holder is still alive, which shows whether holding blocks a close at all.
    /// </summary>
    private async Task Step3HeldReference(FixtureSet fx)
    {
        var results = new JsonArray();
        _summary["step3"] = results;
        foreach (var variant in new[] { "control-live-holder", "killed-holding", "killed-after-release" })
            results.Add(await Guarded($"step 3 {variant}", () => HeldTrial(fx, variant)));
    }

    private async Task<JsonObject> HeldTrial(FixtureSet fx, string variant)
    {
        log.Event("step3.trial.begin", new { variant, fx.Assembly });
        var holder = await Worker("holder");
        var hold = await holder.Request("hold", new { path = fx.Assembly, features = 5 }, TimeSpan.FromMinutes(10), ct);
        var paths = hold["result"]!["documentsAdded"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        var trial = new JsonObject { ["variant"] = variant, ["held"] = hold["result"]!.DeepClone() };

        if (variant == "control-live-holder")
        {
            var closer = await Worker("closer");
            var once = await closer.Request("close-retry", new { paths, intervalSeconds = 10, maxSeconds = 0 }, TimeSpan.FromMinutes(5), ct);
            trial["closeWhileHolderAlive"] = once["result"]!.DeepClone();
            await holder.Request("release-all", null, TimeSpan.FromMinutes(1), ct);
            await Exit(holder);
            trial["cleanup"] = await Cleanup(closer);
            await Exit(closer);
        }
        else
        {
            if (variant == "killed-after-release")
                trial["released"] = (await holder.Request("release-all", null, TimeSpan.FromMinutes(1), ct))["result"]!.DeepClone();
            var killedAt = holder.Kill();
            await holder.WaitForExit(TimeSpan.FromSeconds(30));
            trial["killedAt"] = Iso(killedAt);

            var closer = await Worker("closer");
            var res = await closer.Request("close-retry", new { paths, intervalSeconds = 10, maxSeconds = o.HoldMinutes * 60 },
                TimeSpan.FromMinutes(o.HoldMinutes + 5), ct);
            var result = res["result"]!.AsObject();
            var after = new JsonObject();
            foreach (var (path, at) in result["closedAt"]!.AsObject())
                after[path] = at is null ? null : (Time(at.GetValue<string>()) - killedAt).TotalSeconds;
            trial["closeRetry"] = result.DeepClone();
            trial["closedSecondsAfterKill"] = after;
            // Documents still open after the retries make the cleanup fail too, which restarts SolidWorks.
            trial["cleanup"] = await Cleanup(closer);
            await Exit(closer);
        }
        log.Event("step3.trial", trial.DeepClone());
        return trial;
    }

    // ---- steps 4 and 5 -------------------------------------------------------------------------

    /// <summary>The child's call blocks behind a SendMsgToUser2 box for <see cref="Options.DialogSeconds"/>, with and
    /// without a heartbeat posted to its STA every second; then the parent dismisses the box.</summary>
    private async Task Step4BehindDialog()
    {
        var runs = new JsonArray();
        _summary["step4"] = runs;
        foreach (var hb in o.HeartbeatRuns)
            runs.Add(await Guarded($"step 4 heartbeat {hb}", () => BehindDialogRun(hb)));
    }

    private async Task<JsonObject> BehindDialogRun(HeartbeatTarget hb)
    {
        log.Event("step4.run.begin", new { heartbeat = hb.ToString(), seconds = o.DialogSeconds });
        var w = await Worker("dialog");
        JsonNode? idle = null;
        if (hb != HeartbeatTarget.None)
            idle = (await w.Request("heartbeat", new { heartbeat = hb.ToString(), seconds = 3 }, TimeSpan.FromMinutes(1), ct))["result"]!.DeepClone();

        int id = w.Send("dialog", new { text = DialogText($"step 4, heartbeat {hb}", o.DialogSeconds), heartbeat = hb.ToString() });
        var entered = Time(await w.WaitFor(e => ChildProcess.IdOf(e) == id && ChildProcess.Ev(e) is "call.entered" or "cmd.failed",
            TimeSpan.FromMinutes(2), failOn: true, ct));
        var seen = await WaitForDialog(TimeSpan.FromSeconds(30));
        var remaining = entered + TimeSpan.FromSeconds(o.DialogSeconds) - DateTime.UtcNow;
        if (remaining > TimeSpan.Zero) await Task.Delay(remaining, ct);
        var dismiss = await DismissOrAskUser(w, id);
        var done = await w.WaitFor(e => ChildProcess.IdOf(e) == id && ChildProcess.Ev(e) is "cmd.done" or "cmd.failed",
            TimeSpan.FromMinutes(2), failOn: true, ct);
        await Exit(w);

        var run = new JsonObject
        {
            ["heartbeat"] = hb.ToString(),
            ["idleControl"] = idle,
            ["dialogSeen"] = JsonLog.ToNode(seen),
            ["dismiss"] = dismiss,
            ["call"] = done["result"]!.DeepClone(),
        };
        log.Event("step4.run", run.DeepClone());
        return run;
    }

    /// <summary>As step 4 with the heartbeat, then the child is killed with the box up: does the box stay, and does
    /// SolidWorks answer a new client before and after the box is dismissed? One deadline, <see cref="Options.Step5BoxSeconds"/>
    /// after the call entered, bounds everything before the dismissal, so the box is up no longer than its text says.</summary>
    private async Task Step5KillBehindDialog() =>
        _summary["step5"] = await Guarded("step 5", KillBehindDialog);

    private async Task<JsonObject> KillBehindDialog()
    {
        log.Event("step5.begin", new { boxSeconds = o.Step5BoxSeconds, killAfterSeconds = o.Step5KillAfterSeconds });
        var w = await Worker("dialog");
        int id = w.Send("dialog", new { text = DialogText("step 5", o.Step5BoxSeconds), heartbeat = "Window" });
        var entered = Time(await w.WaitFor(e => ChildProcess.IdOf(e) == id && ChildProcess.Ev(e) is "call.entered" or "cmd.failed",
            TimeSpan.FromMinutes(2), failOn: true, ct));
        var deadline = entered + TimeSpan.FromSeconds(o.Step5BoxSeconds);
        TimeSpan Left() => deadline - DateTime.UtcNow is var left && left > TimeSpan.Zero ? left : TimeSpan.Zero;

        var seen = await WaitForDialog(Min(TimeSpan.FromSeconds(30), Left()));
        var killAt = entered + TimeSpan.FromSeconds(o.Step5KillAfterSeconds);
        if (killAt > DateTime.UtcNow) await Task.Delay(killAt - DateTime.UtcNow, ct);
        var killedAt = w.Kill();
        await w.WaitForExit(Min(TimeSpan.FromSeconds(30), Left()));

        await Task.Delay(Min(TimeSpan.FromSeconds(1), Left()), ct);
        var after1s = Dialogs.Find(Sw.Pid);
        await Task.Delay(Min(TimeSpan.FromSeconds(4), Left()), ct);
        var after5s = Dialogs.Find(Sw.Pid);

        // The new client: does it attach and answer while the box is still up? Its probe is sent without waiting, so
        // an attempt that blocks (rather than being rejected) cannot keep the box up past the deadline.
        var probe = await Worker("probe", retryWindow: TimeSpan.Zero, waitAttached: false);
        var attached = await TryWaitAttached(probe, Left());
        int? probeId = null;
        if (attached is not null && ChildProcess.Ev(attached) == "attach.done")
        {
            probeId = probe.Send("probe", new { intervalMs = 250, maxSeconds = (int)Math.Ceiling(Left().TotalSeconds), stopOnAnswer = true });
            await TryWaitDone(probe, probeId.Value, Left());
        }

        bool stillUp = Dialogs.Find(Sw.Pid).Count > 0;
        log.Event("step5.dismissing", new { stillUp, secondsAfterEntered = (DateTime.UtcNow - entered).TotalSeconds });
        JsonNode? dismiss = stillUp ? await DismissOrAskUser(null, null) : null;
        var dismissedAt = DateTime.UtcNow;

        var probeLimit = TimeSpan.FromMinutes(o.ProbeLimitMinutes);
        attached ??= await TryWaitAttached(probe, probeLimit);
        bool attachedOk = attached is not null && ChildProcess.Ev(attached) == "attach.done";
        JsonNode? probeBefore = null, probeAfter = null;
        if (probeId is { } first)
            probeBefore = (await probe.WaitFor(e => ChildProcess.IdOf(e) == first && ChildProcess.Ev(e) is "cmd.done" or "cmd.failed",
                probeLimit, failOn: true, ct))["result"]!.DeepClone();
        if (attachedOk)
            probeAfter = (await probe.Request("probe", new { intervalMs = 250, maxSeconds = (int)probeLimit.TotalSeconds, stopOnAnswer = true },
                probeLimit + TimeSpan.FromMinutes(1), ct))["result"]!.DeepClone();

        // Every RevisionNumber attempt, and whether it ended (answered or rejected) before the box was dismissed.
        var attempts = new JsonArray(probe.Events()
            .Where(e => ChildProcess.Ev(e) == "probe.attempt.end")
            .Select(e => (JsonNode)new JsonObject
            {
                ["n"] = e["n"]?.DeepClone(),
                ["ok"] = e["ok"]?.DeepClone(),
                ["ms"] = e["ms"]?.DeepClone(),
                ["endedBeforeDismiss"] = Time(e) < dismissedAt,
            }).ToArray());

        var result = new JsonObject
        {
            ["dialogSeen"] = JsonLog.ToNode(seen),
            ["killedAt"] = Iso(killedAt),
            ["dialogUp1sAfterKill"] = after1s.Count > 0,
            ["dialogUp5sAfterKill"] = after5s.Count > 0,
            ["dialogUpBeforeDismiss"] = stillUp,
            ["newClientAttach"] = attached?.DeepClone(),
            ["attachedBeforeDismiss"] = attached is not null && Time(attached) < dismissedAt,
            ["probeSentBeforeDismiss"] = probeBefore,
            ["dismiss"] = dismiss,
            ["dismissedAt"] = Iso(dismissedAt),
            ["probeAfterDismiss"] = probeAfter,
            ["probeAttempts"] = attempts,
            ["boxUpSeconds"] = (dismissedAt - entered).TotalSeconds,
            ["solidWorksExited"] = Sw.HasExited,
        };
        if (attachedOk)
        {
            result["snapshot"] = (await probe.Request("snap", null, TimeSpan.FromMinutes(2), ct))["result"]!.DeepClone();
            result["cleanup"] = await Cleanup(probe);
            await Exit(probe);
        }
        else
        {
            probe.Kill();
            await Restart(Sw.HasExited ? "step 5: SolidWorks exited" : "step 5: the new client never attached");
        }
        log.Event("step5.done", result.DeepClone());
        return result;
    }

    // ---- shared pieces ---------------------------------------------------------------------------

    /// <summary>
    /// Runs one trial so that its failure costs only that trial, not the whole consented run: the failure is logged
    /// and recorded, the trial's workers are killed, and SolidWorks is restarted so the next trial starts clean.
    /// Cancellation (Ctrl+C) still ends the run.
    /// </summary>
    private async Task<JsonObject> Guarded(string what, Func<Task<JsonObject>> trial)
    {
        int before = _children.Count;
        try
        {
            return await trial();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Event("trial.failed", new { what, error = ex.Message, type = ex.GetType().Name, stack = ex.ToString() });
            foreach (var child in _children.Skip(before).Where(c => !c.HasExited)) child.Kill();
            await Restart($"{what} failed");
            return new JsonObject { ["trial"] = what, ["failed"] = $"{ex.GetType().Name}: {ex.Message}" };
        }
    }

    private async Task<SwSession> StartSolidWorks() =>
        await SwSession.Start(sta, log, o.Policy, runId, o.Version, ct: ct);

    private async Task Restart(string reason)
    {
        log.Event("sw.restart", new { reason });
        var old = _sw;
        _sw = null;
        if (old is not null) await old.Stop();
        ct.ThrowIfCancellationRequested(); // Ctrl+C while the old instance was closing: start nothing new
        _sw = await StartSolidWorks();
    }

    /// <summary>Starts a worker child attached to this run's SolidWorks; waits for it to attach unless told not to.</summary>
    private async Task<ChildProcess> Worker(string role, TimeSpan? retryWindow = null, bool waitAttached = true)
    {
        var args = new List<string> { "--pid", Sw.Pid.ToString(CultureInfo.InvariantCulture), "--role", role };
        if (retryWindow is { } rw) args.AddRange(["--retry-window-ms", ((int)rw.TotalMilliseconds).ToString(CultureInfo.InvariantCulture)]);
        var child = ChildProcess.Start(_workerExe, args, log, role);
        _children.Add(child);
        if (waitAttached)
        {
            var e = await child.WaitFor(x => ChildProcess.Ev(x) is "attach.done" or "worker.attachFailed", TimeSpan.FromMinutes(5), ct: ct);
            if (ChildProcess.Ev(e) != "attach.done") throw new InvalidOperationException($"Worker {role} could not attach: {e["error"]}");
        }
        return child;
    }

    private async Task<JsonObject?> TryWaitAttached(ChildProcess probe, TimeSpan limit)
    {
        try { return await probe.WaitFor(x => ChildProcess.Ev(x) is "attach.done" or "worker.attachFailed", limit, ct: ct); }
        catch (TimeoutException) { return null; }
    }

    private async Task<bool> TryWaitDone(ChildProcess child, int id, TimeSpan limit)
    {
        try
        {
            await child.WaitFor(x => ChildProcess.IdOf(x) == id && ChildProcess.Ev(x) is "cmd.done" or "cmd.failed", limit, ct: ct);
            return true;
        }
        catch (TimeoutException) { return false; }
    }

    /// <summary>A fresh worker attaches and calls RevisionNumber every 250 ms until SolidWorks answers; then it takes
    /// a snapshot and cleans up what the killed client left, as a journal replay would.</summary>
    private async Task<JsonObject> NewClientProbe(TimeSpan limit, DateTime killedAt)
    {
        var probe = await Worker("probe", retryWindow: TimeSpan.Zero, waitAttached: false);
        var result = new JsonObject();
        var attached = await TryWaitAttached(probe, limit);
        if (attached is null || ChildProcess.Ev(attached) != "attach.done")
        {
            // SolidWorks dying after the kill is a finding, not a harness failure: record it, then restart.
            bool exited = Sw.HasExited;
            result["answered"] = false;
            result["solidWorksExited"] = exited;
            result["attach"] = attached?.DeepClone();
            log.Event("probe.noAnswer", new { solidWorksExited = exited, pid = Sw.Pid });
            probe.Kill();
            await Restart(exited ? "SolidWorks exited after the kill" : $"the new client got no answer within {limit.TotalMinutes} min");
            return result;
        }

        // First occurrence of each attach phase (a rejected attach is retried and logs its phases again).
        var phases = probe.Events().Where(e => ChildProcess.Ev(e) is "attach.monikerBound" or "attach.queryInterface" or "attach.processIdRead" or "attach.done")
            .GroupBy(e => ChildProcess.Ev(e)!)
            .ToDictionary(g => g.Key, g => (Time(g.First()) - killedAt).TotalMilliseconds);
        var revision = await probe.Request("probe", new { intervalMs = 250, maxSeconds = (int)limit.TotalSeconds, stopOnAnswer = true }, limit + TimeSpan.FromMinutes(1), ct);
        var first = revision["result"]!["firstAnswer"]?.GetValue<string>();
        result["answered"] = first is not null;
        result["solidWorksExited"] = false;
        result["attachPhasesMsAfterKill"] = JsonLog.ToNode(phases);
        result["firstRevisionAnswerMsAfterKill"] = first is null ? null : (Time(first) - killedAt).TotalMilliseconds;
        result["probe"] = revision["result"]!.DeepClone();
        result["snapshot"] = (await probe.Request("snap", null, TimeSpan.FromMinutes(2), ct))["result"]!.DeepClone();
        result["cleanup"] = await Cleanup(probe);
        await Exit(probe);
        return result;
    }

    /// <summary>
    /// Has the worker close the harness's own documents and restore DocumentVisible; restarts SolidWorks if that
    /// fails. A document the harness did not make (the worker leaves it alone) stops the run until the user has
    /// closed it themselves: it would both be at risk in a restart and spoil the next measurement.
    /// </summary>
    private async Task<JsonNode?> Cleanup(ChildProcess worker)
    {
        try
        {
            var done = await worker.Request("cleanup", null, TimeSpan.FromMinutes(3), ct);
            var result = done["result"]!.DeepClone();
            // Unknown counts as foreign: a cleanup that could not read the open documents also waits for the user.
            bool askUser = result["readable"]?.GetValue<bool>() != true || result["foreign"] is JsonArray { Count: > 0 };
            if (askUser && !await Sw.WaitUntilNoForeignDocuments("between spike steps"))
            {
                await Restart("SolidWorks exited while the user was asked about their documents");
                return result;
            }
            if (result["clean"]?.GetValue<bool>() != true) await Restart("cleanup left the spike's documents open or DocumentVisible off");
            return result;
        }
        catch (Exception ex) when (ex is ChildCommandException or TimeoutException)
        {
            await Restart($"cleanup failed: {ex.Message}");
            return new JsonObject { ["failed"] = ex.Message };
        }
    }

    /// <summary>Kills at <paramref name="atUtc"/>: sleeps to just before it, then spins, so the timer's resolution
    /// does not move short kills.</summary>
    private async Task<DateTime> KillAt(ChildProcess child, DateTime atUtc)
    {
        var sleep = atUtc - DateTime.UtcNow - TimeSpan.FromMilliseconds(30);
        if (sleep > TimeSpan.Zero) await Task.Delay(sleep, ct);
        while (DateTime.UtcNow < atUtc) Thread.SpinWait(100);
        return child.Kill();
    }

    private async Task<IReadOnlyList<SpikeDialog>> WaitForDialog(TimeSpan limit)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.Elapsed < limit)
        {
            var found = Dialogs.Find(Sw.Pid);
            if (found.Count > 0)
            {
                log.Event("dialog.seen", new { afterMs = clock.ElapsedMilliseconds, found, foreground = Win32Windows.Foreground() });
                return found;
            }
            await Task.Delay(250, ct);
        }
        log.Event("dialog.notSeen", new
        {
            seconds = limit.TotalSeconds,
            windows = Win32Windows.TopLevelOf(Sw.Pid, visibleOnly: true),
            frameHung = Sw.FrameHwnd != 0 ? Win32Windows.IsHung(Sw.FrameHwnd) : (bool?)null,
        });
        return [];
    }

    /// <summary>
    /// Dismisses the harness's own box; if that does not work, asks the user to click its OK and waits. The box
    /// counts as gone when the worker's call has returned (<paramref name="caller"/> and <paramref name="id"/>), or,
    /// with no live caller, when no marked box is visible: a box whose text Win32 cannot read is still waited for.
    /// </summary>
    private async Task<JsonNode?> DismissOrAskUser(ChildProcess? caller, int? id)
    {
        bool Gone() => caller is not null
            ? caller.Events().Any(e => ChildProcess.IdOf(e) == id && ChildProcess.Ev(e) is "call.returned" or "cmd.failed")
            : Dialogs.Find(Sw.Pid).Count == 0;

        async Task<bool> GoneWithin(TimeSpan limit)
        {
            var wait = System.Diagnostics.Stopwatch.StartNew();
            while (!Gone())
            {
                if (wait.Elapsed > limit) return false;
                await Task.Delay(100, ct);
            }
            return true;
        }

        var r = await Dialogs.Dismiss(Sw.Pid, log, TimeSpan.FromSeconds(10));
        var node = JsonLog.ToNode(r)!.AsObject();
        if (await GoneWithin(TimeSpan.FromSeconds(r.Closed ? 10 : 1)))
        {
            node["dismissedBy"] = r.Closed ? "harness" : "nobody: the box had gone";
            return node;
        }

        await Console.Error.WriteLineAsync(
            $"The harness could not close its own SolidWorks box \"{Dialogs.Marker}\" ({r.Problem}). " +
            "Please click OK on that box, and only that one. Waiting up to 15 minutes.");
        log.Event("dialog.askedUser", new { r.Problem });
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!Gone())
        {
            if (clock.Elapsed > TimeSpan.FromMinutes(15)) throw new TimeoutException("The spike's dialog was not closed.");
            await Task.Delay(1000, ct);
        }
        node["dismissedBy"] = "user";
        node["userClosedAfterSeconds"] = clock.Elapsed.TotalSeconds;
        log.Event("dialog.closedByUser", new { seconds = clock.Elapsed.TotalSeconds });
        return node;
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private async Task DismissLeftoverBox()
    {
        if (_sw is null || _sw.HasExited) return;
        try
        {
            if (Dialogs.Find(_sw.Pid).Count == 0) return;
            log.Event("run.dismissingLeftoverBox", new { pid = _sw.Pid });
            await Dialogs.Dismiss(_sw.Pid, log, TimeSpan.FromSeconds(10));
        }
        catch (Exception ex) { log.Event("run.leftoverBoxFailed", new { error = ex.Message }); }
    }

    private static string DialogText(string what, int seconds) =>
        $"{Dialogs.Marker}. Spike 1 ({what}) closes this box itself in about {seconds} s. Please leave it alone.";

    private static async Task Exit(ChildProcess child)
    {
        if (child.HasExited) return;
        child.Send("exit");
        if (!await child.WaitForExit(TimeSpan.FromSeconds(30))) child.Kill();
    }

    private static JsonObject DocumentState(JsonObject? snapshot, string path)
    {
        var state = new JsonObject { ["path"] = path };
        if (snapshot is null) return state;
        var doc = snapshot["documents"]?.AsArray().OfType<JsonObject>()
            .FirstOrDefault(d => string.Equals(d["path"]?.GetValue<string>(), path, StringComparison.OrdinalIgnoreCase));
        state["open"] = doc is not null;
        state["visible"] = doc?["visible"]?.DeepClone();
        state["documentVisible"] = snapshot["documentVisible"]?.DeepClone();
        return state;
    }

    private static DateTime Time(JsonObject e) => Time(e["t"]!.GetValue<string>());

    private static DateTime Time(string iso) => DateTime.Parse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();

    private static string Iso(DateTime t) => t.ToString("O", CultureInfo.InvariantCulture);
}
