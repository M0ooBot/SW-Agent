using System.Runtime.InteropServices;
using System.Text.Json;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Journal;
using SwAgent.Core.Paths;

namespace SwAgent.Smoke;

/// <summary>
/// <c>SwAgent.Smoke query</c>: <c>sw_query</c> against a SolidWorks Smoke starts itself (SPEC/01
/// §13, §14 item 3), through the real worker with Smoke standing in for the bridge: DESIGN.md
/// §11.1's example over an open assembly, a query reading a closed part (no hidden document left),
/// paths for a WSL caller, constructs refused by name, <c>sw_cancel</c> on a running query,
/// <c>while(true){}</c> ended at its deadline by the kill and the next query run by a recovering
/// worker, and a query passing a WSL path to Kit refused. Never run without the user's consent: it
/// shows SolidWorks windows.
/// </summary>
internal static class QuerySmoke
{
    /// <summary>The D§11.1 example, verbatim.</summary>
    internal const string DesignExample = """
        Read.OpenDocuments()
            .Where(d => d.Type == DocType.Assembly)
            .Select(d => new { d.Path, Missing = Read.References(d.Path).Where(r => !r.Exists).Select(r => r.Path) })
            .Where(x => x.Missing.Any())
        """;

    private static readonly string[] NotYetChecked =
    [
        "a second session while a query hangs against SolidWorks (SwAgent.EndToEnd.Tests' DeadlineKillTests checks it without SolidWorks)",
        "the D§11.1 example finding a missing reference: the fixtures have none (making one would mean deleting a SolidWorks file outside the API)",
    ];

    /// <summary>Runs the command.</summary>
    public static Task<int> RunAsync(SmokeOptions options) => WorkerSmoke.RunAsync(options, RunChecksAsync, NotYetChecked);

    internal static async Task RunChecksAsync(OwnSolidWorks sw, SmokeFixtureSet fixtures, string workerExe, Checks checks)
    {
        var journal = new JournalStore(DataRoot.ForCurrentUser(WorkerSmoke.Instance).JournalPath(SlotId.User));
        var baseline = await sw.RunAsync(SessionSnapshot.Of).ConfigureAwait(false);
        WorkerSmoke.Say($"baseline: {baseline}");

        WorkerDriver? worker = await WorkerDriver.StartAsync(workerExe, sw.Pid, WorkerSmoke.Instance).ConfigureAwait(false);
        try
        {
            var ready = await worker.ReadyAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(false);
            checks.Check("ready: attached to Smoke's own SolidWorks", ready.State == ConnectionState.Attached && worker.LastState?.SwPid == sw.Pid, $"state {ready.State}, pid {worker.LastState?.SwPid}");

            async Task<JsonElement?> Query(string name, string code, CallerInfo? caller = null, ErrorCode? expectError = null, string? errorNames = null)
            {
                var (result, phases) = await worker!.RunQueryAsync(code, caller ?? CallerInfo.Windows, WorkerSmoke.JobTimeout).ConfigureAwait(false);
                if (expectError is { } code2)
                {
                    var named = errorNames is null || (result.Error?.Message.Contains(errorNames, StringComparison.Ordinal) ?? false);
                    checks.Check(name, !result.Ok && result.Error!.Code == code2 && named, result.Ok ? "succeeded" : $"{result.Error!.Code.ToWire()}: {FirstLines(result.Error.Message)}");
                    return null;
                }
                var detail = result.Ok
                    ? $"{Cut(result.Value!.Value.GetRawText())} (phases {string.Join(",", phases)}; compile {result.Timing.CompileMs} ms, run {result.Timing.RunMs} ms, serialise {result.Timing.SerialiseMs} ms)"
                    : $"{result.Error!.Code.ToWire()}: {FirstLines(result.Error.Message)}";
                checks.Check(name, result.Ok, detail);
                return result.Ok ? result.Value : null;
            }

            async Task SessionUnchanged(string after)
            {
                var now = await sw.RunAsync(SessionSnapshot.Of).ConfigureAwait(false);
                checks.Check($"{after}: no hidden document left, DocumentVisible and the active document as before", now.SameAs(baseline), $"before {baseline}; after {now}");
                var entries = journal.Load()?.EntriesFor(sw.Pid, sw.Started) ?? [];
                checks.Check($"{after}: journal empty", entries.Count == 0, $"{entries.Count} entries");
            }

            await Query("a query that calls no Kit", "return 1 + 1;").ConfigureAwait(false);

            var types = await Query("a query reads the closed part's tree (hidden open)", $"Read.FeatureTree(@\"{fixtures.Part}\").Select(f => f.Type)").ConfigureAwait(false);
            if (types is { } t)
            {
                var list = t.EnumerateArray().Select(e => e.GetString()).ToList();
                checks.Check("the query sees the two extrusions and the cut, by type", SmokeFixtures.HasPartFeatureTypes(list), string.Join(", ", list));
            }
            await SessionUnchanged("after the query on the closed part").ConfigureAwait(false);

            // DESIGN.md §11.1's example needs an open assembly: Smoke opens the fixture assembly visibly.
            var opened = await sw.RunAsync(app =>
            {
                int errors = 0, warnings = 0;
                var doc = app.OpenDoc6(fixtures.Assembly, 2, 0, string.Empty, ref errors, ref warnings);
                var ok = doc is not null;
                if (doc is not null)
                    Marshal.ReleaseComObject(doc);
                return ok;
            }).ConfigureAwait(false);
            checks.Check("Smoke opened the assembly visibly", opened, fixtures.Assembly);
            baseline = await sw.RunAsync(SessionSnapshot.Of).ConfigureAwait(false);

            var example = await Query("DESIGN.md §11.1's example runs", DesignExample).ConfigureAwait(false);
            if (example is { } e)
                checks.Check("the example finds no missing reference in the fixtures", e.ValueKind == JsonValueKind.Array && e.GetArrayLength() == 0, e.GetRawText());
            var existing = await Query("the example's shape, listing the references that exist", DesignExample.Replace("!r.Exists", "r.Exists", StringComparison.Ordinal)).ConfigureAwait(false);
            if (existing is { } x)
            {
                var text = x.GetRawText();
                checks.Check("the open assembly lists the part, as a path", text.Contains(JsonSerializer.Serialize(fixtures.Part)[1..^1], StringComparison.OrdinalIgnoreCase), Cut(text));
            }
            var wsl = await Query("paths come back in a WSL caller's style", $"Read.References(\"{WorkerSmoke.WslForm(fixtures.Assembly)}\").Select(r => r.Path)", CallerInfo.Wsl("Ubuntu")).ConfigureAwait(false);
            if (wsl is { } w)
            {
                var paths = w.EnumerateArray().Select(p => p.GetString()).ToList();
                checks.Check("the part comes back as /mnt/…", paths.Contains(WorkerSmoke.WslForm(fixtures.Part), StringComparer.Ordinal), string.Join(", ", paths));
            }
            // A resolved assembly can load its component invisibly. The lazy projection reads
            // the visible assembly in place, without asking Kit to take ownership of its component.
            var lazy = await Query("a lazy sequence calling Kit is materialised inside the job",
                "Read.OpenDocuments().Where(d => d.Visible && d.Type == DocType.Assembly && d.Path != null).Select(d => new { d.Title, Configurations = Read.Configurations(d.Path).Count })").ConfigureAwait(false);
            if (lazy is { } rows)
                checks.Check("the lazy sequence reads configurations for the visible assembly", rows.ValueKind == JsonValueKind.Array &&
                    rows.GetArrayLength() == 1 && rows[0].GetProperty("Configurations").GetInt32() > 0, rows.GetRawText());
            await SessionUnchanged("after the queries on the open assembly").ConfigureAwait(false);

            await Query("GetType is refused by name", "\"x\".GetType().Name", expectError: ErrorCode.RejectedSymbol, errorNames: "GetType").ConfigureAwait(false);
            await Query("System.IO is refused by name", "System.IO.File.ReadAllText(@\"C:\\x.txt\")", expectError: ErrorCode.RejectedSymbol, errorNames: "System.IO.File").ConfigureAwait(false);
            await Query("typeof is refused by name", "typeof(string).Name", expectError: ErrorCode.RejectedSymbol, errorNames: "typeof").ConfigureAwait(false);
            await Query("a compile error is compile_error with its line", "var a = 1;\nreturn a +;", expectError: ErrorCode.CompileError, errorNames: "line 2").ConfigureAwait(false);
            await Query("a query that throws is query_failed with its line", "var docs = Read.OpenDocuments();\nreturn docs[docs.Count];", expectError: ErrorCode.QueryFailed, errorNames: "(at query line 2)").ConfigureAwait(false);
            await Query("a query passing a WSL path to Kit is invalid_argument naming it (SPEC/01 §14 item 15)", "Read.FeatureTree(\"/home/smoke/assembly.SLDASM\").Count", CallerInfo.Wsl("Ubuntu"), ErrorCode.InvalidArgument, "'/home/smoke/assembly.SLDASM' is on the WSL file system").ConfigureAwait(false);
            await SessionUnchanged("after the WSL path was refused").ConfigureAwait(false);

            // sw_cancel on a running query: every Kit call checks the job's token.
            var looping = await worker.SendQueryAsync("var n = 0;\nwhile (true) { n += Read.OpenDocuments().Count; }", CallerInfo.Windows).ConfigureAwait(false);
            await worker.PhaseAsync(looping, JobPhase.Running, TimeSpan.FromMinutes(1)).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            await worker.CancelAsync(looping).ConfigureAwait(false);
            var (cancelled, _) = await worker.ResultAsync(looping, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            checks.Check("sw_cancel stops a running query that calls Kit", !cancelled.Ok && cancelled.Error!.Code == ErrorCode.Cancelled, cancelled.Ok ? "succeeded" : $"{cancelled.Error!.Code.ToWire()}: {cancelled.Error.Message}");
            await Query("the next query runs after a cancel", "return 2 + 2;").ConfigureAwait(false);
            await SessionUnchanged("after the cancelled query").ConfigureAwait(false);

            // while(true){} never calls Kit, so no cancel reaches it: at its deadline (5 s here) the bridge
            // kills the worker and starts the next one with --recovering (SPEC/01 §5.4). Smoke stands in
            // for the bridge and does both; a fresh worker must find SolidWorks as it was and run the
            // next query.
            var spinning = await worker.SendQueryAsync("while (true) { }", CallerInfo.Windows, computeMs: 5_000).ConfigureAwait(false);
            await worker.PhaseAsync(spinning, JobPhase.Running, TimeSpan.FromMinutes(1)).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            var stillRunning = !worker.HasExited;
            await worker.KillAsync().ConfigureAwait(false);
            await worker.DisposeAsync().ConfigureAwait(false);
            worker = null;
            checks.Check("while(true){} was still running at its deadline and its worker is killed", stillRunning, "killed as the bridge's deadline kill does");
            await SessionUnchanged("after the spinning worker was killed").ConfigureAwait(false);

            var clock = System.Diagnostics.Stopwatch.StartNew();
            worker = await WorkerDriver.StartAsync(workerExe, sw.Pid, WorkerSmoke.Instance, Endpoints.WorkerRecoveringSwitch).ConfigureAwait(false);
            var again = await worker.ReadyAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(false);
            var stages = string.Join(", ", worker.Recovery.Select(r => r.Stage));
            checks.Check("the next worker, started recovering, waits before its bind and is ready (nothing to replay)",
                again.State == ConnectionState.Attached && stages == "Waiting, Done", $"{stages}; ready {again.State} after {clock.Elapsed.TotalSeconds:0.0} s");
            await Query("a new worker runs the next query", "Read.OpenDocuments().Count").ConfigureAwait(false);

            await sw.RunAsync(app =>
            {
                app.QuitDoc(fixtures.Assembly);
                return true;
            }).ConfigureAwait(false);
            var exitCode = await worker.ShutdownAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            checks.Check("shutdown: the worker exits with 0", exitCode == 0, exitCode is null ? "killed after 30 s" : $"exit code {exitCode}");
        }
        finally
        {
            if (worker is not null)
                await worker.DisposeAsync().ConfigureAwait(false);
        }

        await DeadlineKillThroughTheBridgeAsync(sw, checks, journal).ConfigureAwait(false);
    }

    /// <summary>
    /// SPEC/01 §14 item 3 through the real bridge, against Smoke's own SolidWorks: <c>while(true){}</c>
    /// with a 5 s deadline ends <c>timeout</c>; the bridge kills its worker and starts one with
    /// <c>--recovering</c>, which waits before its bind and is ready again; the next query reads
    /// SolidWorks; SolidWorks is as it was.
    /// </summary>
    private static async Task DeadlineKillThroughTheBridgeAsync(OwnSolidWorks sw, Checks checks, JournalStore journal)
    {
        var baseline = await sw.RunAsync(SessionSnapshot.Of).ConfigureAwait(false);
        await using var bridge = await SmokeBridge.StartAsync(sw.Pid, WorkerSmoke.Instance).ConfigureAwait(false);
        var status = await bridge.WaitUntilReadyAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(false);
        checks.Check("the real bridge is ready, attached to Smoke's own SolidWorks",
            status["state"]?.GetValue<string>() == "ready" && status["solidWorks"]?["pid"]?.GetValue<int>() == sw.Pid, status["summary"]?.GetValue<string>() ?? status.ToJsonString());
        var first = bridge.Workers();

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var (spun, spunError) = await bridge.CallAsync("sw_query", new { code = "while (true) { }", timeoutSeconds = 5 }).ConfigureAwait(false);
        var elapsed = clock.Elapsed;
        checks.Check("through the bridge, while(true){} ends timeout at its deadline",
            spunError && spun["error"]?["code"]?.GetValue<string>() == "timeout" && elapsed < TimeSpan.FromSeconds(20),
            $"after {elapsed.TotalSeconds:0.0} s: {spun["error"]?["message"]?.GetValue<string>() ?? spun.ToJsonString()}");

        var again = await bridge.WaitUntilReadyAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(false);
        var now = bridge.Workers();
        checks.Check("the bridge killed the worker and a new one is ready",
            again["state"]?.GetValue<string>() == "ready" && first.Count == 1 && now.Count == 1 && first[0] != now[0],
            $"workers before {string.Join(",", first)}, after {string.Join(",", now)}; {again["summary"]?.GetValue<string>()} after {clock.Elapsed.TotalSeconds:0.0} s");
        var (next, nextError) = await bridge.CallAsync("sw_query", new { code = "Read.OpenDocuments().Count" }).ConfigureAwait(false);
        checks.Check("the new worker runs the next query, reading SolidWorks", !nextError && next["ok"]?.GetValue<bool>() == true, next.ToJsonString());

        var bridgeLog = bridge.Logs("bridge-*.log");
        var workerLog = bridge.Logs("worker-*.log");
        checks.Check("the bridge logged the deadline kill and the recovering start",
            bridgeLog.Contains("worker.deadlineKill", StringComparison.Ordinal) && bridgeLog.Contains("recovering=True", StringComparison.Ordinal)
                && workerLog.Contains("recovery.waiting", StringComparison.Ordinal) && workerLog.Contains("recovery.done", StringComparison.Ordinal),
            "worker.deadlineKill, worker.started recovering=True, recovery.waiting, recovery.done");
        var after = await sw.RunAsync(SessionSnapshot.Of).ConfigureAwait(false);
        checks.Check("after the kill through the bridge: SolidWorks as before, journal empty",
            after.SameAs(baseline) && (journal.Load()?.EntriesFor(sw.Pid, sw.Started) ?? []).Count == 0, $"before {baseline}; after {after}");
        var exit = await bridge.StopAsync().ConfigureAwait(false);
        checks.Check("Quit: the bridge exits with 0 and its worker with it", exit == 0 && bridge.Workers().Count == 0, exit is null ? "killed after a minute" : $"exit code {exit}");
    }

    private static string FirstLines(string text)
    {
        var lines = text.Split('\n');
        return lines.Length <= 3 ? text.Replace('\n', ' ') : string.Join(" ", lines.Take(3)) + " …";
    }

    private static string Cut(string text) => text.Length <= 300 ? text : text[..300] + "…";
}
