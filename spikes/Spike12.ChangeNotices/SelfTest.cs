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

        // The classification.
        static DocResult Doc(bool content = false, bool cheap = false, bool selection = false, bool membership = false, params string[] window) =>
            new("part", false, content, false, cheap, false, selection, false, membership, null, window, [], []);
        static Row Row(string name, DocResult doc, bool control = false, string before = "a", string after = "b") =>
            new(name, "g", "part", "clean", "plain", control, null, before, after, 1, null, null, [], [doc]);
        var rows = new List<Row>
        {
            Row("miss", Doc(content: true)),
            Row("noticed", Doc(content: true, window: "RenameItemNotify")),
            Row("stamped", Doc(content: true, cheap: true)),
            Row("replaced", Doc(content: true, membership: true)),
            Row("blind", Doc(window: "ModifyNotify")),
            Row("silent", Doc()),
            Row("unchanged", Doc(), before: "a", after: "a"),
            Row("quiet", Doc(), control: true),
            Row("alarm", Doc(window: "NewSelectionNotify"), control: true),
            Row("incidental", Doc(content: true, window: "NewSelectionNotify")),
            Row("picked", Doc(selection: true)),
        };
        string[] expected = ["MISS", "caught", "caught", "caught", "full-read-blind", "nothing-sees", "not-applied", "quiet", "alarm", "weak", "MISS"];
        for (var i = 0; i < rows.Count; i++)
            Check(rows[i].Verdict == expected[i], $"row {rows[i].Case} is {rows[i].Verdict}, expected {expected[i]}");
        Check(rows[0].Misses[0].MissWithExtras && !rows[^1].Misses[0].MissWithExtras, "re-reading the selection catches only the selection miss");

        var temporary = Path.Combine(Path.GetTempPath(), "spike12-selftest-" + System.Environment.ProcessId);
        try
        {
            Directory.CreateDirectory(temporary);
            var jsonl = Path.Combine(temporary, "rows.jsonl");
            File.WriteAllLines(jsonl, rows.Select(r => JsonSerializer.Serialize(r, Report.Line)));
            var back = Report.ReadRows(jsonl);
            Check(back.Select(r => r.Verdict).SequenceEqual(expected), "rows survive the file");
            Report.Write(temporary, new { selftest = true }, back, new { d = 1 }, null);
            var table = File.ReadAllText(Path.Combine(temporary, "result.md"));
            Check(table.Contains("## Misses: 2", StringComparison.Ordinal) && table.Contains("| miss | clean | plain | part | content", StringComparison.Ordinal),
                "the table reports the misses first");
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
