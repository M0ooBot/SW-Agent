using System.Diagnostics;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Spikes.Spike11;

namespace SwAgent.Spikes.Spike12;

/// <summary>What one batch of property additions looked like to the process that made it.</summary>
public sealed record Added(int Count, long Start, long End);

/// <summary>Can a notice still be pending, late or lost when the check runs?</summary>
internal static class Delivery
{
    private sealed record Kind(string Name, string Event, string Document, int Count, bool Countable);

    // The five kinds of change, the notice each should raise, and whether a read can count the changes made so far.
    private static readonly Kind[] Kinds =
    [
        new("property", "AddCustomPropertyNotify", "part", 300, true),
        new("rename", "RenameItemNotify", "part", 200, true),
        new("rebuild", "RegenPostNotify2", "part", 60, false),
        new("suppression", "SuppressionStateChangeNotify", "part", 60, false),
        new("assembly", "ComponentVisibleChangeNotify", "asm", 100, false),
    ];

    /// <summary>Makes <paramref name="count"/> changes of one kind; runs in the child.</summary>
    public static Added Change(ISldWorks app, Fixtures12 fixtures, string kind, int count, bool inProgress, ref int serial)
    {
        var doc = fixtures.Find(app, Kinds.Single(k => k.Name == kind).Document);
        var before = app.CommandInProgress;
        var start = Stopwatch.GetTimestamp();
        try
        {
            if (inProgress)
                app.CommandInProgress = true;
            for (var i = 0; i < count; i++)
                Once(doc, kind, ++serial);
        }
        finally
        {
            if (inProgress)
                app.CommandInProgress = before;
        }
        return new(count, start, Stopwatch.GetTimestamp());
    }

    private static void Once(ModelDoc2 doc, string kind, int serial)
    {
        switch (kind)
        {
            case "property":
                doc.Extension.get_CustomPropertyManager("").Add3("N" + serial, 30, "x", 2);
                break;
            case "rename":
                Renamable(doc).Name = "R" + serial;
                break;
            case "rebuild":
                var dimension = (Dimension)doc.Parameter("D1@Boss-Extrude1");
                dimension.SystemValue += serial % 2 == 0 ? 0.0005 : -0.0005;
                doc.EditRebuild3();
                break;
            case "suppression":
                var feature = Features(doc).Single(f => f.Name == "Boss-Extrude2");
                var suppressed = ((bool[])feature.IsSuppressed2(1, null))[0];
                feature.SetSuppression2(suppressed ? 1 : 0, 1, null);
                break;
            default:
                var other = ((object[])((AssemblyDoc)doc).GetComponents(true)).Cast<Component2>()
                    .Single(c => c.Name2.StartsWith("other", StringComparison.OrdinalIgnoreCase));
                other.Visible = other.Visible == 0 ? 1 : 0; // hidden 0, visible 1
                break;
        }
    }

    private static IEnumerable<Feature> Features(ModelDoc2 doc)
    {
        for (var f = doc.FirstFeature() as Feature; f is not null; f = f.GetNextFeature() as Feature)
            yield return f;
    }

    /// <summary>The unconsumed sketch, under whichever name a rename has given it.</summary>
    private static Feature Renamable(ModelDoc2 doc) =>
        Features(doc).Single(f => f.Name == "Sketch3" || (f.Name.StartsWith('R') && int.TryParse(f.Name.AsSpan(1), out _)));

    /// <summary>How many changes of a countable kind a read shows now (from an arbitrary zero).</summary>
    private static int Shown(ModelDoc2 doc, string kind) => kind == "property"
        ? doc.Extension.get_CustomPropertyManager("").Count
        : Renamable(doc).Name is var name && name.StartsWith('R') && int.TryParse(name.AsSpan(1), out var n) ? n : 0;

    private const string Pass = "pass", Fail = "FAIL", NoEvidence = "NO EVIDENCE";

    private static double? Number(JsonNode? node) =>
        node is null ? null : double.Parse(node.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// The plain verdict of each kind, from the measurements alone: does the change call wait for the handler, had every notice
    /// arrived when it returned, was none lost, and was no read ahead of its notice.
    /// </summary>
    public static JsonObject Judge(JsonObject result)
    {
        var verdicts = new JsonObject();
        foreach (var kind in Kinds)
        {
            var slow = result[kind.Name + ".slowHandler"] as JsonObject;
            var bursts = new[] { ".burst", ".burstCommandInProgress" }.Select(s => result[kind.Name + s] as JsonObject).ToArray();
            string Of(bool measured, bool ok) => !measured ? NoEvidence : ok ? Pass : Fail;
            double Expected(JsonObject b) => Number(b["noticesPerChange"])!.Value * Number(b["changes"])!.Value;
            var measured = bursts.All(b => b is not null && Number(b["noticesPerChange"]) > 0 && Number(b["pollsDuringTheBurst"]) > 0);
            var synchronous = Of(slow is not null && Number(slow["handlerRan"]) > 0,
                slow is not null && Number(slow["changeCallMs"]) >= 0.95 * Number(slow["handlerSleepMs"]));
            var byReturn = Of(measured, measured && bursts.All(b => Number(b!["noticesAtReturn"]) >= Expected(b)));
            var noneLost = Of(measured, measured && bursts.All(b => Number(b!["noticesAfter3s"]) >= Expected(b)));
            var counted = bursts.Select(b => Number(b?["pollsWhereTheReadWasAheadOfTheNotices"])).ToArray();
            var readAhead = counted.All(c => c is null) ? "not counted" : counted.All(c => c == 0) ? Pass : Fail;
            var all = new[] { synchronous, byReturn, noneLost, readAhead };
            verdicts[kind.Name] = new JsonObject
            {
                ["synchronous"] = synchronous, ["allArrivedByReturn"] = byReturn, ["noneLost"] = noneLost, ["noReadAheadOfItsNotice"] = readAhead,
                ["verdict"] = all.Contains(Fail) ? Fail : all.Contains(NoEvidence) ? NoEvidence : Pass,
            };
        }
        var blocked = result["blockedSta"] as JsonObject;
        var arrived = Number(blocked?["noticesWhileBlocked"]);
        verdicts["blockedSta"] = new JsonObject
        {
            ["verdict"] = arrived is null or 0 && Number(blocked?["noticesAfter"]) is null or 0 ? NoEvidence
                : arrived >= Number(blocked!["changes"]) ? Pass : Fail,
        };
        return verdicts;
    }

    /// <summary>True unless every kind passed.</summary>
    public static bool Failed(JsonObject? result) =>
        result is not null && (result["verdicts"] is not JsonObject v || v.Any(p => p.Value!["verdict"]!.GetValue<string>() != Pass));

    /// <summary>The verdicts, for the top of the report.</summary>
    public static string Table(JsonObject result)
    {
        var text = new System.Text.StringBuilder($"# Delivery: {(Failed(result) ? "FAILED" : "passed")}\n\n");
        text.AppendLine("| Kind | Synchronous | All arrived by return | None lost | No read ahead of its notice | Verdict |\n|---|---|---|---|---|---|");
        foreach (var (name, value) in result["verdicts"] as JsonObject ?? [])
            text.AppendLine($"| {name} | {value!["synchronous"]} | {value["allArrivedByReturn"]} | {value["noneLost"]} | {value["noReadAheadOfItsNotice"]} | {value["verdict"]} |");
        return text.ToString();
    }

    public static async Task<JsonObject> Run(Probe p, Fixtures12 fixtures, ChildProcess child, Func<Task> between)
    {
        var result = new JsonObject();
        async Task<Added> Make(Kind kind, int count, bool inProgress = false) =>
            System.Text.Json.JsonSerializer.Deserialize<Added>((await child.Request("deliver", new { kind = kind.Name, count, inProgress },
                TimeSpan.FromMinutes(5), p.Cancel))["result"]!.ToJsonString(), Report.Line)!;

        Task<Observer> Fresh() => p.Run("delivery.open", app =>
        {
            Fixtures12.CloseAll(app, p.Log);
            fixtures.Reset();
            fixtures.Open(app, "part");
            var observer = new Observer();
            observer.Watch(app);
            return observer;
        });

        Task End(Observer observer) => p.Run("delivery.end", _ => { observer.Dispose(); Probe.Collect(); });
        static long[] Arrivals(Observer o, Kind kind) =>
            o.Notices.Where(n => n.Document == kind.Document && n.Event == kind.Event).Select(n => n.At).ToArray();

        foreach (var kind in Kinds)
        {
            await between();
            // 1. Is delivery synchronous? A handler that sleeps must then hold up the call that made the change.
            {
                var observer = await Fresh();
                var fired = 0;
                var type = kind.Document == "asm" ? typeof(DAssemblyDocEvents) : typeof(DPartDocEvents);
                var slow = await p.Run("delivery.slow", app => Observer.Subscribe(fixtures.Find(app, kind.Document), type, name =>
                {
                    if (name != kind.Event) return;
                    Interlocked.Increment(ref fired);
                    Thread.Sleep(1500);
                }));
                var added = await Make(kind, 1);
                result[kind.Name + ".slowHandler"] = new JsonObject
                {
                    ["handlerSleepMs"] = 1500, ["handlerRan"] = fired,
                    ["changeCallMs"] = Math.Round(Stopwatch.GetElapsedTime(added.Start, added.End).TotalMilliseconds, 1),
                    ["reading"] = "a change call at least as long as the sleep means SolidWorks waits for the handler before it goes on",
                };
                await p.Run("delivery.slow.end", _ => slow.Dispose());
                await End(observer);
            }

            // 2. While another client changes: does a read ever show a change whose notice has not arrived, and do any arrive late?
            foreach (var inProgress in new[] { false, true })
            {
                var observer = await Fresh();
                // One change first: how many notices it raises, and where a countable kind starts.
                await Make(kind, 1);
                await Task.Delay(1000, p.Cancel);
                var each = Arrivals(observer, kind).Length;
                // How a read counts changes: the value itself, or for rebuilds the update stamp, in steps of what one rebuild moves it.
                var countable = kind.Countable || kind.Name == "rebuild";
                Task<int> ReadShown() => p.Run("delivery.count", app =>
                {
                    var doc = fixtures.Find(app, kind.Document);
                    return kind.Countable ? Shown(doc, kind.Name) : doc.GetUpdateStamp();
                });
                var baseline = countable ? await ReadShown() : 0;
                var step = 1;
                if (kind.Name == "rebuild")
                {
                    await Make(kind, 1);
                    await Task.Delay(1000, p.Cancel);
                    var next = await ReadShown();
                    step = next - baseline;
                    baseline = next;
                    countable = step > 0;
                }
                var already = Arrivals(observer, kind).Length;
                var request = Task.Run(() => Make(kind, kind.Count, inProgress));
                var polls = new List<long>();
                int violations = 0, worst = 0;
                while (!request.IsCompleted)
                {
                    var (shown, notices, at) = await p.Run("delivery.poll", app =>
                    {
                        var doc = fixtures.Find(app, kind.Document);
                        var value = kind.Countable ? Shown(doc, kind.Name) - baseline
                            : countable ? (doc.GetUpdateStamp() - baseline) / step : 0;
                        return (value, Arrivals(observer, kind).Length - already, Stopwatch.GetTimestamp());
                    });
                    polls.Add(at);
                    if (countable && each > 0 && shown * each > notices)
                    {
                        violations++;
                        worst = Math.Max(worst, shown - notices / each);
                    }
                }
                var added = await request;
                var atReturn = Arrivals(observer, kind).Length - already;
                await Task.Delay(3000, p.Cancel);
                var arrivals = Arrivals(observer, kind);
                var during = polls.Count(at => at > added.Start && at < added.End);
                result[kind.Name + (inProgress ? ".burstCommandInProgress" : ".burst")] = new JsonObject
                {
                    ["changes"] = kind.Count, ["noticesPerChange"] = each, ["noticesAtReturn"] = atReturn,
                    ["noticesAfter3s"] = arrivals.Length - already,
                    ["lastNoticeAfterReturnMs"] = arrivals.Length == 0 ? null
                        : Math.Round(Stopwatch.GetElapsedTime(added.End, arrivals.Max()).TotalMilliseconds, 1),
                    ["pollsDuringTheBurst"] = during,
                    ["pollsWhereTheReadWasAheadOfTheNotices"] = countable ? violations : null,
                    ["largestLead"] = countable ? worst : null,
                };
                await End(observer);
            }
        }

        // 3. Do notices arrive while the observer's STA is blocked and pumps nothing?
        {
            var property = Kinds[0];
            var observer = await Fresh();
            var (request, during, at) = await p.Run("delivery.blockSta", _ =>
            {
                var making = Task.Run(() => Make(property, 20));
                Thread.Sleep(8000);
                return (making, Arrivals(observer, property).Length, Stopwatch.GetTimestamp());
            });
            var added = await request;
            result["blockedSta"] = new JsonObject
            {
                ["changes"] = 20, ["noticesWhileBlocked"] = during, ["changeFinishedWhileBlocked"] = added.End < at,
                ["noticesAfter"] = Arrivals(observer, property).Length,
            };
            await End(observer);
        }

        // 4. After a document was replaced under the same name, do the old subscriptions still deliver?
        foreach (var how in new[] { "reload", "close-reopen" })
        {
            var property = Kinds[0];
            var observer = await Fresh();
            await p.Run("delivery." + how, app =>
            {
                var part = fixtures.Find(app, "part");
                if (how == "reload")
                {
                    // An unchanged file makes SolidWorks cancel the reload (FileReloadCancelNotify), which proves nothing.
                    part.ForceReleaseLocks();
                    File.Copy(fixtures.ChangedCopyOf("part"), fixtures.PathOf("part"), overwrite: true);
                    var status = part.ReloadOrReplace(false, null!, true);
                    Probe.Require(status == 0, $"reload (status {status})");
                }
                else
                {
                    app.QuitDoc(part.GetTitle());
                    Probe.Open(app, fixtures.PathOf("part"));
                }
            });
            var soFar = observer.Notices.Where(n => n.Document == "part").Select(n => n.Event).Distinct().ToArray();
            await Make(property, 3);
            await Task.Delay(1000, p.Cancel);
            result[how] = new JsonObject
            {
                ["noticesByTheReplacementItself"] = new JsonArray([.. soFar.Select(e => (JsonNode?)JsonValue.Create(e))]),
                ["changesAfterwards"] = 3, ["noticesOnTheOldSubscription"] = Arrivals(observer, property).Length,
            };
            await End(observer);
        }
        // The verdicts first: they are what is read.
        var judged = new JsonObject { ["verdicts"] = Judge(result) };
        foreach (var (name, value) in result.ToList())
        {
            result.Remove(name);
            judged[name] = value;
        }
        return judged;
    }
}
