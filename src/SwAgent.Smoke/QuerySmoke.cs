using System.Runtime.InteropServices;
using System.Text.Json;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Journal;
using SwAgent.Core.Paths;

namespace SwAgent.Smoke;

/// <summary>
/// <c>SwAgent.Smoke query</c>: <c>sw_query</c> against a SolidWorks 2026 Smoke starts itself (SPEC/01
/// §13, §14 item 3), through the real worker with Smoke standing in for the bridge: DESIGN.md
/// §11.1's example over an open assembly, a query reading a closed part (no hidden document left),
/// paths for a WSL caller, constructs refused by name, <c>sw_cancel</c> on a running query, and
/// <c>while(true){}</c> under the kill gate. Never run without the user's consent: it shows
/// SolidWorks windows.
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
        "while(true){} ended by the deadline kill and the next query running (SPEC/01 §14 item 3): needs the kill gate open (KillGate.Spike1Settled) and the real bridge (build step 10)",
        "a second session unaffected while a query hangs (SPEC/01 §5.3): needs the real bridge and two sessions (build step 10)",
        "the D§11.1 example finding a missing reference: the fixtures have none (making one would mean deleting a SolidWorks file outside the API)",
    ];

    /// <summary>Runs the command.</summary>
    public static Task<int> RunAsync(SmokeOptions options) => WorkerSmoke.RunAsync(options, RunChecksAsync, NotYetChecked);

    private static async Task RunChecksAsync(OwnSolidWorks sw, SmokeFixtureSet fixtures, string workerExe, Checks checks)
    {
        var journal = new JournalStore(DataRoot.ForCurrentUser(WorkerSmoke.Instance).JournalPath);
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
            await Query("a lazy sequence calling Kit is materialised inside the job", "Read.OpenDocuments().Where(d => d.Path != null).Select(d => new { d.Title, Configurations = Read.Configurations(d.Path).Count })").ConfigureAwait(false);
            await SessionUnchanged("after the queries on the open assembly").ConfigureAwait(false);

            await Query("GetType is refused by name", "\"x\".GetType().Name", expectError: ErrorCode.RejectedSymbol, errorNames: "GetType").ConfigureAwait(false);
            await Query("System.IO is refused by name", "System.IO.File.ReadAllText(@\"C:\\x.txt\")", expectError: ErrorCode.RejectedSymbol, errorNames: "System.IO.File").ConfigureAwait(false);
            await Query("typeof is refused by name", "typeof(string).Name", expectError: ErrorCode.RejectedSymbol, errorNames: "typeof").ConfigureAwait(false);
            await Query("a compile error is compile_error with its line", "var a = 1;\nreturn a +;", expectError: ErrorCode.CompileError, errorNames: "line 2").ConfigureAwait(false);
            await Query("a query that throws is query_failed with its line", "var docs = Read.OpenDocuments();\nreturn docs[docs.Count];", expectError: ErrorCode.QueryFailed, errorNames: "(at query line 2)").ConfigureAwait(false);

            // sw_cancel on a running query: every Kit call checks the job's token.
            var looping = await worker.SendQueryAsync("var n = 0;\nwhile (true) { n += Read.OpenDocuments().Count; }", CallerInfo.Windows).ConfigureAwait(false);
            await worker.PhaseAsync(looping, JobPhase.Running, TimeSpan.FromMinutes(1)).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            await worker.CancelAsync(looping).ConfigureAwait(false);
            var (cancelled, _) = await worker.ResultAsync(looping, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            checks.Check("sw_cancel stops a running query that calls Kit", !cancelled.Ok && cancelled.Error!.Code == ErrorCode.Cancelled, cancelled.Ok ? "succeeded" : $"{cancelled.Error!.Code.ToWire()}: {cancelled.Error.Message}");
            await Query("the next query runs after a cancel", "return 2 + 2;").ConfigureAwait(false);
            await SessionUnchanged("after the cancelled query").ConfigureAwait(false);

            // while(true){} never calls Kit, so it never sees the cancel the gated bridge sends at the
            // deadline (SPEC/01 §14, known limits until the gate opens). Smoke owns this worker, so it
            // ends it itself afterwards, and a fresh worker must find SolidWorks as it was.
            var spinning = await worker.SendQueryAsync("while (true) { }", CallerInfo.Windows, computeMs: 5_000).ConfigureAwait(false);
            await worker.PhaseAsync(spinning, JobPhase.Running, TimeSpan.FromMinutes(1)).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await worker.CancelAsync(spinning).ConfigureAwait(false);
            try
            {
                var (ended, _) = await worker.ResultAsync(spinning, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                checks.Note("while(true){} under the kill gate", $"it ended after the cancel ({(ended.Ok ? "ok" : ended.Error!.Code.ToWire())}), which SPEC/01 §14 does not expect: look at why");
            }
            catch (TimeoutException)
            {
                checks.Note("while(true){} under the kill gate", "still running 15 s after the cancel, as SPEC/01 §14's known limit says; Smoke kills its own worker (the gated bridge would not)");
            }
            worker.Kill();
            await worker.DisposeAsync().ConfigureAwait(false);
            worker = null;
            await SessionUnchanged("after the spinning worker was killed").ConfigureAwait(false);

            worker = await WorkerDriver.StartAsync(workerExe, sw.Pid, WorkerSmoke.Instance).ConfigureAwait(false);
            await worker.ReadyAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(false);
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
    }

    private static string FirstLines(string text)
    {
        var lines = text.Split('\n');
        return lines.Length <= 3 ? text.Replace('\n', ' ') : string.Join(" ", lines.Take(3)) + " …";
    }

    private static string Cut(string text) => text.Length <= 300 ? text : text[..300] + "…";
}
