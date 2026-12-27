using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Host.Documents;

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
            DocResult? other = null, string state = "clean", string mode = "plain", bool active = false) =>
            new(name, "g", "part", "part", state, mode, active, control, failure, before, after, 1, [], "target", "target",
                other is null ? [doc] : [doc, other]);
        var quietControl = Row("part.ctl-nothing", Doc(notices: At("during", "RegenPostNotify2")), control: true, before: "", after: "");
        var dirtyControl = Row("part.ctl-nothing", Doc(dirty: true, notices: At("during", "FileSaveNotify")), control: true,
            before: "", after: "", state: "dirty");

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
        cases =
        [
            .. cases,
            // One noise notice beside the telling ones changes nothing.
            (Row("by-ref-beside-selection", Doc(content: true, notices: At("during", "SuppressionStateChangeNotify", "NewSelectionNotify"))), "by-ref-only"),
            (Row("by-ref-beside-control", Doc(content: true, notices: At("during", "AddMatePostNotify2", "RegenPostNotify2"))), "by-ref-only"),
            (Row("unnamed", Doc(content: true, notices: At("during", "dispid 999"))), "weak"),
            (Row("modify-beside-selection", Doc(content: true, dirty: true, notices: At("during", "ModifyNotify", "NewSelectionNotify")),
                state: "dirty"), "modify-only"),
            (Row("modify-clean", Doc(content: true, notices: At("during", "ModifyNotify"))), "caught"),
            (Row("pure-selection", Doc(selection: true, notices: At("during", "NewSelectionNotify"))), "caught"),
            (Row("selection-and-content", Doc(selection: true, content: true, notices: At("during", "NewSelectionNotify"))), "weak"),
            (Row("weak-beside-blind", Doc(), other: Doc("asm", content: true, notices: At("during", "NewSelectionNotify"))), "weak"),
            (Row("not-dirty", Doc(content: true, notices: At("during", "RenameItemNotify")), state: "dirty"), "not-dirty"),
            (Row("part.save-undo", Doc(content: true, notices: At("during", "UndoPostNotify")), state: "dirty"), "caught"),
        ];
        var rows = cases.Select(c => c.Row).Prepend(quietControl).Prepend(dirtyControl).ToList();
        var verdicts = Report.Classify(rows);
        foreach (var (row, expected) in cases)
            Check(verdicts[row.Key] == expected, $"row {row.Case} is {verdicts[row.Key]}, expected {expected}");
        Check(Report.Classify([cases[1].Row])[cases[1].Row.Key] == "no-control", "a case without its control is not judged");
        Row Named(string name) => rows.Single(r => r.Case == name);
        Check(Named("miss").Misses[0].MissWithExtras && !Named("picked").Misses[0].MissWithExtras, "re-reading the selection catches only the selection miss");
        var byReference = Named("by-reference").Documents[0];
        var quiet = new HashSet<string>();
        Check(!byReference.CaughtByWriteRoute(quiet) && !byReference.CaughtByWorker(quiet), "today's subscriptions miss a by-reference notice");
        var renamed = Named("noticed").Documents[0];
        Check(!renamed.CaughtByWriteRoute(quiet) && renamed.CaughtByWorker(quiet), "a rename notice is the read session's, not the write route's");
        Check(Named("hidden-blind").FullReadMissesOwnChange && !Named("noticed").FullReadMissesOwnChange, "blind spots are per changed document");

        // A control with any difference shows in the report and fails the run.
        foreach (var (what, doc) in new[]
        {
            ("content", Doc(content: true)),
            ("content with a notice", Doc(content: true, notices: At("during", "ModifyNotify"))),
            ("part read", Doc() with { PartReadRan = true, PartReadDifference = "units differ" }),
            ("part read error", Doc() with { PartReadError = "could not be verified" }),
            ("unreadable after", Doc(afterError: "x")),
        })
        {
            var control = Row("part.ctl-nothing", doc, control: true, before: "", after: "");
            List<Row> with = [control, Named("noticed")];
            var planned = with.Select(r => r.Key).ToArray();
            Check(Report.Classify(with)[control.Key] == "control-differs", "a control with " + what + " differs");
            Check(Report.Status(with, planned, planned) == Report.NoConclusion, "a control with " + what + " gives no conclusion");
            Check(Report.Markdown(with, planned).Contains("No-change controls that differ: 1", StringComparison.Ordinal),
                "a control with " + what + " is in the report");
        }

        // The status: only a run that finished everything it planned, with evidence for each, is a result.
        var good = new List<Row> { quietControl, Named("noticed") };
        var keys = good.Select(r => r.Key).ToArray();
        Check(Report.Status(good, keys, keys) == Report.Complete, "a whole run is complete");
        Check(Report.Status(good, keys) == Report.SubsetComplete, "a part of the matrix says it is a subset");
        List<Row> weakOnly = [quietControl, Named("incidental")];
        Check(Report.Status(weakOnly, [.. weakOnly.Select(r => r.Key)]) == Report.WeakOnly, "only weak rows say so");
        var noisy = Named("by-ref-beside-selection").Documents[0];
        Check(!noisy.CaughtByWorker(new HashSet<string>()) && !noisy.CaughtByWriteRoute(new HashSet<string>()),
            "a selection notice does not count in today's columns");
        Check(Report.Status(good, [.. keys, "part.other|clean|plain"]) == Report.Incomplete, "a missing run is incomplete");
        Check(Report.Status(good, null) == Report.NoConclusion, "a lost plan gives no conclusion");
        foreach (var bad in new[] { "unchanged", "unreadable-twice", "unreadable-baseline", "threw", "control-threw", "timed-out", "threw-and-missed" })
        {
            List<Row> with = [.. good, Named(bad)];
            Check(Report.Status(with, [.. with.Select(r => r.Key)]) == Report.NoConclusion, bad + " gives no conclusion");
        }

        // A control speaks only for its own state, mode and active document.
        Row Noticing(string name, string notice, string state = "clean", string mode = "plain", bool active = false, bool control = false) =>
            Row(name, Doc(dirty: state == "dirty", content: !control, notices: At("during", notice)), control,
                control ? "" : "a", control ? "" : "b", state: state, mode: mode, active: active);
        Row[] mixed =
        [
            Noticing("part.ctl-nothing", "A", control: true), Noticing("part.ctl-nothing", "B", "dirty", control: true),
            Noticing("part.ctl-nothing", "C", mode: "gfx", control: true),
            Noticing("clean-a", "A"), Noticing("clean-b", "B"), Noticing("clean-c", "C"), Noticing("dirty-a", "A", "dirty"),
            Noticing("dirty-b", "B", "dirty"), Noticing("gfx-a", "A", mode: "gfx"), Noticing("gfx-c", "C", mode: "gfx"),
            Noticing("other-mode", "A", mode: "self"), Noticing("other-active", "A", active: true),
        ];
        var judged = Report.Classify(mixed);
        foreach (var (name, expected) in new[]
        {
            ("clean-a", "weak"), ("clean-b", "caught"), ("clean-c", "caught"), ("dirty-a", "caught"), ("dirty-b", "weak"),
            ("gfx-a", "caught"), ("gfx-c", "weak"), ("other-mode", "no-control"), ("other-active", "no-control"),
        })
        {
            var row = mixed.Single(r => r.Case == name);
            Check(judged[row.Key] == expected, $"mixed row {name} is {judged[row.Key]}, expected {expected}");
        }

        // The decision of a preset run.
        var missed = Named("miss");
        var again = missed with { Attempt = 1 };
        List<Row> repeated = [quietControl, missed, again];
        var decision = Report.Decision(repeated, [.. repeated.Select(r => r.Key)]);
        Check(decision.Answer.StartsWith("NO:", StringComparison.Ordinal) && decision.Repeated.Length == 1 && again.Key != missed.Key,
            "a repeated content miss is a no");
        decision = Report.Decision([quietControl, missed, Named("noticed") with { Case = "miss", Attempt = 1 }], ["miss|clean|plain"]);
        Check(decision.Repeated.Length == 0 && decision.NotRepeated.Length == 1, "a miss the rerun does not repeat is no no");
        List<Row> apart = [quietControl, Named("picked"), Named("picked") with { Attempt = 1 }, Named("by-reference")];
        decision = Report.Decision(apart, [.. apart.Select(r => r.Key)]);
        Check(decision.Answer == "no repeated content miss" && decision.Extendable.Length == 2, "selection-only and by-ref-only are apart");
        Check(Report.PilotFailures([quietControl, missed]).Length == 0 && Report.PilotFailures([Named("picked")]).Length == 1,
            "the pilot asks for a content difference");
        Check(Case.Presets["decide"].Length == 38 && Case.Presets["pilot"].Length == 8 &&
            Case.Presets.Values.SelectMany(v => v).All(id => Case.All.Any(c => c.Id == id)) &&
            Case.Presets["pilot"].Concat(Case.Presets["pilot"].Select(id => Case.All.Single(c => c.Id == id).ControlId)).Distinct().Count() == 16,
            "the presets name cases, and the pilot is 16 runs");

        // The narrower rule, for documents clean at the start.
        static DocResult Clean(bool flag = false, bool stamp = false, bool visible = false, params string[] events) =>
            new("part", false, true, stamp, stamp, stamp, visible, false, false, false, false, null, null,
                [.. events.Select(e => new NoticeAt(e, "during", 1))], [], []) { FlagSet = flag, StampMoved = stamp };
        Check(Clean(flag: true, events: "X").Narrow == "flag" && Clean(stamp: true).Narrow == "cheap" && Clean(visible: true).Narrow == "cheap" &&
            Clean(events: "RenameItemNotify").Narrow == "notice" && Clean().Narrow == "MISSED", "what tells of a clean document's change");
        Check(Doc(content: true, dirty: true).Narrow == "dirty" && Doc().Narrow == "not seen", "a dirty document is read in full");
        var lost = Row("lost", Clean());
        List<Row> twice = [quietControl, lost, lost with { Attempt = 1 }];
        Check(Report.NarrowMiss(lost) && Report.NarrowDecision(twice, [.. twice.Select(r => r.Key)]).Answer.StartsWith("NO:", StringComparison.Ordinal),
            "a repeated miss of a clean document is a no");
        Check(Report.NarrowDecision([quietControl, lost], [lost.Key]).Repeated.Length == 0 &&
            !Report.NarrowMiss(Row("told", Clean(events: "E"))), "one miss, or a notice, is no no");
        Check(Report.Markdown([quietControl, lost], [lost.Key]).Contains("## Narrower rule, clean documents:", StringComparison.Ordinal),
            "the narrower rule has its section");

        ComparisonChecks(Check);
        DeliveryChecks(Check);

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
            var status = Report.Write(temporary, new { selftest = true }, back, planned, null, new { d = 1 });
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

    private static DocRead Read(string name = "part", nint identity = 1, int stamp = 1, bool visible = true, string feature = "A",
        int picks = 0, string? error = null, string? path = null) =>
        new(name, path ?? name, identity, stamp, false, "Default", visible, 5, error is null ? new([feature], [], []) : null,
            new(new(name, name, Guid.Empty), [.. Enumerable.Range(0, picks).Select(i => new UiPick(1, i, [1]))]), error);

    /// <summary><see cref="Matrix.Build"/> on made-up reads and notices: the change runs from 1000 to 2000.</summary>
    private static void ComparisonChecks(Action<bool, string> check)
    {
        var test = Case.All.Single(c => c.Id == "part.prop-add");
        var plain = new Times(100, 200, 1000, 2000, 3000, long.MaxValue, 3000, 4000);
        Row Build(DocRead[]? before = null, DocRead[]? after = null, DocRead[]? first = null, DocRead[]? cheap = null,
            Notice[]? notices = null, Times? times = null, string? error = null, string read = "a", string readAfter = "b",
            bool byHand = false, string[]? failures = null)
        {
            before ??= [Read()];
            return Matrix.Build(test, "clean", "plain", new(read, 1000, 2000, error), readAfter, byHand, failures ?? [], [.. before],
                [.. before], [.. first ?? cheap ?? before], [.. cheap ?? before], [.. after ?? before], notices ?? [], times ?? plain,
                "target", "target");
        }
        DocResult Part(Row row) => row.Documents.Single(d => d.Document == "part");
        Notice Heard(long at, string name = "E") => new(at, "part", name, false);

        var same = Build();
        check(!Part(same).FullSees && same.Failure is null && same.Applied, "nothing differs between like reads");
        var content = Build(after: [Read(feature: "B")]);
        check(Part(content) is { Content: true, Miss: true }, "a content difference is compared");
        check(Part(Build(after: [Read(visible: false)])).Visible, "a visibility difference is compared");
        check(Part(Build(after: [Read(picks: 1)])).Selection, "a selection difference is compared");
        check(Part(Build(before: [Read(error: "x")], after: [Read(error: "x")])).BaselineError == "x", "the baseline's error is kept");
        check(Part(Build(after: [Read(error: "y")])) is { AfterError: "y", Unreadable: true }, "the second read's error is kept");

        var phased = Part(Build(notices: [Heard(150, "own"), Heard(500, "b"), Heard(1500, "d"), Heard(2500, "a"), Heard(3500, "late")]));
        check(string.Join(",", phased.Notices.Select(n => n.Event + ":" + n.Phase)) == "b:before,d:during,a:after",
            "notices are told apart by when they came");
        check(phased.Late is ["late"] && phased.OwnRead is ["own"], "late notices and those of our own read are set aside");
        var restored = Part(Build(notices: [Heard(3500, "g"), Heard(5500, "r")], times: new(100, 200, 1000, 2000, 3000, 5000, 6000, 7000)));
        check(string.Join(",", restored.Notices.Select(n => n.Phase)) == "gap,restored", "the gap and the restore are told apart");

        var late = Build(after: [Read(stamp: 2)], first: [Read()], cheap: [Read(stamp: 2)]);
        check(Part(late) is { CheapFirst: false, Cheap: true, FirstMiss: true, Miss: false }, "the first check is compared by itself");

        check(Build(failures: ["asm"]).Failure?.Contains("subscription", StringComparison.Ordinal) == true, "a failed subscription fails the run");
        check(Build(read: Tamper.Unreadable + "x").Failure is not null && Build(readAfter: Tamper.Unreadable + "x").Failure is not null,
            "a failed read-back fails the run");
        check(Build(error: "threw").Failure == "threw", "a thrown change fails the run");
        var skipped = Build(byHand: true, error: "not done", read: "", readAfter: "done by hand");
        check(!skipped.Applied && skipped.Failure is not null, "a step not done is not applied");
        check(Build(byHand: true, read: "", readAfter: "done by hand").Applied, "a step done is applied");

        var two = Build(before: [Read(), Read("asm", 2), Read("target", 3)], after: [Read(), Read("asm", 2, feature: "B"), Read("target", 3, feature: "B")]);
        check(two.Documents.Length == 2 && !Part(two).FullSees && two.Documents.Single(d => d.Document == "asm").Content,
            "each document is compared with itself, and the target with nothing");
        check(Part(Build(cheap: [Read(stamp: 2)])) is { StampMoved: true, FlagSet: false }, "the stamp is told by itself");
        check(Part(Build(cheap: [Read() with { Dirty = true }])) is { FlagSet: true, StampMoved: false }, "the save flag is told by itself");
        check(Part(Build(cheap: [Read(identity: 9)])).Membership, "a replaced document is a new member");
        var moved = Part(Build(after: [Read("elsewhere", path: "elsewhere")], cheap: [Read("elsewhere", path: "elsewhere")]));
        check(moved.Renamed, "a document saved under another name is followed by its identity");
        check(Build(cheap: [Read(), Read("new", 7)]).Documents.Any(d => d.Document == "new" && d.Membership), "an opened document is listed");
    }

    private static void DeliveryChecks(Action<bool, string> check)
    {
        static JsonObject Burst(int atReturn = 200, int after = 200, int polls = 5, int? ahead = 0) => new()
        {
            ["changes"] = 200, ["noticesPerChange"] = 1, ["noticesAtReturn"] = atReturn, ["noticesAfter3s"] = after,
            ["pollsDuringTheBurst"] = polls, ["pollsWhereTheReadWasAheadOfTheNotices"] = ahead,
        };
        static JsonObject Measured(Func<JsonObject> burst, double call = 1600)
        {
            var result = new JsonObject { ["blockedSta"] = new JsonObject { ["changes"] = 20, ["noticesWhileBlocked"] = 20, ["noticesAfter"] = 20 } };
            foreach (var kind in new[] { "property", "rename", "rebuild", "suppression", "assembly" })
            {
                result[kind + ".slowHandler"] = new JsonObject { ["handlerSleepMs"] = 1500, ["handlerRan"] = 1, ["changeCallMs"] = call };
                result[kind + ".burst"] = burst();
                result[kind + ".burstCommandInProgress"] = burst();
            }
            result["verdicts"] = Delivery.Judge(result);
            return result;
        }
        static string Of(JsonObject result, string field) => result["verdicts"]!["rename"]![field]!.GetValue<string>();

        check(!Delivery.Failed(Measured(() => Burst())), "a clean delivery passes");
        var lost = Measured(() => Burst(atReturn: 150, after: 150));
        check(Delivery.Failed(lost) && Of(lost, "noneLost") == "FAIL" && Of(lost, "allArrivedByReturn") == "FAIL", "50 lost notices of 200 fail");
        var lagging = Measured(() => Burst(atReturn: 150));
        check(Of(lagging, "noneLost") == "pass" && Of(lagging, "allArrivedByReturn") == "FAIL", "notices after the return fail that alone");
        check(Of(Measured(() => Burst(), call: 10), "synchronous") == "FAIL", "a call that did not wait is not synchronous");
        check(Of(Measured(() => Burst(ahead: 1)), "noReadAheadOfItsNotice") == "FAIL", "a read ahead of its notice fails");
        var unmeasured = Measured(() => Burst(polls: 0));
        check(Delivery.Failed(unmeasured) && Of(unmeasured, "verdict") == "NO EVIDENCE", "a burst nothing polled is no evidence");
        check(Delivery.Table(lost).StartsWith("# Delivery: FAILED", StringComparison.Ordinal), "the verdict heads the table");
    }
}
