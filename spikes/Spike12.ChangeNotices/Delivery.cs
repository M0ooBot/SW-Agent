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
    public static Added AddProperties(ISldWorks app, Fixtures12 fixtures, int count, bool inProgress, ref int serial)
    {
        var manager = fixtures.Find(app, "part").Extension.get_CustomPropertyManager("");
        var before = app.CommandInProgress;
        var start = Stopwatch.GetTimestamp();
        try
        {
            if (inProgress)
                app.CommandInProgress = true;
            for (var i = 0; i < count; i++)
                manager.Add3("N" + ++serial, 30, "x", 2);
        }
        finally
        {
            if (inProgress)
                app.CommandInProgress = before;
        }
        return new(count, start, Stopwatch.GetTimestamp());
    }

    private const string Event = "AddCustomPropertyNotify";

    public static async Task<JsonObject> Run(Probe p, Fixtures12 fixtures, ChildProcess child)
    {
        var result = new JsonObject();
        async Task<Added> Add(int count, bool inProgress = false) =>
            System.Text.Json.JsonSerializer.Deserialize<Added>((await child.Request("add-properties", new { count, inProgress },
                TimeSpan.FromMinutes(5), p.Cancel))["result"]!.ToJsonString(), Report.Line)!;

        async Task<Observer> Fresh()
        {
            return await p.Run("delivery.open", app =>
            {
                Probe.CloseAllOwn(app, p.Log);
                fixtures.Reset();
                fixtures.Open(app);
                var observer = new Observer();
                observer.Watch(app);
                return observer;
            });
        }

        Task End(Observer observer) => p.Run("delivery.end", _ => { observer.Dispose(); Probe.Collect(); });
        static int Count(Observer o) => o.Notices.Count(n => n.Document == "part" && n.Event == Event);

        // 1. Is delivery synchronous? A handler that sleeps must then hold up the call that made the change.
        {
            var observer = await Fresh();
            var slow = await p.Run("delivery.slow", app => Observer.Subscribe(fixtures.Find(app, "part"), typeof(DPartDocEvents),
                name => { if (name == Event) Thread.Sleep(1500); }));
            var added = await Add(1);
            result["slowHandler"] = new JsonObject
            {
                ["handlerSleepMs"] = 1500,
                ["changeCallMs"] = Math.Round(Stopwatch.GetElapsedTime(added.Start, added.End).TotalMilliseconds, 1),
                ["reading"] = "a change call at least as long as the sleep means SolidWorks waits for the handler before it goes on",
            };
            await p.Run("delivery.slow.end", _ => slow.Dispose());
            await End(observer);
        }

        // 2. Do notices arrive while the observer's STA is blocked and pumps nothing?
        {
            var observer = await Fresh();
            var adding = p.Run("delivery.blockSta", _ =>
            {
                var request = Task.Run(() => Add(20));
                Thread.Sleep(8000);
                return (request, during: Count(observer), at: Stopwatch.GetTimestamp());
            });
            var (request, during, at) = await adding;
            var added = await request;
            result["blockedSta"] = new JsonObject
            {
                ["changes"] = 20, ["noticesWhileBlocked"] = during,
                ["changeFinishedWhileBlocked"] = added.End < at,
            };
            await End(observer);
        }

        // 3. and 4. While another client changes, does a read ever show a change whose notice has not arrived?
        foreach (var inProgress in new[] { false, true })
        {
            var observer = await Fresh();
            var baseline = await p.Run("delivery.count", app => fixtures.Find(app, "part").Extension.get_CustomPropertyManager("").Count);
            var request = Task.Run(() => Add(300, inProgress));
            int polls = 0, seenDuring = 0, violations = 0, worst = 0;
            while (!request.IsCompleted)
            {
                var (changes, notices) = await p.Run("delivery.poll", app =>
                {
                    var count = fixtures.Find(app, "part").Extension.get_CustomPropertyManager("").Count - baseline;
                    return (count, Count(observer));
                });
                polls++;
                if (changes is > 0 and < 300)
                    seenDuring++;
                if (changes > notices)
                {
                    violations++;
                    worst = Math.Max(worst, changes - notices);
                }
            }
            var added = await request;
            var atReturn = Count(observer);
            await Task.Delay(3000, p.Cancel);
            var last = observer.Notices.Where(n => n.Document == "part" && n.Event == Event).Select(n => n.At).DefaultIfEmpty(added.End).Max();
            result[inProgress ? "burstCommandInProgress" : "burst"] = new JsonObject
            {
                ["changes"] = 300, ["noticesAtReturn"] = atReturn, ["noticesAfter3s"] = Count(observer),
                ["lastNoticeAfterReturnMs"] = Math.Round(Stopwatch.GetElapsedTime(added.End, last).TotalMilliseconds, 1),
                ["polls"] = polls, ["pollsDuringTheBurst"] = seenDuring,
                ["pollsWhereTheReadWasAheadOfTheNotices"] = violations, ["largestLead"] = worst,
            };
            await End(observer);
        }

        // 5. After a document was replaced under the same name, do the old subscriptions still deliver?
        foreach (var how in new[] { "reload", "close-reopen" })
        {
            var observer = await Fresh();
            await p.Run("delivery." + how, app =>
            {
                var part = fixtures.Find(app, "part");
                if (how == "reload")
                    part.ReloadOrReplace(false, part.GetPathName(), true);
                else
                {
                    app.QuitDoc(part.GetTitle());
                    Probe.Open(app, fixtures.PathOf("part"));
                }
            });
            var soFar = observer.Notices.Where(n => n.Document == "part").Select(n => n.Event).Distinct().ToArray();
            await Add(3);
            await Task.Delay(1000, p.Cancel);
            result[how] = new JsonObject
            {
                ["noticesByTheReplacementItself"] = new JsonArray([.. soFar.Select(e => (JsonNode?)JsonValue.Create(e))]),
                ["changesAfterwards"] = 3, ["noticesOnTheOldSubscription"] = Count(observer),
            };
            await End(observer);
        }
        return result;
    }
}
