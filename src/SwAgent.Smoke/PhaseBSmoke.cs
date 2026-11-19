using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Journal;
using SwAgent.Host.Journal;
using SwAgent.Host.Sta;
using SwAgent.Win32.Windows;

namespace SwAgent.Smoke;

/// <summary>One Phase B Smoke case (SPEC/02 §16), with the acceptance item of SPEC/02 §17 it checks.</summary>
/// <param name="Name">Its name on the command line (<c>--case</c>).</param>
/// <param name="Item">The §17 item.</param>
/// <param name="Title">What it checks.</param>
/// <param name="NeedsB4">It needs batch B4 (the watchdog, §5.1's dialog rows, deadline suspension).</param>
/// <param name="RunAsync">The case.</param>
internal sealed record PhaseBCase(string Name, int Item, string Title, bool NeedsB4, Func<SmokeRig, Checks, Task> RunAsync)
{
    /// <summary>Its section in the table.</summary>
    public string Section => string.Create(CultureInfo.InvariantCulture, $"B§17.{Item} {Title}");
}

/// <summary>
/// The SolidWorks 2026 instances Smoke starts for the Phase B cases (at most two at a time: the pin and the two
/// slots cases need both), the fixtures, made once in the first of them, and the heavy part. Every instance it
/// started is closed at the end (only when nothing but Smoke's own documents is open in it). Never any other.
/// </summary>
internal sealed class SmokeRig : IAsyncDisposable
{
    private readonly List<OwnSolidWorks> _running = [];
    private readonly List<string> _foreground = [];

    /// <summary>Makes the rig; nothing starts yet.</summary>
    public SmokeRig()
    {
        Sta = new StaRunner("SwAgent.Smoke STA", new ComMessageFilter());
        Folder = WorkerSmoke.NewFixtureFolder();
    }

    /// <summary>The STA thread every call to Smoke's own instances runs on.</summary>
    public StaRunner Sta { get; }

    /// <summary>The run's fixture folder.</summary>
    public string Folder { get; }

    /// <summary>The fixtures, once made.</summary>
    public SmokeFixtureSet? Fixtures { get; private set; }

    /// <summary>The heavy part, once made.</summary>
    public HeavyPart? Heavy { get; private set; }

    /// <summary>What each instance did with the foreground, for the table.</summary>
    public IReadOnlyList<string> Foreground => _foreground;

    /// <summary>Whether a path is Smoke's own (in its fixture folder, or unsaved).</summary>
    /// <param name="path">The document's path.</param>
    /// <returns>True for Smoke's own.</returns>
    public bool IsOwn(string path) => path.Length == 0 || path.StartsWith(Folder, StringComparison.OrdinalIgnoreCase);

    /// <summary>Starts another SolidWorks 2026 of Smoke's own.</summary>
    /// <returns>It.</returns>
    public async Task<OwnSolidWorks> StartAsync()
    {
        var sw = await OwnSolidWorks.StartAsync(Sta, WorkerSmoke.Say).ConfigureAwait(false);
        _running.Add(sw);
        return sw;
    }

    /// <summary>Smoke's first running instance (started if none runs), with the fixtures made.</summary>
    /// <returns>It.</returns>
    public async Task<OwnSolidWorks> PrimaryAsync()
    {
        var sw = _running.FirstOrDefault(s => !s.HasExited) ?? await StartAsync().ConfigureAwait(false);
        if (Fixtures is null)
        {
            Fixtures = await sw.RunAsync(app => SmokeFixtures.Create(app, Folder)).ConfigureAwait(false);
            WorkerSmoke.Say($"fixtures in {Folder}");
        }
        return sw;
    }

    /// <summary>Smoke's second running instance (started if only one runs).</summary>
    /// <returns>It.</returns>
    public async Task<OwnSolidWorks> SecondaryAsync()
    {
        var primary = await PrimaryAsync().ConfigureAwait(false);
        return _running.FirstOrDefault(s => s != primary && !s.HasExited) ?? await StartAsync().ConfigureAwait(false);
    }

    /// <summary>The heavy part, made (and left open) in the primary instance when it is not yet.</summary>
    /// <returns>It.</returns>
    public async Task<HeavyPart> HeavyAsync()
    {
        var sw = await PrimaryAsync().ConfigureAwait(false);
        if (Heavy is { } made && await sw.RunAsync(app => OwnSolidWorks.Documents(app).Any(d => string.Equals(d.Path, made.Path, StringComparison.OrdinalIgnoreCase))).ConfigureAwait(false))
            return made;
        if (Heavy is { } saved)
        {
            await OpenAsync(sw, saved.Path, swDocumentTypes_e.swDocPART).ConfigureAwait(false);
            return saved;
        }
        Heavy = await SmokeHeavyPart.CreateAsync(sw, Folder, WorkerSmoke.Say).ConfigureAwait(false);
        return Heavy;
    }

    /// <summary>Closes one of Smoke's instances (only when nothing but Smoke's own documents is open in it).</summary>
    /// <param name="sw">The instance.</param>
    /// <returns>A task that ends when it has exited.</returns>
    public async Task CloseAsync(OwnSolidWorks sw)
    {
        ArgumentNullException.ThrowIfNull(sw);
        if (!_running.Remove(sw))
            return;
        try
        {
            if (!sw.HasExited)
                await sw.StopAsync(IsOwn, WorkerSmoke.Say).ConfigureAwait(false);
        }
        finally
        {
            _foreground.Add(sw.Foreground.Describe());
            sw.Dispose();
        }
    }

    /// <summary>Closes every instance Smoke started (the pin case's "no SolidWorks" start).</summary>
    /// <returns>A task that ends when they have exited.</returns>
    public async Task CloseAllAsync()
    {
        foreach (var sw in _running.ToList())
            await CloseAsync(sw).ConfigureAwait(false);
    }

    /// <summary>Opens a document visibly in one of Smoke's instances.</summary>
    /// <param name="sw">The instance.</param>
    /// <param name="path">The document.</param>
    /// <param name="type">Its type.</param>
    /// <returns>A task that ends when it is open.</returns>
    public static Task OpenAsync(OwnSolidWorks sw, string path, swDocumentTypes_e type)
    {
        ArgumentNullException.ThrowIfNull(sw);
        return sw.RunAsync(app =>
        {
            int errors = 0, warnings = 0;
            var doc = app.OpenDoc6(path, (int)type, (int)swOpenDocOptions_e.swOpenDocOptions_Silent, string.Empty, ref errors, ref warnings)
                ?? throw new InvalidOperationException($"OpenDoc6 of {path} failed (errors {errors}, warnings {warnings}).");
            Marshal.ReleaseComObject(doc);
            return true;
        });
    }

    /// <summary>Closes a document in one of Smoke's instances (without saving).</summary>
    /// <param name="sw">The instance.</param>
    /// <param name="path">The document.</param>
    /// <returns>A task that ends when it is closed.</returns>
    public static Task CloseDocumentAsync(OwnSolidWorks sw, string path)
    {
        ArgumentNullException.ThrowIfNull(sw);
        return sw.RunAsync(app =>
        {
            app.QuitDoc(path);
            return true;
        });
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        foreach (var sw in _running.ToList())
        {
            try
            {
                await CloseAsync(sw).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // Every instance gets its chance to close.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                WorkerSmoke.Say($"SolidWorks PID {sw.Pid} did not close: {ex.GetType().Name}: {ex.Message}");
            }
        }
        Sta.Dispose();
    }
}

/// <summary>
/// Smoke's Phase B cases (SPEC/02 §16, "SwAgent.Smoke against SolidWorks 2026 it starts itself"), in SPEC/02 §17's
/// order, each through the real Debug bridge (<c>--test-jobs</c>, <c>--test-commands</c>) and the real shim, against
/// SolidWorks 2026 instances Smoke starts itself. A case that runs a worker without <c>--sw-pid</c> limits it with the
/// Debug allow list to Smoke's own instances (SPEC/02 §2). Each case has a test instance of its own
/// (<c>smoke-b-…</c>, a fresh data root). The cases that need batch B4 are left waiting when the bridge has no
/// <c>stop-now</c> command, unless asked for by name.
/// </summary>
internal static class PhaseBSmoke
{
    private const string CountQuery = "Read.OpenDocuments().Count";
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The user preference the journal case toggles (SPEC/02 §7.3: "a user toggle with no effect on models or on the
    /// user's work"): "search while typing" of SolidWorks' title-bar search box. It changes nothing in a model, an
    /// export or a drawing, nothing Smoke's SolidWorks does while it is set (seconds), and nothing the user would see
    /// unless they typed into that box in those seconds. Smoke reads the user's value first and sets it back at the end
    /// whatever happened (SPEC/02 §2).
    /// </summary>
    internal const swUserPreferenceToggle_e JournalToggle = swUserPreferenceToggle_e.swSearchWhileTyping;

    /// <summary>The cases, in SPEC/02 §17's order.</summary>
    public static IReadOnlyList<PhaseBCase> Cases { get; } =
    [
        new("closed-and-started", 1, "SolidWorks closed and started", false, ClosedAndStartedAsync),
        new("dialog", 2, "dialog", true, DialogAsync),
        new("loop-with-dialog", 3, "loop with a dialog up", true, LoopWithDialogAsync),
        new("unresponsive", 4, "unresponsive", true, UnresponsiveAsync),
        new("journal", 5, "journal", false, JournalAsync),
        new("recycle", 6, "recycle", false, RecycleAsync),
        new("pin", 9, "pin", false, PinAsync),
        new("two-slots", 11, "two slots", false, TwoSlotsAsync),
    ];

    /// <summary>Runs cases in order, each in its section of the table.</summary>
    /// <param name="cases">The cases.</param>
    /// <param name="named">Whether they were asked for by name (then a case that needs B4 runs anyway).</param>
    /// <param name="checks">The table.</param>
    /// <returns>A task that ends when every SolidWorks Smoke started is closed.</returns>
    public static async Task RunAsync(IReadOnlyList<PhaseBCase> cases, bool named, Checks checks)
    {
        ArgumentNullException.ThrowIfNull(cases);
        ArgumentNullException.ThrowIfNull(checks);
        var b4 = (Has: (bool?)true, Detail: "");
        if (!named && cases.Any(c => c.NeedsB4))
            b4 = await ProbeB4Async().ConfigureAwait(false);
        var rig = new SmokeRig();
        await using (rig.ConfigureAwait(false))
        {
            foreach (var c in cases)
            {
                if (c.NeedsB4 && b4.Has == false)
                {
                    checks.Waiting(c.Section, "waiting for B4: " + b4.Detail);
                    continue;
                }
                if (c.NeedsB4 && b4.Has is null)
                {
                    // Not knowing whether the bridge has B4 is a failure, never a quiet "waiting".
                    checks.Section(c.Section);
                    checks.Fail("the B4 probe (stop-now with an argument) tells whether this case can run", b4.Detail);
                    continue;
                }
                checks.Section(c.Section);
                try
                {
                    await c.RunAsync(rig, checks).ConfigureAwait(false);
                }
#pragma warning disable CA1031 // A smoke run reports what broke and goes on with the next case.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    checks.Fail("case " + c.Name, $"{ex.GetType().Name}: {ex.Message}");
                }
            }
        }
        checks.EndSection();
        foreach (var line in rig.Foreground)
            checks.Note("SolidWorks and the foreground (SPEC/01 §2: started without activation)", line);
    }

    /// <summary>
    /// Whether the built bridge has batch B4, asked of a bridge that may see no SolidWorks (<c>--test-allow-none</c>) by
    /// sending <c>stop-now</c> with an argument, which no bridge runs: B4's answers "stop-now takes no arguments"; one
    /// without B4 answers "unknown command 'stop-now'". Any other answer, or a probe that fails, is not known (null).
    /// </summary>
    /// <returns>Whether it has B4 (null: not known), and what the probe found.</returns>
    internal static async Task<(bool? Has, string Detail)> ProbeB4Async()
    {
        string? answer;
        try
        {
            var bridge = await SmokeBridge.LaunchAsync(Fresh("smoke-b-probe"), ["--test-allow-none", "--test-commands"]).ConfigureAwait(false);
            await using (bridge.ConfigureAwait(false))
                answer = await bridge.CommandAsync("stop-now probe").ConfigureAwait(false);
        }
#pragma warning disable CA1031 // A probe that fails is reported as a failed check of each case that needs B4.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return (null, $"the probe failed: {ex.GetType().Name}: {ex.Message}");
        }
        if (answer == "stop-now takes no arguments")
            return (true, "stop-now is there");
        if (answer is not null && answer.StartsWith("unknown command 'stop-now'", StringComparison.Ordinal))
            return (false, "this bridge has no stop-now Debug command, so not the watchdog, the dialog rows of SPEC/02 §5.1 or deadline suspension");
        return (null, $"stop-now with an argument answered {(answer is null ? "ok" : $"'{answer}'")}, neither B4's \"takes no arguments\" nor \"unknown command\"");
    }

    // ---- 1. SolidWorks closed and started ---------------------------------------------------------------------

    /// <summary>
    /// With no SolidWorks, <c>sw_not_running</c>; Smoke starts its SolidWorks and adds it to the allow list; the worker
    /// attaches without a restart; Smoke closes it: <c>sw_lost</c>/<c>sw_not_running</c>; a second start (allowed in
    /// turn) reattaches.
    /// </summary>
    private static async Task ClosedAndStartedAsync(SmokeRig rig, Checks checks)
    {
        await rig.CloseAllAsync().ConfigureAwait(false);
        var bridge = await SmokeBridge.LaunchAsync(Fresh("smoke-b-closed"), ["--test-allow-none", "--test-commands"]).ConfigureAwait(false);
        await using (bridge.ConfigureAwait(false))
        {
            var shim = await bridge.OpenShimAsync().ConfigureAwait(false);
            await using (shim.ConfigureAwait(false))
            {
                var status = await WaitStatusAsync(shim, s => State(s) == "ready", Minute).ConfigureAwait(false);
                checks.Check("with no SolidWorks it may see, the bridge is ready and says no_solidworks", State(status) == "ready" && Connection(status) == "no_solidworks", Summary(status));
                var (none, _) = await shim.CallAsync("sw_query", new { code = CountQuery }).ConfigureAwait(false);
                checks.Check("a SolidWorks call gets sw_not_running", Code(none) == "sw_not_running", Describe(none));
                var worker = UserWorker(bridge);

                var first = await rig.StartAsync().ConfigureAwait(false);
                var allowed = await bridge.CommandAsync("allow " + Ref(first)).ConfigureAwait(false);
                checks.Check("allow: the worker takes Smoke's new SolidWorks as the one it may see", allowed is null, allowed ?? Ref(first));
                status = await WaitStatusAsync(shim, s => AttachedPid(s) == first.Pid, Minute).ConfigureAwait(false);
                var workerNow = UserWorker(bridge);
                checks.Check("the worker attaches to it without a restart", AttachedPid(status) == first.Pid && workerNow == worker,
                    $"{Summary(status)}; worker PID {worker} before, {workerNow} now");
                var (read, _) = await shim.CallAsync("sw_query", new { code = CountQuery }).ConfigureAwait(false);
                checks.Check("a query reads it", IsOk(read), Describe(read));

                await rig.CloseAsync(first).ConfigureAwait(false);
                var seen = new List<string>();
                var clock = Stopwatch.StartNew();
                JsonObject after;
                do
                {
                    (after, _) = await shim.CallAsync("sw_query", new { code = CountQuery }).ConfigureAwait(false);
                    seen.Add(Code(after) ?? "ok");
                    if (Code(after) is "sw_lost" or "sw_not_running")
                        break;
                    await Task.Delay(500).ConfigureAwait(false);
                }
                while (clock.Elapsed < TimeSpan.FromSeconds(30));
                checks.Check("Smoke closed it: a call gets sw_lost or sw_not_running", Code(after) is "sw_lost" or "sw_not_running", string.Join(", ", seen) + ": " + Describe(after));
                status = await WaitStatusAsync(shim, s => Connection(s) is "lost" or "no_solidworks", TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                checks.Check("sw_status says lost or no_solidworks", Connection(status) is "lost" or "no_solidworks", Summary(status));

                var second = await rig.StartAsync().ConfigureAwait(false);
                allowed = await bridge.CommandAsync("allow " + Ref(second)).ConfigureAwait(false);
                checks.Check("allow: the second SolidWorks Smoke started is allowed in turn", allowed is null, allowed ?? Ref(second));
                status = await WaitStatusAsync(shim, s => AttachedPid(s) == second.Pid, Minute).ConfigureAwait(false);
                workerNow = UserWorker(bridge);
                checks.Check("the worker reattaches to the second start", AttachedPid(status) == second.Pid, $"{Summary(status)}; worker PID {worker} at the start, {workerNow} now");
                (read, _) = await shim.CallAsync("sw_query", new { code = CountQuery }).ConfigureAwait(false);
                checks.Check("a query reads the second SolidWorks", IsOk(read), Describe(read));
            }
            checks.Check("Quit: the bridge exits with 0", await bridge.StopAsync().ConfigureAwait(false) == 0, "");
        }
        // The second instance stays running: the next cases use it.
    }

    // ---- 2. dialog (needs B4) -----------------------------------------------------------------------------------

    /// <summary>
    /// A <c>messageBox</c> test job past its deadline is not killed while the box is up; <c>sw_status</c> shows
    /// <c>modal_dialog</c> with the box's title and text (the task dialog's text through UI Automation); a second
    /// session's query gets <c>sw_modal_dialog</c> at once; Smoke presses OK and the job finishes <c>ok</c>, within the
    /// 30 s grace when its deadline had passed.
    /// </summary>
    private static async Task DialogAsync(SmokeRig rig, Checks checks)
    {
        var sw = await rig.PrimaryAsync().ConfigureAwait(false);
        if (!NoDialog(sw, checks))
            return;
        const int deadline = 5;
        const string text = "SW-Agent Smoke: a test job's call waits behind this box past its deadline; Smoke answers it itself.";
        var bridge = await SmokeBridge.LaunchAsync(Fresh("smoke-b-dialog"), ["--sw-pid", Pid(sw), "--test-jobs"]).ConfigureAwait(false);
        await using (bridge.ConfigureAwait(false))
        {
            var shim = await bridge.OpenShimAsync().ConfigureAwait(false);
            var other = await bridge.OpenShimAsync().ConfigureAwait(false);
            await using (shim.ConfigureAwait(false))
            await using (other.ConfigureAwait(false))
            {
                if (!await ReadyAsync(shim, sw, checks).ConfigureAwait(false))
                    return;
                var worker = UserWorker(bridge);
                var clock = Stopwatch.StartNew();
                var job = shim.StartCallAsync("test_job", new { what = "messageBox", args = new { text }, timeoutSeconds = deadline }, TimeSpan.FromMinutes(3));
                var dialog = await FindDialogAsync(sw, job).ConfigureAwait(false);
                checks.Check("the test job's SendMsgToUser2 box is up", dialog is not null, dialog is null ? new Win32DialogDetector().Describe(sw.Pid) : $"'{dialog.Name}' ({dialog.ClassName})");
                if (dialog is null)
                    return;
                try
                {
                    // Past the deadline, and past the 3 s a due kill waits for heartbeats (SPEC/02 §5.3).
                    var pastDeadline = TimeSpan.FromSeconds(deadline + 5) - clock.Elapsed;
                    if (pastDeadline > TimeSpan.Zero)
                        await Task.Delay(pastDeadline).ConfigureAwait(false);
                    checks.Check($"{clock.Elapsed.TotalSeconds:0} s in, past its {deadline} s deadline, the job is not killed",
                        !job.IsCompleted && UserWorker(bridge) == worker, job.IsCompleted ? "answered: " + Describe(job.Result.Result) : $"worker PID {worker} still runs");

                    var status = await WaitStatusAsync(other, s => Connection(s) == "modal_dialog" && s["dialog"]?["text"] is JsonValue, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                    var title = status["dialog"]?["title"]?.GetValue<string>();
                    var shown = status["dialog"]?["text"]?.GetValue<string>();
                    checks.Check("sw_status: connection modal_dialog with the box's title and text (UI Automation)",
                        Connection(status) == "modal_dialog" && title == dialog.Title && shown is not null && shown.Contains(text, StringComparison.Ordinal),
                        $"{Connection(status)}; title '{title}', text '{shown}'");

                    var asked = Stopwatch.StartNew();
                    var (busy, _) = await other.CallAsync("sw_query", new { code = CountQuery }).ConfigureAwait(false);
                    checks.Check("a second session's query gets sw_modal_dialog at once", Code(busy) == "sw_modal_dialog" && asked.Elapsed < TimeSpan.FromSeconds(3),
                        $"after {asked.Elapsed.TotalSeconds:0.0} s: {Describe(busy)}");

                    var pressedAt = clock.Elapsed;
                    var closed = await SmokeDialogs.PressOkAsync(dialog.Hwnd, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                    checks.Check("Smoke answered its own box (a posted OK)", closed, "");
                    var (done, _) = await job.ConfigureAwait(false);
                    if (done["pending"]?.GetValue<bool>() == true && done["id"]?.GetValue<string>() is { } id)
                        (done, _) = await shim.CallAsync("sw_change", new { id, waitSeconds = 45 }).ConfigureAwait(false);
                    var finished = clock.Elapsed - pressedAt;
                    checks.Check("the job finishes ok, within the 30 s grace after the box was answered", IsOk(done) && finished < TimeSpan.FromSeconds(30),
                        $"{finished.TotalSeconds:0.0} s after OK: {Describe(done)}");
                    checks.Check("its worker was never killed", UserWorker(bridge) == worker, $"worker PID {worker}");
                }
                finally
                {
                    // Smoke raised this box (through its test job): a check that failed early leaves it for no one else.
                    await AnswerIfStillUpAsync(sw, dialog).ConfigureAwait(false);
                }
            }
        }
    }

    // ---- 3. loop with a dialog up (needs B4) --------------------------------------------------------------------

    /// <summary>
    /// Smoke raises a box from its own COM client (owned by the frame, not by the worker's call) and runs
    /// <c>while(true){}</c> as a query: it is killed at its deadline (<c>timeout</c>), recovery holds for the box
    /// (§5.1 row 4: <c>sw_modal_dialog</c>), Smoke presses OK, replay ends <c>done</c>.
    /// </summary>
    private static async Task LoopWithDialogAsync(SmokeRig rig, Checks checks)
    {
        var sw = await rig.PrimaryAsync().ConfigureAwait(false);
        if (!NoDialog(sw, checks))
            return;
        var bridge = await SmokeBridge.LaunchAsync(Fresh("smoke-b-loop"), ["--sw-pid", Pid(sw)]).ConfigureAwait(false);
        await using (bridge.ConfigureAwait(false))
        {
            var shim = await bridge.OpenShimAsync().ConfigureAwait(false);
            var other = await bridge.OpenShimAsync().ConfigureAwait(false);
            await using (shim.ConfigureAwait(false))
            await using (other.ConfigureAwait(false))
            {
                if (!await ReadyAsync(shim, sw, checks).ConfigureAwait(false))
                    return;
                using var boxThread = new StaRunner("SwAgent.Smoke box STA", new ComMessageFilter());
                var box = boxThread.RunAsync(() => SmokeDialogs.Raise(sw.Pid, "SW-Agent Smoke: a box of Smoke's own, holding no call of SW-Agent's; Smoke answers it itself."));
                var dialog = await FindDialogAsync(sw, box).ConfigureAwait(false);
                checks.Check("Smoke's own box is up, owned by the frame", dialog is not null, dialog is null ? new Win32DialogDetector().Describe(sw.Pid) : $"'{dialog.Name}' ({dialog.ClassName})");
                if (dialog is null)
                    return; // the box stays up for whoever looks; SolidWorks is closed at the end of the run
                try
                {
                    var holdsBefore = LogCount(bridge, "worker-*.log", "recovery.dialogHold");
                    var doneBefore = LogCount(bridge, "worker-*.log", "recovery.done");
                    var clock = Stopwatch.StartNew();
                    var (spun, _) = await shim.CallAsync("sw_query", new { code = "while (true) { }", timeoutSeconds = 5 }).ConfigureAwait(false);
                    checks.Check("while(true){} is killed at its 5 s deadline although a dialog is up (timeout)", Code(spun) == "timeout" && clock.Elapsed < TimeSpan.FromSeconds(20),
                        $"after {clock.Elapsed.TotalSeconds:0.0} s: {Describe(spun)}");

                    var status = await WaitStatusAsync(other, s => Connection(s) == "modal_dialog", TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                    checks.Check("recovery holds for the box: connection modal_dialog", Connection(status) == "modal_dialog", Summary(status));
                    var (held, _) = await other.CallAsync("sw_query", new { code = CountQuery }).ConfigureAwait(false);
                    checks.Check("a call while recovery holds gets sw_modal_dialog (SPEC/02 §5.1 row 4)", Code(held) == "sw_modal_dialog", Describe(held));

                    // The worker's own record that recovery held for the box (SPEC/02 §6), whatever the bridge answers.
                    var holdLogged = await UntilAsync(() => LogCount(bridge, "worker-*.log", "recovery.dialogHold") > holdsBefore, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                    var doneBeforeOk = LogCount(bridge, "worker-*.log", "recovery.done") - doneBefore;
                    checks.Check("before OK is pressed, the recovering worker has logged recovery.dialogHold and no recovery.done", holdLogged && doneBeforeOk == 0,
                        $"recovery.dialogHold {(holdLogged ? "logged" : "not logged")}; recovery.done logged {doneBeforeOk} time(s) before OK");

                    var closed = await SmokeDialogs.PressOkAsync(dialog.Hwnd, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                    var answer = await box.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                    checks.Check("Smoke answered its own box (a posted OK)", closed, $"SendMsgToUser2 returned {answer}");
                    status = await WaitStatusAsync(shim, s => State(s) == "ready" && Connection(s) == "attached", TimeSpan.FromMinutes(2)).ConfigureAwait(false);
                    var doneAfterOk = LogCount(bridge, "worker-*.log", "recovery.done") - doneBefore - doneBeforeOk;
                    checks.Check("then replay ends done (recovery.done logged after OK) and the new worker is ready", State(status) == "ready" && Connection(status) == "attached" && doneAfterOk > 0,
                        $"{Summary(status)}; recovery.done logged {doneAfterOk} time(s) after OK");
                    var (read, _) = await shim.CallAsync("sw_query", new { code = CountQuery }).ConfigureAwait(false);
                    checks.Check("the next query runs", IsOk(read), Describe(read));
                }
                finally
                {
                    // A check that failed early must not leave Smoke's own box up: its STA thread waits on it.
                    await AnswerIfStillUpAsync(sw, dialog).ConfigureAwait(false);
                    await box.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                }
            }
        }
    }

    // ---- 4. unresponsive (needs B4) -----------------------------------------------------------------------------

    /// <summary>
    /// A <c>busyCall</c> test job with a deadline well under the rebuild's time: after the kill, <c>sw_status</c> shows
    /// <c>connection: "unresponsive"</c> while recovery waits for the rebuild to end, then <c>ready</c>.
    /// </summary>
    private static async Task UnresponsiveAsync(SmokeRig rig, Checks checks)
    {
        const int deadline = 2;
        var heavy = await rig.HeavyAsync().ConfigureAwait(false);
        var sw = await rig.PrimaryAsync().ConfigureAwait(false);
        checks.Check($"the heavy part's rebuild is well over the {deadline} s deadline", heavy.RebuildSeconds >= 3 * deadline,
            $"{heavy.PerSide} x {heavy.PerSide}: {heavy.RebuildSeconds:0.0} s (tried {string.Join(", ", heavy.Tried.Select(t => $"{t.PerSide}: {t.Seconds:0.0} s"))})");
        try
        {
            var bridge = await SmokeBridge.LaunchAsync(Fresh("smoke-b-busy"), ["--sw-pid", Pid(sw), "--test-jobs"]).ConfigureAwait(false);
            await using (bridge.ConfigureAwait(false))
            {
                var shim = await bridge.OpenShimAsync().ConfigureAwait(false);
                await using (shim.ConfigureAwait(false))
                {
                    if (!await ReadyAsync(shim, sw, checks).ConfigureAwait(false))
                        return;
                    var waitingBefore = LogCount(bridge, "worker-*.log", "recovery.waiting");
                    var doneBefore = LogCount(bridge, "worker-*.log", "recovery.done");
                    var clock = Stopwatch.StartNew();
                    var (killed, _) = await shim.CallAsync("test_job", new { what = "busyCall", args = new { path = heavy.Path }, timeoutSeconds = deadline }).ConfigureAwait(false);
                    var killedAt = clock.Elapsed;
                    checks.Check($"the rebuild is killed at its {deadline} s deadline (timeout)", Code(killed) == "timeout", $"after {killedAt.TotalSeconds:0.0} s: {Describe(killed)}");

                    // SPEC/02 §16: asserted while recovery waits for the rebuild to end (§5.1 row 5), not in the moments
                    // after the kill (row 11 reads unresponsive too): a poll in waiting_for_solidworks, with the new worker's
                    // recovery.waiting logged and no recovery.done yet (the logs are read after the poll, so the poll was
                    // inside the wait).
                    var states = new List<string>();
                    var sawUnresponsive = false;
                    var inWait = new List<string>();
                    JsonObject status;
                    do
                    {
                        (status, _) = await shim.CallAsync("sw_status").ConfigureAwait(false);
                        var now = $"{State(status)}/{Connection(status)}";
                        if (states.Count == 0 || states[^1] != now)
                            states.Add(now);
                        if (State(status) == "waiting_for_solidworks" && Connection(status) == "unresponsive")
                        {
                            var waiting = LogCount(bridge, "worker-*.log", "recovery.waiting") > waitingBefore;
                            var done = LogCount(bridge, "worker-*.log", "recovery.done") > doneBefore;
                            sawUnresponsive |= waiting && !done;
                            inWait.Add($"{clock.Elapsed.TotalSeconds:0.0} s: recovery.waiting {(waiting ? "logged" : "not logged")}, recovery.done {(done ? "logged" : "not yet")}");
                        }
                        if (State(status) == "ready" && Connection(status) == "attached")
                            break;
                        await Task.Delay(200).ConfigureAwait(false);
                    }
                    while (clock.Elapsed < TimeSpan.FromMinutes(3));
                    checks.Check("after the kill, while recovery waits for the rebuild (waiting_for_solidworks; recovery.waiting logged, no recovery.done yet), sw_status says unresponsive",
                        sawUnresponsive, $"{string.Join(" → ", states)}; polls in the wait: {(inWait.Count == 0 ? "none" : $"{inWait.Count}, first {inWait[0]}, last {inWait[^1]}")}");
                    checks.Check("then ready", State(status) == "ready" && Connection(status) == "attached", $"{Summary(status)} after {clock.Elapsed.TotalSeconds:0.0} s");
                    var (read, _) = await shim.CallAsync("sw_query", new { code = CountQuery }).ConfigureAwait(false);
                    checks.Check("the next query runs", IsOk(read), Describe(read));
                }
            }
        }
        finally
        {
            await SmokeRig.CloseDocumentAsync(sw, heavy.Path).ConfigureAwait(false);
        }
    }

    // ---- 5. journal ---------------------------------------------------------------------------------------------

    /// <summary>
    /// A kill inside each test job of SPEC/02 §7.3 (<c>setPreference</c>, <c>setGraphics</c> for each target,
    /// <c>setCommandInProgress</c>) leaves the value restored after replay: the job's change is seen in place, the job
    /// is killed at its deadline, the recovering worker replays (its log says so) and reads the value back, and
    /// Smoke reads it back too.
    /// </summary>
    private static async Task JournalAsync(SmokeRig rig, Checks checks)
    {
        var sw = await rig.PrimaryAsync().ConfigureAwait(false);
        var fixtures = rig.Fixtures!;
        var instance = Fresh("smoke-b-journal");
        var journal = new JournalStore(DataRoot.ForCurrentUser(instance).JournalPath(SlotId.User));
        var preference = (int)JournalToggle;
        var original = await sw.RunAsync(app => app.GetUserPreferenceToggle(preference)).ConfigureAwait(false);
        checks.Note($"the user's {JournalToggle} ({preference})", $"{original}, read before the run; set back at the end whatever happens");
        await SmokeRig.OpenAsync(sw, fixtures.Part, swDocumentTypes_e.swDocPART).ConfigureAwait(false);
        try
        {
            var bridge = await SmokeBridge.LaunchAsync(instance, ["--sw-pid", Pid(sw), "--test-jobs"]).ConfigureAwait(false);
            await using (bridge.ConfigureAwait(false))
            {
                var shim = await bridge.OpenShimAsync().ConfigureAwait(false);
                await using (shim.ConfigureAwait(false))
                {
                    if (!await ReadyAsync(shim, sw, checks).ConfigureAwait(false))
                        return;

                    async Task KillInside(string label, string what, object args, Func<ISldWorks, string> read, string changed, string replayEvent)
                    {
                        var before = await sw.RunAsync(read).ConfigureAwait(false);
                        var worker = UserWorker(bridge);
                        var replays = LogCount(bridge, "worker-*.log", replayEvent);
                        var call = shim.StartCallAsync("test_job", new { what, args, timeoutSeconds = 4 }, TimeSpan.FromMinutes(2));
                        var during = before;
                        var clock = Stopwatch.StartNew();
                        while (during != changed && !call.IsCompleted && clock.Elapsed < TimeSpan.FromSeconds(15))
                        {
                            await Task.Delay(100).ConfigureAwait(false);
                            during = await sw.RunAsync(read).ConfigureAwait(false);
                        }
                        checks.Check($"{label}: the test job's change is in place ({before} → {changed}) when the kill comes", during == changed, $"read {during}");
                        var (result, _) = await call.ConfigureAwait(false);
                        checks.Check($"{label}: the job is killed at its 4 s deadline (timeout)", Code(result) == "timeout", Describe(result));
                        var status = await WaitStatusAsync(shim, s => State(s) == "ready" && Connection(s) == "attached" && UserWorker(bridge) is { } now && now != worker, TimeSpan.FromMinutes(2)).ConfigureAwait(false);
                        var after = await sw.RunAsync(read).ConfigureAwait(false);
                        var left = journal.Load()?.EntriesFor(sw.Pid, sw.Started) ?? [];
                        var replayed = LogCount(bridge, "worker-*.log", replayEvent) > replays;
                        checks.Check($"{label}: after replay by the next worker it reads {before} again, the journal is empty, {replayEvent} logged",
                            State(status) == "ready" && after == before && left.Count == 0 && replayed,
                            $"{Summary(status)}; read {after}; {left.Count} journal entries; {replayEvent} {(replayed ? "logged" : "not logged")}");
                    }

                    await KillInside("setPreference", "setPreference", new { kind = "toggle", id = preference, value = !original, holdMs = 120_000 },
                        app => app.GetUserPreferenceToggle(preference).ToString(), (!original).ToString(), "replay.preference").ConfigureAwait(false);
                    foreach (var (kind, target) in new[] { ("view", GraphicsTarget.View), ("featureTree", GraphicsTarget.FeatureTree), ("featureTreeWindow", GraphicsTarget.FeatureTreeWindow) })
                    {
                        string Read(ISldWorks app) => string.Join(",", new SldWorksSettings(app).GetGraphics(fixtures.Part, target) ?? []);
                        var now = await sw.RunAsync(Read).ConfigureAwait(false);
                        var off = string.Join(",", now.Split(',').Select(_ => bool.FalseString));
                        await KillInside($"setGraphics {kind}", "setGraphics", new { path = fixtures.Part, kind, holdMs = 120_000 }, Read, off, "replay.graphics").ConfigureAwait(false);
                    }
                    await KillInside("setCommandInProgress", "setCommandInProgress", new { holdMs = 120_000 },
                        app => app.CommandInProgress.ToString(), bool.TrueString, "replay.commandInProgress").ConfigureAwait(false);
                }
            }
        }
        finally
        {
            // SPEC/02 §2: the user's preference is set back whatever happened, and a failure to is loud, also when Smoke's
            // SolidWorks died or stopped answering (the journal is kept then: its entry is the record of the old value).
            bool? now = null;
            string? failed = null;
            try
            {
                now = await sw.RunAsync(app =>
                {
                    if (app.GetUserPreferenceToggle(preference) != original)
                        app.SetUserPreferenceToggle(preference, original);
                    return app.GetUserPreferenceToggle(preference);
                }).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // Any failure to set it back is reported loudly below.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                failed = $"{ex.GetType().Name}: {ex.Message}";
            }
            checks.Check($"the user's {JournalToggle} is {original} again at the end", now == original, now?.ToString() ?? "setting it back failed: " + failed);
            if (now != original)
            {
                Console.Error.WriteLine($"SMOKE COULD NOT SET BACK YOUR SOLIDWORKS PREFERENCE {JournalToggle} ({preference}): it was {original}; "
                    + (now is { } value ? $"it is {value}" : $"setting it back failed ({failed})")
                    + $". Set it back in Tools > Options. The journal is kept in {DataRoot.ForCurrentUser(instance).JournalDir}.");
            }
            if (failed is null)
                await SmokeRig.CloseDocumentAsync(sw, fixtures.Part).ConfigureAwait(false);
            if (now == original)
                DeleteJournal(instance); // a preference entry left there could replay a stale value later
        }
    }

    // ---- 6. recycle ---------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>restart-worker</c> recycles; the new worker's creation time is later than the old one's exit time (Smoke holds
    /// both process handles), with a 50 ms sampling of the bridge's child processes as a second check; queries sent
    /// during the recycle either complete or get <c>sw_busy</c> "the SolidWorks worker is restarting", and queries sent
    /// after <c>ready</c> succeed.
    /// </summary>
    private static async Task RecycleAsync(SmokeRig rig, Checks checks)
    {
        var sw = await rig.PrimaryAsync().ConfigureAwait(false);
        var bridge = await SmokeBridge.LaunchAsync(Fresh("smoke-b-recycle"), ["--sw-pid", Pid(sw), "--test-commands"]).ConfigureAwait(false);
        await using (bridge.ConfigureAwait(false))
        {
            var shim = await bridge.OpenShimAsync().ConfigureAwait(false);
            await using (shim.ConfigureAwait(false))
            {
                if (!await ReadyAsync(shim, sw, checks).ConfigureAwait(false))
                    return;
                var oldPid = UserWorker(bridge) ?? throw new InvalidOperationException("The bridge runs no worker.");
                using var old = Process.GetProcessById(oldPid);
                _ = old.Handle; // held, so its exit time stays readable

                using var stop = new CancellationTokenSource();
                var most = 0;
                var seen = new HashSet<int>();
                var samples = 0;
                var sampler = Task.Run(async () =>
                {
                    while (!stop.IsCancellationRequested)
                    {
                        var now = ProcessTree.Children(bridge.Pid, "SwAgent.Host.exe");
                        most = Math.Max(most, now.Count);
                        seen.UnionWith(now);
                        samples++;
                        try
                        {
                            await Task.Delay(50, stop.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                    }
                });

                var clock = Stopwatch.StartNew();
                var command = bridge.CommandAsync("restart-worker");
                var during = new List<Task<(JsonObject Result, bool IsError)>>();
                for (var i = 0; i < 4 && !command.IsCompleted; i++)
                {
                    during.Add(shim.StartCallAsync("sw_query", new { code = CountQuery }, TimeSpan.FromMinutes(2)));
                    await Task.Delay(400).ConfigureAwait(false);
                }
                var why = await command.ConfigureAwait(false);
                var recycled = clock.Elapsed;
                checks.Check("restart-worker recycles the worker (answered once the new one is ready)", why is null, why ?? $"after {recycled.TotalSeconds:0.0} s");
                var answers = await Task.WhenAll(during).ConfigureAwait(false);
                checks.Check("queries sent during the recycle complete or get sw_busy \"the SolidWorks worker is restarting\"",
                    answers.Length > 0 && answers.All(a => IsOk(a.Result) || (Code(a.Result) == "sw_busy" && a.Result["error"]?["what"]?.GetValue<string>() == "the SolidWorks worker is restarting")),
                    string.Join("; ", answers.Select(a => IsOk(a.Result) ? "ok" : Describe(a.Result))));

                var newPid = UserWorker(bridge) ?? throw new InvalidOperationException("The bridge runs no worker after the recycle.");
                using var fresh = Process.GetProcessById(newPid);
                var exited = old.HasExited;
                var oldExit = exited ? old.ExitTime : default;
                var newStart = fresh.StartTime;
                checks.Check("the new worker was created after the old one exited (GetProcessTimes, both handles held)", newPid != oldPid && exited && newStart > oldExit,
                    $"old PID {oldPid} exited {(exited ? oldExit.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) : "not yet")}, new PID {newPid} created {newStart:HH:mm:ss.fff}");
                await Task.Delay(500).ConfigureAwait(false);
                await stop.CancelAsync().ConfigureAwait(false);
                await sampler.ConfigureAwait(false);
                checks.Check("50 ms sampling of the bridge's child processes never saw two workers", most == 1,
                    $"{samples} samples, at most {most} at once; workers seen {string.Join(", ", seen)}");
                for (var i = 0; i < 2; i++)
                {
                    var (after, _) = await shim.CallAsync("sw_query", new { code = CountQuery }).ConfigureAwait(false);
                    checks.Check($"a query sent after ready succeeds ({i + 1})", IsOk(after), Describe(after));
                }
            }
        }
    }

    // ---- 9. pin -------------------------------------------------------------------------------------------------

    /// <summary>
    /// Two SolidWorks started by Smoke (both allowed), the one with an active document ranked first; pinning the other
    /// through the tray's code path switches the worker to it between jobs; closing it clears the pin and the worker
    /// ranks again.
    /// </summary>
    private static async Task PinAsync(SmokeRig rig, Checks checks)
    {
        var first = await rig.PrimaryAsync().ConfigureAwait(false);
        var second = await rig.SecondaryAsync().ConfigureAwait(false);
        var fixtures = rig.Fixtures!;
        var firstDocs = await first.RunAsync(app => OwnSolidWorks.Documents(app).Count).ConfigureAwait(false);
        checks.Check("Smoke's first SolidWorks has no document open", firstDocs == 0, $"{firstDocs} open");
        await SmokeRig.OpenAsync(second, fixtures.Part, swDocumentTypes_e.swDocPART).ConfigureAwait(false);
        try
        {
            var bridge = await SmokeBridge.LaunchAsync(Fresh("smoke-b-pin"), ["--test-allow", Ref(first), "--test-allow", Ref(second), "--test-commands"]).ConfigureAwait(false);
            await using (bridge.ConfigureAwait(false))
            {
                var shim = await bridge.OpenShimAsync().ConfigureAwait(false);
                await using (shim.ConfigureAwait(false))
                {
                    var status = await WaitStatusAsync(shim, s => State(s) == "ready" && Connection(s) == "attached", Minute).ConfigureAwait(false);
                    checks.Check("ranking: the SolidWorks with an active document (Smoke's second) is attached", AttachedPid(status) == second.Pid && status["pinned"]?.GetValue<bool>() == false,
                        $"{Summary(status)}; first PID {first.Pid}, second PID {second.Pid}");

                    // A job running on the second while the pin comes: it finishes there, then the worker switches. Sized
                    // from two timed queries to run about 10 s, so the pin surely arrives mid-job.
                    var calls = await CallsForAsync(shim, TimeSpan.FromSeconds(10), PinJobTimeout).ConfigureAwait(false);
                    var job = shim.CallToEndAsync("sw_query", new { code = SumQuery(calls), timeoutSeconds = (int)PinJobTimeout.TotalSeconds }, TimeSpan.FromMinutes(3));
                    var during = await WaitStatusAsync(shim, s => s["running"]?["tool"]?.GetValue<string>() == "sw_query" || job.IsCompleted, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                    var running = !job.IsCompleted && during["running"] is JsonObject;
                    checks.Check($"the {calls}-call job is running (sw_status shows it) when the pin is sent", running,
                        job.IsCompleted ? "it had already finished" : Summary(during));
                    var pinned = await bridge.CommandAsync("pin " + Ref(first)).ConfigureAwait(false);
                    var stillRunning = !job.IsCompleted;
                    checks.Check("pin (the tray's code path): answered once the worker is attached to the pinned SolidWorks", pinned is null, pinned ?? "");
                    var (summed, _) = await job.ConfigureAwait(false);
                    checks.Check("the job running when the pin came finished on the SolidWorks it started on (between jobs)",
                        IsOk(summed) && summed["value"]?.GetValue<int>() == calls,
                        $"{(stillRunning ? "still running" : "done")} when the pin was answered; {Describe(summed)}");
                    (status, _) = await shim.CallAsync("sw_status").ConfigureAwait(false);
                    checks.Check("sw_status: pinned, attached to the first SolidWorks", AttachedPid(status) == first.Pid && status["pinned"]?.GetValue<bool>() == true, Summary(status));
                    // Right after the switch, and again once the worker's next status has come: never the second's document.
                    var noneShown = status["openDocuments"] is null || status["openDocuments"]!.GetValue<int>() == 0;
                    await Task.Delay(TimeSpan.FromSeconds(6)).ConfigureAwait(false); // past the worker's 5 s status tick
                    var (later, _) = await shim.CallAsync("sw_status").ConfigureAwait(false);
                    checks.Check("sw_status shows the pinned SolidWorks's documents (none), not the one before's, right after the switch and after its next status",
                        noneShown && later["openDocuments"]?.GetValue<int>() == 0 && later["activeDocument"] is null, $"{Summary(status)} then {Summary(later)}");
                    var (none, _) = await shim.CallAsync("sw_query", new { code = CountQuery }).ConfigureAwait(false);
                    checks.Check("the next query reads the pinned SolidWorks (no document open)", IsOk(none) && none["value"]?.GetValue<int>() == 0, Describe(none));
                    var settings = File.Exists(bridge.DataRoot.SettingsJsonPath) ? File.ReadAllText(bridge.DataRoot.SettingsJsonPath) : "";
                    checks.Check("settings.json keeps the pin", settings.Contains(first.Pid.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal), settings.ReplaceLineEndings(" "));

                    await rig.CloseAsync(first).ConfigureAwait(false);
                    status = await WaitStatusAsync(shim, s => s["pinned"]?.GetValue<bool>() == false && AttachedPid(s) == second.Pid, Minute).ConfigureAwait(false);
                    checks.Check("closing the pinned SolidWorks clears the pin and the worker ranks again (the second)", status["pinned"]?.GetValue<bool>() == false && AttachedPid(status) == second.Pid, Summary(status));
                    var (one, _) = await shim.CallAsync("sw_query", new { code = CountQuery }).ConfigureAwait(false);
                    checks.Check("the next query reads the second SolidWorks (its document open)", IsOk(one) && one["value"]?.GetValue<int>() == 1, Describe(one));
                }
            }
        }
        finally
        {
            if (!second.HasExited)
                await SmokeRig.CloseDocumentAsync(second, fixtures.Part).ConfigureAwait(false);
        }
    }

    // ---- 11. two slots ------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>--test-slots 1</c> with <c>--sw-pid &lt;first&gt;</c> and <c>--test-slot-sw-pid test-1=&lt;second&gt;</c>, the two
    /// SolidWorks started by Smoke: a hung query in <c>test-1</c> does not delay <c>user</c>'s queries, and its kill
    /// leaves <c>user</c> <c>ready</c>.
    /// </summary>
    private static async Task TwoSlotsAsync(SmokeRig rig, Checks checks)
    {
        var first = await rig.PrimaryAsync().ConfigureAwait(false);
        var second = await rig.SecondaryAsync().ConfigureAwait(false);
        var bridge = await SmokeBridge.LaunchAsync(Fresh("smoke-b-slots"), ["--sw-pid", Pid(first), "--test-slots", "1", "--test-slot-sw-pid", "test-1=" + Pid(second)]).ConfigureAwait(false);
        await using (bridge.ConfigureAwait(false))
        {
            var shim = await bridge.OpenShimAsync().ConfigureAwait(false);
            var other = await bridge.OpenShimAsync().ConfigureAwait(false);
            await using (shim.ConfigureAwait(false))
            await using (other.ConfigureAwait(false))
            {
                if (!await ReadyAsync(shim, first, checks).ConfigureAwait(false))
                    return;
                var (test, _) = await WaitQueryAsync(other, "test-1", Minute).ConfigureAwait(false);
                checks.Check("the test-1 slot's worker runs a query too", IsOk(test), Describe(test));
                var workers = bridge.WorkerSlots();
                var userWorker = workers.FirstOrDefault(w => w.Slot == "user").Pid;
                checks.Check("one worker per slot", workers.Count == 2 && workers.Any(w => w.Slot == "test-1"), string.Join(", ", workers.Select(w => $"{w.Slot}: PID {w.Pid}")));

                var clock = Stopwatch.StartNew();
                var hung = shim.StartCallAsync("sw_query", new { code = "while (true) { }", timeoutSeconds = 10, slot = "test-1" }, TimeSpan.FromMinutes(2));
                await Task.Delay(1000).ConfigureAwait(false);
                var times = new List<double>();
                var allOk = true;
                for (var i = 0; i < 5; i++)
                {
                    var one = Stopwatch.StartNew();
                    var (read, _) = await other.CallAsync("sw_query", new { code = CountQuery }).ConfigureAwait(false);
                    times.Add(one.Elapsed.TotalSeconds);
                    allOk &= IsOk(read);
                }
                var stillHung = !hung.IsCompleted;
                checks.Check("while test-1's query hangs, user's queries answer at once", allOk && stillHung && times.Max() < 3,
                    $"{(stillHung ? "test-1 still hung" : "test-1 already answered")}; user queries took {string.Join(", ", times.Select(t => t.ToString("0.00", CultureInfo.InvariantCulture)))} s");
                var (killed, _) = await hung.ConfigureAwait(false);
                checks.Check("test-1's hung query is killed at its 10 s deadline (timeout)", Code(killed) == "timeout", $"after {clock.Elapsed.TotalSeconds:0.0} s: {Describe(killed)}");
                var (status, _) = await other.CallAsync("sw_status").ConfigureAwait(false);
                var userNow = bridge.WorkerSlots().FirstOrDefault(w => w.Slot == "user").Pid;
                checks.Check("the kill leaves user ready, its worker untouched", State(status) == "ready" && Connection(status) == "attached" && userNow == userWorker,
                    $"{Summary(status)}; user worker PID {userWorker} before, {userNow} now");
                var (after, _) = await other.CallAsync("sw_query", new { code = CountQuery }).ConfigureAwait(false);
                checks.Check("user's next query runs", IsOk(after), Describe(after));
                (test, _) = await WaitQueryAsync(shim, "test-1", TimeSpan.FromMinutes(2)).ConfigureAwait(false);
                checks.Check("test-1 recovers and runs a query again", IsOk(test), Describe(test));
            }
        }
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    /// <summary>
    /// A test instance with a fresh data root. A journal left there with entries (a run that died) is never deleted:
    /// a preference entry is the only record of the user's value, so the case stops and says where it is. That holds
    /// for every file in the journal folder (a slot's journal, or one a worker set aside under another name) and for
    /// the Phase A journal (<c>journal.json</c>): one that cannot be read as an empty journal is kept as well.
    /// </summary>
    /// <param name="instance">The instance name.</param>
    /// <returns>The name.</returns>
    internal static string Fresh(string instance)
    {
        var root = DataRoot.ForCurrentUser(instance);
        var journals = Directory.Exists(root.JournalDir) ? Directory.GetFiles(root.JournalDir) : [];
        foreach (var path in (string[])[.. journals, root.LegacyJournalPath])
        {
            if (!File.Exists(path))
                continue;
            string? why;
            try
            {
                why = new JournalStore(path).Load() is { } left && left.Instances.Any(i => i.Entries.Count > 0) ? "has journal entries from an earlier run that did not end" : null;
            }
#pragma warning disable CA1031 // A journal that cannot be read may still hold the only record of a setting: it is kept.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                why = $"cannot be read as a journal ({ex.GetType().Name}: {ex.Message}), so it may hold entries";
            }
            if (why is not null)
                throw new InvalidOperationException($"{path} {why}; Smoke leaves it for you to look at (a preference entry is the only record of a SolidWorks setting's old value). Delete {root.Root} once it is dealt with.");
        }
        if (Directory.Exists(root.Root))
            Directory.Delete(root.Root, recursive: true);
        return instance;
    }

    private static void DeleteJournal(string instance)
    {
        var dir = DataRoot.ForCurrentUser(instance).JournalDir;
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }

    private static string Ref(OwnSolidWorks sw) => Endpoints.FormatInstance(sw.Pid, sw.Started);

    private static string Pid(OwnSolidWorks sw) => sw.Pid.ToString(CultureInfo.InvariantCulture);

    private static int? UserWorker(SmokeBridge bridge) => bridge.WorkerSlots().Where(w => w.Slot == "user").Select(w => (int?)w.Pid).FirstOrDefault();

    private static string? State(JsonObject status) => status["state"]?.GetValue<string>();

    private static string? Connection(JsonObject status) => status["connection"]?.GetValue<string>();

    private static int? AttachedPid(JsonObject status) => Connection(status) == "attached" ? status["solidWorks"]?["pid"]?.GetValue<int>() : null;

    private static string Summary(JsonObject result) => result["summary"]?.GetValue<string>() ?? result.ToJsonString();

    private static string? Code(JsonObject result) => result["error"]?["code"]?.GetValue<string>();

    private static bool IsOk(JsonObject result) => result["ok"]?.GetValue<bool>() == true && result["pending"] is null;

    private static string Describe(JsonObject result)
    {
        var text = IsOk(result) ? $"ok: {result["value"]?.ToJsonString() ?? Summary(result)}" : Summary(result);
        return text.Length <= 300 ? text : text[..300] + "…";
    }

    private static int LogCount(SmokeBridge bridge, string pattern, string eventName)
    {
        var logs = bridge.Logs(pattern);
        var count = 0;
        for (var at = logs.IndexOf(" " + eventName + " ", StringComparison.Ordinal); at >= 0; at = logs.IndexOf(" " + eventName + " ", at + 1, StringComparison.Ordinal))
            count++;
        return count;
    }

    // A query that reads the open documents' count the given number of times and sums it.
    private static string SumQuery(int calls) => string.Create(CultureInfo.InvariantCulture, $"Enumerable.Range(0, {calls}).Sum(i => Read.OpenDocuments().Count)");

    // The pin case's job: its deadline (the job is sized to run well within it).
    private static readonly TimeSpan PinJobTimeout = TimeSpan.FromSeconds(120);

    // How many calls make SumQuery run for about the given time: from a 20-call and a 100-call query timed after a
    // warm-up query (the first query of a fresh worker carries the compiler's one-off start-up, which would make the
    // 20-call one slow and the per-call estimate far too small), their difference leaving each query's own overhead out
    // (each call is a round trip to SolidWorks, about 15 ms). The estimate per call is at least 2 ms, and the count is
    // capped so that even at the 100-call query's whole time per call (overhead included) the job stays within half of
    // its timeout; at least 100.
    private static async Task<int> CallsForAsync(SmokeShim shim, TimeSpan target, TimeSpan jobTimeout)
    {
        async Task<TimeSpan> Time(int calls)
        {
            var clock = Stopwatch.StartNew();
            var (result, _) = await shim.CallToEndAsync("sw_query", new { code = SumQuery(calls), timeoutSeconds = 120 }, TimeSpan.FromMinutes(3)).ConfigureAwait(false);
            if (!IsOk(result))
                throw new InvalidOperationException($"The {calls}-call query failed: {Describe(result)}");
            return clock.Elapsed;
        }
        await Time(1).ConfigureAwait(false); // warm-up
        var small = await Time(20).ConfigureAwait(false);
        var large = await Time(100).ConfigureAwait(false);
        return CallsFor(target, jobTimeout, small, large);
    }

    // CallsForAsync's arithmetic, from the 20-call and 100-call queries' times.
    internal static int CallsFor(TimeSpan target, TimeSpan jobTimeout, TimeSpan small, TimeSpan large)
    {
        const double MinPerCall = 0.002;
        var perCall = Math.Max((large - small).TotalSeconds / 80, MinPerCall);
        var worstPerCall = Math.Max(large.TotalSeconds / 100, MinPerCall);
        var cap = jobTimeout.TotalSeconds / 2 / worstPerCall;
        return (int)Math.Max(100, Math.Min(target.TotalSeconds / perCall, cap));
    }

    // Waits until the condition holds or the time is up, looking every 200 ms; returns whether it held.
    private static async Task<bool> UntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > timeout)
                return false;
            await Task.Delay(200).ConfigureAwait(false);
        }
        return true;
    }

    // Polls sw_status every 200 ms until the condition holds or the time is up; returns the last status.
    private static async Task<JsonObject> WaitStatusAsync(SmokeShim shim, Func<JsonObject, bool> until, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var (status, _) = await shim.CallAsync("sw_status").ConfigureAwait(false);
            if (until(status) || clock.Elapsed > timeout)
                return status;
            await Task.Delay(200).ConfigureAwait(false);
        }
    }

    // A query in a test slot, tried until it answers ok or the time is up (the slot's worker may still be starting).
    private static async Task<(JsonObject Result, bool IsError)> WaitQueryAsync(SmokeShim shim, string slot, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var answer = await shim.CallAsync("sw_query", new { code = CountQuery, slot }).ConfigureAwait(false);
            if (IsOk(answer.Result) || clock.Elapsed > timeout)
                return answer;
            await Task.Delay(500).ConfigureAwait(false);
        }
    }

    private static async Task<bool> ReadyAsync(SmokeShim shim, OwnSolidWorks sw, Checks checks)
    {
        var status = await WaitStatusAsync(shim, s => State(s) == "ready" && AttachedPid(s) == sw.Pid, Minute).ConfigureAwait(false);
        var ready = State(status) == "ready" && AttachedPid(status) == sw.Pid;
        checks.Check("through the shim: the bridge is ready, attached to Smoke's own SolidWorks", ready, Summary(status));
        return ready;
    }

    private static bool NoDialog(OwnSolidWorks sw, Checks checks)
    {
        if (new Win32DialogDetector().FindModal(sw.Pid) is not { } up)
            return true;
        checks.Fail("no dialog is up in Smoke's SolidWorks before the case", $"'{up.Name}' is up; Smoke answers only a box it raised itself");
        return false;
    }

    // Presses OK on a box Smoke raised, only while that very window is still the dialog of that SolidWorks (never a
    // handle that may since name another window).
    private static async Task AnswerIfStillUpAsync(OwnSolidWorks sw, SolidWorksDialog dialog)
    {
        if (new Win32DialogDetector().FindModal(sw.Pid) is { } still && still.Hwnd == dialog.Hwnd)
            await SmokeDialogs.PressOkAsync(dialog.Hwnd, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
    }

    // The box a call raised in Smoke's SolidWorks, waited for up to 30 s (or until the call ended).
    private static async Task<SolidWorksDialog?> FindDialogAsync(OwnSolidWorks sw, Task call)
    {
        var dialogs = new Win32DialogDetector();
        for (var waited = TimeSpan.Zero; !call.IsCompleted && waited < TimeSpan.FromSeconds(30); waited += TimeSpan.FromMilliseconds(100))
        {
            if (dialogs.FindModal(sw.Pid) is { } found)
                return found;
            await Task.Delay(100).ConfigureAwait(false);
        }
        return dialogs.FindModal(sw.Pid);
    }
}
