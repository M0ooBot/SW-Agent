using System.Diagnostics;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using SwAgent.Spikes.Spike11;

namespace SwAgent.Spikes.Spike12;

/// <summary>Subscribing, checking cheaply and unsubscribing at 1, 15 and 50 open documents, against one CaptureSession.</summary>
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
                await p.Run("cost.measure", app =>
                {
                    Require(Observer.Documents(app).Count == count, "the open document count");
                    void Time(string name, Action work)
                    {
                        var clock = Stopwatch.StartNew();
                        work();
                        if (!samples.TryGetValue(name, out var list))
                            samples[name] = list = [];
                        list.Add(Math.Round(clock.Elapsed.TotalMilliseconds, 1));
                    }

                    var observer = new Observer();
                    Time("subscribe", () => observer.Watch(app, application: false));
                    foreach (var inProgress in new[] { false, true })
                    {
                        var suffix = inProgress ? "FlagTrue" : "FlagFalse";
                        var before = app.CommandInProgress;
                        app.CommandInProgress = inProgress;
                        try
                        {
                            Time("cheapStampFlagConfig" + suffix, () =>
                            {
                                foreach (var model in Observer.Documents(app))
                                {
                                    _ = model.GetUpdateStamp();
                                    _ = model.GetSaveFlag();
                                    _ = (model.ConfigurationManager.ActiveConfiguration as Configuration)?.Name;
                                    _ = model.GetPathName();
                                }
                            });
                            Time("cheapPlusSelectionVisibleFeatureCount" + suffix, () =>
                            {
                                using var scope = new UiDocumentScope();
                                _ = Observer.Cheap(app);
                                foreach (var model in Observer.Documents(app))
                                    _ = UiSelection.Capture(scope, model);
                            });
                            Time("captureSession" + suffix, () =>
                            {
                                using var scope = new UiDocumentScope();
                                _ = ClosedStepAct.CaptureSession(app, scope, CancellationToken.None);
                            });
                        }
                        finally { app.CommandInProgress = before; }
                    }
                    Time("unsubscribe", observer.Dispose);
                    Require(observer.Failures.Count == 0, "subscriptions: " + string.Join("; ", observer.Failures));
                    Probe.Collect();
                }, minutes: 30);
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

    private static void Require(bool ok, string what)
    {
        if (!ok) throw new InvalidOperationException("Cost measurement: " + what);
    }
}
