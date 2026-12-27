using System.Diagnostics;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using SwAgent.Spikes.Spike11;

namespace SwAgent.Spikes.Spike12;

/// <summary>
/// At 1, 15 and 50 open documents: subscribe, one capture, two cheap checks and unsubscribe against three captures, and what
/// subscriptions add to an edit.
/// </summary>
internal static class Cost
{
    public static async Task<JsonArray> Run(Probe p, int[] counts, int repeats)
    {
        var folder = Path.Combine(p.Folder, "cost");
        Directory.CreateDirectory(folder);
        var seed = Path.Combine(folder, "cost-00.SLDPRT");
        await p.Run("cost.seed", app =>
        {
            Probe.CloseAllOwn(app, p.Log);
            // About 24 features, the size of the part #60 timed.
            var doc = p.NewPart(app);
            Probe.Extrude(doc, Probe.Plane(doc, 0), sm => Probe.Rect(sm, 0, 0, 120, 80), 10 * Probe.Mm);
            for (var i = 0; i < 22; i++)
            {
                var (x, y) = (-50 + 14 * (i % 8), -25 + 18 * (i / 8));
                Probe.Extrude(doc, Probe.Plane(doc, 0), sm => Probe.Circle(sm, x, y, 4), (14 + i % 3) * Probe.Mm);
            }
            for (var i = 0; i < 5; i++)
                doc.Extension.get_CustomPropertyManager("").Add3("P" + i, 30, "value", 2);
            doc.EditRebuild3();
            Probe.SaveAs(doc, seed);
            Probe.CloseAllOwn(app, p.Log);
        });
        for (var i = 1; i <= counts.Max(); i++)
            File.Copy(seed, Path.Combine(folder, $"cost-{i:00}.SLDPRT"), overwrite: true);

        var results = new JsonArray();
        var open = 0;
        foreach (var count in counts.Order())
        {
            await p.Run("cost.open", app =>
            {
                while (open < count)
                    Probe.Open(app, Path.Combine(folder, $"cost-{++open:00}.SLDPRT"));
            }, minutes: 20);
            var samples = new Dictionary<string, List<double>>();
            for (var repeat = 0; repeat < repeats; repeat++)
            {
                var round = repeat;
                await p.Run("cost.measure", app =>
                {
                    Require(Observer.Documents(app).Count == count, "the open document count");
                    double Time(string name, Action work)
                    {
                        var clock = Stopwatch.StartNew();
                        work();
                        var ms = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
                        if (!samples.TryGetValue(name, out var list))
                            samples[name] = list = [];
                        list.Add(ms);
                        return ms;
                    }

                    // Turn about, so neither setting always runs on the colder session.
                    foreach (var inProgress in round % 2 == 0 ? new[] { false, true } : [true, false])
                    {
                        var suffix = inProgress ? "FlagTrue" : "FlagFalse";
                        var before = app.CommandInProgress;
                        app.CommandInProgress = inProgress;
                        try
                        {
                            void Capture()
                            {
                                using var scope = new UiDocumentScope();
                                _ = ClosedStepAct.CaptureSession(app, scope, CancellationToken.None);
                            }

                            // Equal protection: what a write would do with notices, against what it does today.
                            var observer = new Observer();
                            var proposal = Time("subscribe" + suffix, () => observer.Watch(app, application: false))
                                + Time("oneCapture" + suffix, Capture)
                                + Time("firstCheck" + suffix, () => Check(app))
                                + Time("secondCheck" + suffix, () => Check(app))
                                + Time("unsubscribe" + suffix, observer.Dispose);
                            Require(observer.Failures.Count == 0, "subscriptions: " + string.Join("; ", observer.Failures));
                            samples.TryAdd("proposalTotal" + suffix, []);
                            samples["proposalTotal" + suffix].Add(Math.Round(proposal, 1));
                            Time("threeCapturesTotal" + suffix, () =>
                            {
                                Capture();
                                Capture();
                                Capture();
                            });

                            // The same edit of one part with every document subscribed, and with none.
                            foreach (var subscribed in round % 2 == 0 ? new[] { true, false } : [false, true])
                            {
                                var watching = subscribed ? new Observer() : null;
                                watching?.Watch(app);
                                Time((subscribed ? "editWithSubscriptions" : "editWithout") + suffix, () => Edit(app));
                                watching?.Dispose();
                            }
                        }
                        finally { app.CommandInProgress = before; }
                    }
                    Probe.Collect();
                }, minutes: 60);
            }
            var row = new JsonObject { ["documents"] = count };
            foreach (var (name, list) in samples)
            {
                var sorted = list.Order().ToArray();
                row[name] = new JsonObject
                {
                    ["medianMs"] = sorted[sorted.Length / 2],
                    ["allMs"] = new JsonArray([.. list.Select(v => (JsonNode?)JsonValue.Create(v))]),
                };
            }
            results.Add(row);
            p.Log.Event("cost.done", new { count, row = row.ToJsonString() });
        }
        await p.Run("cost.close", app => Probe.CloseAllOwn(app, p.Log), minutes: 10);
        return results;
    }

    /// <summary>One cheap check, complete: the open set, the active document, and each document's stamp, save flag,
    /// configuration, path, visibility and selection.</summary>
    private static void Check(ISldWorks app)
    {
        using var scope = new UiDocumentScope();
        _ = Observer.Active(app);
        _ = Observer.Cheap(app);
        foreach (var model in Observer.Documents(app))
            _ = UiSelection.Capture(scope, model);
    }

    /// <summary>Ten changes of the kinds a write makes, each raising its notices.</summary>
    private static void Edit(ISldWorks app)
    {
        var doc = app.GetOpenDocumentByName("cost-01.SLDPRT") as ModelDoc2
                  ?? Observer.Documents(app).First(d => d.GetTitle().StartsWith("cost-01", StringComparison.OrdinalIgnoreCase));
        var dimension = (Dimension)doc.Parameter("D1@Boss-Extrude1");
        for (var i = 0; i < 5; i++)
        {
            dimension.SystemValue += i % 2 == 0 ? 0.001 : -0.001;
            doc.EditRebuild3();
            doc.Extension.get_CustomPropertyManager("").Add3("E" + i, 30, DateTime.UtcNow.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture), 2);
        }
    }

    private static void Require(bool ok, string what)
    {
        if (!ok) throw new InvalidOperationException("Cost measurement: " + what);
    }
}
