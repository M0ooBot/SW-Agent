using System.Text.Json;
using SolidWorks.Interop.sldworks;

namespace SwAgent.Spikes.Spike12;

/// <summary>What can be checked without SolidWorks: the handlers, the case table, the classification and the child protocol.</summary>
internal static class SelfTest
{
    public static async Task<int> Run()
    {
        int checks = 0, failed = 0;
        void Check(bool ok, string what)
        {
            checks++;
            if (ok) return;
            failed++;
            Console.WriteLine("FAIL " + what);
        }

        // Every event of the four interfaces has a DISPID, and the sink reports its name.
        foreach (var type in new[] { typeof(DPartDocEvents), typeof(DAssemblyDocEvents), typeof(DDrawingDocEvents), typeof(DSldWorksEvents) })
        {
            var fired = new List<string>();
            var events = Observer.Events(type);
            var sink = new NameSink(type.GUID, events, fired.Add);
            var iid = Guid.Empty;
            foreach (var (id, name) in events)
                Check(sink.Invoke(id, ref iid, 0, 1, 0, 0, 0, 0) == 0 && fired[^1] == name, type.Name + "." + name);
            Check(events.Count == type.GetMethods().Length, type.Name + " has a DISPID for each event");
            Console.WriteLine($"{type.Name}: {events.Count} events subscribed; the worker's sink refuses (by-reference): {string.Join(", ", Observer.ByReference(type))}");
        }

        Check(Case.All.Select(c => c.Id).Distinct().Count() == Case.All.Count, "case ids are unique");
        foreach (var test in Case.All)
            Check(Tamper.Ops.ContainsKey(test.Op) && Fixtures12.Names.Contains(test.Victim), "case " + test.Id + " has an operation and a victim");
        foreach (var op in Tamper.Ops.Keys)
            Check(Case.All.Any(c => c.Op == op), "operation " + op + " is used");
        Check(HandStep.All.All(s => Fixtures12.Names.Contains(s.Victim)), "hand steps name fixtures");
        Console.WriteLine($"{Case.All.Count} cases, {HandStep.All.Count} steps by hand.");

        foreach (var test in Case.All.Where(c => !c.Control))
            Check(Case.All.Any(c => c.Id == test.ControlId && c.Control && c.Victim == test.Victim && c.Active == test.Active),
                "case " + test.Id + " has its no-change control");

        // The classification, on made-up rows.
        static NoticeAt[] At(string phase, params string[] events) => events.Select(e => new NoticeAt(e, phase, 1)).ToArray();
        static DocResult Doc(string name = "part", bool content = false, bool cheap = false, bool? cheapFirst = null, bool selection = false,
            bool membership = false, bool dirty = false, string? baselineError = null, string? afterError = null, NoticeAt[]? notices = null) =>
            new(name, dirty, content, cheap, cheap, cheapFirst ?? cheap, false, selection, false, membership, false, baselineError, afterError,
                notices ?? [], [], []);
        static Row Row(string name, DocResult doc, bool control = false, string before = "a", string after = "b", string? failure = null,
            DocResult? other = null) =>
            new(name, "g", "part", "part", "clean", "plain", false, control, failure, before, after, 1, [], "target", "target",
                other is null ? [doc] : [doc, other]);
        var quietControl = Row("part.ctl-nothing", Doc(notices: At("during", "RegenPostNotify2")), control: true, before: "", after: "");

        var cases = new (Row Row, string Verdict)[]
        {
            (Row("miss", Doc(content: true)), "MISS"),
            (Row("noticed", Doc(content: true, notices: At("during", "RenameItemNotify"))), "caught"),
            (Row("stamped", Doc(content: true, cheap: true)), "caught"),
            (Row("replaced", Doc(content: true, membership: true)), "caught"),
            (Row("blind", Doc(notices: At("during", "ModifyNotify"))), "full-read-blind"),
            (Row("silent", Doc()), "nothing-sees"),
            (Row("unchanged", Doc(), after: "a"), "not-applied"),
            // 1. A read that fails the same way both times, or only at the baseline, is no evidence.
            (Row("unreadable-twice", Doc(baselineError: "x", afterError: "x", notices: At("during", "ModifyNotify"))), "failed"),
            (Row("unreadable-baseline", Doc(baselineError: "x", content: true)), "failed"),
            (Row("unreadable-after", Doc(afterError: "x")), "MISS"),
            // 2. A failure never comes out clean, and never hides a miss.
            (Row("threw", Doc(content: true, notices: At("during", "RenameItemNotify")), failure: "the change threw"), "failed"),
            (Row("unsubscribed", Doc(content: true, cheap: true), failure: "subscription: asm"), "failed"),
            (Row("control-threw", Doc(), control: true, failure: "the change threw"), "failed"),
            (Row("read-back-failed", Doc(content: true, cheap: true), after: "unreadable: x", failure: "the read-back failed"), "failed"),
            (Row("threw-and-missed", Doc(content: true), failure: "the change threw"), "MISS"),
            // 3. A timed-out case's row.
            (Row("timed-out", Doc(), before: "", after: "", failure: "TimeoutException: x") with { Documents = [] }, "failed"),
            // 4. Notices that do not belong to the change.
            (Row("noticed-before", Doc(content: true, notices: At("before", "RenameItemNotify"))), "MISS"),
            (Row("noticed-restored", Doc(content: true, notices: At("restored", "RenameItemNotify"))), "miss-before-restore"),
            (Row("as-control", Doc(content: true, notices: At("after", "RegenPostNotify2"))), "weak"),
            (Row("incidental", Doc(content: true, notices: At("during", "NewSelectionNotify"))), "weak"),
            // 5. Only events today's sink refuses.
            (Row("by-reference", Doc(content: true, notices: At("during", "SuppressionStateChangeNotify"))), "by-ref-only"),
            (Row("quiet", Doc(), control: true, before: "", after: ""), "quiet"),
            (Row("alarm", Doc(notices: At("during", "NewSelectionNotify")), control: true, before: "", after: ""), "alarm"),
            (Row("picked", Doc(selection: true)), "MISS"),
            // Another document turning dirty does not hide that the changed one is not seen.
            (Row("hidden-blind", Doc(notices: At("during", "ModifyNotify")), other: Doc("asm", cheap: true)), "full-read-blind"),
        };
        var rows = cases.Select(c => c.Row).Prepend(quietControl).ToList();
        var verdicts = Report.Classify(rows);
        foreach (var (row, expected) in cases)
            Check(verdicts[row.Key] == expected, $"row {row.Case} is {verdicts[row.Key]}, expected {expected}");
        Check(Report.Classify([cases[1].Row])[cases[1].Row.Key] == "no-control", "a case without its control is not judged");
        Row Named(string name) => rows.Single(r => r.Case == name);
        Check(Named("miss").Misses[0].MissWithExtras && !Named("picked").Misses[0].MissWithExtras, "re-reading the selection catches only the selection miss");
        var byReference = Named("by-reference").Documents[0];
        Check(!byReference.CaughtByWriteRoute && !byReference.CaughtByWorker, "today's subscriptions miss a by-reference notice");
        var renamed = Named("noticed").Documents[0];
        Check(!renamed.CaughtByWriteRoute && renamed.CaughtByWorker, "a rename notice is the read session's, not the write route's");
        Check(Named("hidden-blind").FullReadMissesOwnChange && !Named("noticed").FullReadMissesOwnChange, "blind spots are per changed document");

        // The status: only a run that finished everything it planned, with evidence for each, is a result.
        var good = new List<Row> { quietControl, Named("noticed") };
        var keys = good.Select(r => r.Key).ToArray();
        Check(Report.Status(good, keys) == Report.Complete, "a whole run is complete");
        Check(Report.Status(good, [.. keys, "part.other|clean|plain"]) == Report.Incomplete, "a missing run is incomplete");
        Check(Report.Status(good, null) == Report.NoConclusion, "a lost plan gives no conclusion");
        foreach (var bad in new[] { "unchanged", "unreadable-twice", "unreadable-baseline", "threw", "control-threw", "timed-out", "threw-and-missed" })
        {
            List<Row> with = [.. good, Named(bad)];
            Check(Report.Status(with, [.. with.Select(r => r.Key)]) == Report.NoConclusion, bad + " gives no conclusion");
        }

        var temporary = Path.Combine(Path.GetTempPath(), "spike12-selftest-" + System.Environment.ProcessId);
        try
        {
            Directory.CreateDirectory(temporary);
            var jsonl = Path.Combine(temporary, "rows.jsonl");
            File.WriteAllLines(jsonl, rows.Select(r => JsonSerializer.Serialize(r, Report.Line)));
            var back = Report.ReadRows(jsonl);
            Check(Report.Classify(back).OrderBy(p => p.Key, StringComparer.Ordinal).SequenceEqual(verdicts.OrderBy(p => p.Key, StringComparer.Ordinal)),
                "rows survive the file");
            string[] planned = [.. back.Select(r => r.Key), "part.never|clean|plain"];
            var status = Report.Write(temporary, new { selftest = true }, back, planned, new { d = 1 }, null);
            var table = File.ReadAllText(Path.Combine(temporary, "result.md"));
            Check(status == Report.Incomplete && table.IndexOf("**INCOMPLETE**", StringComparison.Ordinal) is > 0 and < 60,
                "the report opens with INCOMPLETE");
            Check(table.IndexOf("Planned runs: " + planned.Length, StringComparison.Ordinal) is var at && at > 0 &&
                at < table.IndexOf("## Misses:", StringComparison.Ordinal) && table.Contains("Missing: 1.", StringComparison.Ordinal),
                "planned, finished and missing come before the misses");
            foreach (var verdict in Report.Verdicts)
                Check(table.Contains($"| {verdict}|{verdicts.Values.Count(v => v == verdict)} |", StringComparison.Ordinal), "the count of " + verdict);
            Check(table.Contains("| miss|clean|plain|part|content", StringComparison.Ordinal) &&
                table.Contains("part.never|clean|plain|missing", StringComparison.Ordinal), "the tables name the miss and the missing run");
            Check(File.Exists(Path.Combine(temporary, "result.json")), "result.json is written");

            using var log = new JsonLog("selftest");
            using var child = ChildProcess.Start(System.Environment.ProcessPath!, ["tamper-child", "0", temporary, "--dry"], log, "dry");
            var reply = await child.Request("change", new { test = "part.prop-add", mode = "plain" }, TimeSpan.FromSeconds(30));
            Check(reply["result"]?["echoed"]?.GetValue<string>() == "change", "the child answers a command");
            child.Send("exit");
            Check(await child.WaitForExit(TimeSpan.FromSeconds(30)), "the child exits");
        }
        finally
        {
            Directory.Delete(temporary, recursive: true);
        }

        Console.WriteLine($"selftest: {checks} checks, {failed} failed");
        return failed == 0 ? 0 : 1;
    }
}
