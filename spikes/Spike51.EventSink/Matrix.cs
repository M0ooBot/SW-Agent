using System.Diagnostics;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Spikes;
using SwAgent.Spikes.Spike11;

namespace SwAgent.Spikes.Spike51;

/// <summary>One cell of the #51 matrix: a fresh session, one subscription variant, one fixture.</summary>
public static class Matrix
{
    public static async Task BuildSimple(Probe p)
    {
        string dir = Path.Combine(p.Folder, "simple");
        string a = Path.Combine(dir, "simple-a.SLDPRT"), b = Path.Combine(dir, "simple-b.SLDPRT"), top = Path.Combine(dir, "simple.SLDASM");
        await p.Run("simple.build", app =>
        {
            p.BoxPart(app, a, 30, 20, 10);
            p.CylinderPart(app, b, 8, 40);
            var t = p.NewAssembly(app);
            Probe.Add((AssemblyDoc)t, a, 0, 0, 0);
            Probe.Add((AssemblyDoc)t, b, 60, 0, 0);
            t.EditRebuild3();
            Probe.SaveAs(t, top);
            Probe.CloseAllOwn(app, p.Log);
        });
        p.Log.Event("simple.built", new { dir, top });
    }

    /// <summary>A drawing of a saved box part, saved beside it, for the drawing cells.</summary>
    public static async Task BuildDrawing(Probe p)
    {
        string dir = Path.Combine(p.Folder, "drawing");
        string part = Path.Combine(dir, "drawn.SLDPRT"), drawing = Path.Combine(dir, "drawing.SLDDRW");
        await p.Run("drawing.build", app =>
        {
            p.BoxPart(app, part, 30, 20, 10);
            string template = Path.Combine(@"C:\ProgramData\SOLIDWORKS", $"SOLIDWORKS {(int)p.Session.Version}", "templates", "Drawing.DRWDOT");
            var doc = app.NewDocument(template, (int)swDwgPaperSizes_e.swDwgPaperA4size, 0.297, 0.21) as ModelDoc2
                      ?? throw new InvalidOperationException("NewDocument made no drawing.");
            OwnDocuments.ClaimUntitled(app.GetProcessID(), doc.GetTitle());
            var view = ((DrawingDoc)doc).CreateDrawViewFromModelView3(part, "*Front", 0.1, 0.1, 0);
            Probe.Require(view is not null, "create a drawing view");
            Probe.SaveAs(doc, drawing);
            Probe.CloseAllOwn(app, p.Log);
        });
        p.Log.Event("drawing.built", new { dir, drawing });
    }

    public static async Task Run(Probe p, string variant, string target, string reuse, int settleSeconds, int preDelayMs)
    {
        string[] order;
        string? direct = null; // a path to fetch with GetOpenDocumentByName alone, without listing documents first
        if (target == "simple-s0")
        {
            // Spike11 Fixture26.AdviseSimple's sequence, verbatim: build, close everything and reopen in one STA step.
            string dir = Path.Combine(p.Folder, "s0a-simple");
            string a = Path.Combine(dir, "simple-a.SLDPRT"), b = Path.Combine(dir, "simple-b.SLDPRT"), top = Path.Combine(dir, "simple.SLDASM");
            await p.Run("s0a.simple.build", app =>
            {
                p.BoxPart(app, a, 30, 20, 10);
                p.CylinderPart(app, b, 8, 40);
                var t = p.NewAssembly(app);
                Probe.Add((AssemblyDoc)t, a, 0, 0, 0);
                Probe.Add((AssemblyDoc)t, b, 60, 0, 0);
                t.EditRebuild3();
                Probe.SaveAs(t, top);
                Probe.CloseAllOwn(app, p.Log);
                Probe.Open(app, top);
            });
            order = ["simple.SLDASM"];
            direct = top;
        }
        else if (target == "drawing")
        {
            string path = Path.Combine(reuse, "drawing.SLDDRW");
            await p.Run("drawing.open", app => { Probe.Open(app, path); });
            order = ["drawing.SLDDRW"];
            direct = path;
        }
        else if (target is "simple" or "simple-built")
        {
            // simple-built: build the two-part assembly in this session first, as Spike11 s0a-simple did.
            if (target == "simple-built")
            {
                await BuildSimple(p);
                reuse = Path.Combine(p.Folder, "simple");
            }
            string top = Path.Combine(reuse, "simple.SLDASM");
            await p.Run("simple.open", app => { Probe.Open(app, top); });
            order = ["simple.SLDASM"];
        }
        else
        {
            await Fixture26.Run(p, holdMinutes: 0, reuse);
            order = ["top.SLDASM", "m7.SLDASM", "m7-chain.SLDASM", "m1.SLDASM"];
        }
        if (preDelayMs > 0) await Task.Delay(preDelayMs, p.Cancel);
        int staThread = await p.Run("sta.thread", _ => System.Environment.CurrentManagedThreadId);
        var tally = new Tally(p.Log, staThread);
        var subscriptions = new List<Subscription>();
        using var process = Process.GetProcessById(p.Session.Pid);
        for (int index = 0; index < order.Length; index++)
        {
            string name = order[index];
            var result = await p.Run($"subscribe.{name}", app =>
            {
                var doc = index == 0 && direct is not null ? app.GetOpenDocumentByName(direct) as ModelDoc2 : Find(app, name);
                if (doc is null) return (object)new { name, open = false };
                p.Log.Event("subscribe.begin", new { name, variant, first = index == 0 });
                var clock = Stopwatch.StartNew();
                var subscription = Variants.Subscribe(variant, doc, tally);
                double ms = clock.Elapsed.TotalMilliseconds;
                subscriptions.Add(subscription);
                p.Log.Event("subscribe.end", new { name, variant, subscription.Advises, ms });
                return new { name, open = true, subscription.Advises, ms };
            }, minutes: 3);
            p.Log.Event("subscribe.result", result);
            if (index == 0)
            {
                await Task.Delay(settleSeconds * 1000, p.Cancel);
                p.Log.Event("settled", new { alive = !process.HasExited, settleSeconds });
                if (process.HasExited) return;
                var raised = await p.Run("raise", app => Raise(app, Find(app, name)!), minutes: 3);
                await Task.Delay(2000, p.Cancel);
                p.Log.Event("raised", new { name, raised, delivered = tally.Snapshot(), alive = !process.HasExited });
            }
        }
        await Task.Delay(3000, p.Cancel);
        var undone = await p.Run("unsubscribe", app =>
        {
            var clock = Stopwatch.StartNew();
            for (int i = subscriptions.Count - 1; i >= 0; i--) subscriptions[i].Undo();
            return clock.Elapsed.TotalMilliseconds;
        });
        p.Log.Event("unsubscribed", new { ms = undone, count = subscriptions.Count, delivered = tally.Snapshot(), alive = !process.HasExited });
    }

    private static ModelDoc2? Find(ISldWorks app, string title)
    {
        var row = Probe.Docs(app).FirstOrDefault(d => string.Equals(d.Title, title, StringComparison.OrdinalIgnoreCase)
                                                     || string.Equals(Path.GetFileName(d.Path), title, StringComparison.OrdinalIgnoreCase));
        return row is null ? null : app.GetOpenDocumentByName(row.Path.Length > 0 ? row.Path : row.Title) as ModelDoc2;
    }

    /// <summary>Raises events every variant should see: a custom property added, changed and deleted, and a selection.</summary>
    private static object Raise(ISldWorks app, ModelDoc2 doc)
    {
        var properties = doc.Extension.get_CustomPropertyManager("");
        int added = properties.Add3("Spike51", (int)swCustomInfoType_e.swCustomInfoText, "one", (int)swCustomPropertyAddOption_e.swCustomPropertyDeleteAndAdd);
        int set = properties.Set2("Spike51", "two");
        int deleted = properties.Delete2("Spike51");
        doc.ClearSelection2(true);
        bool selected = doc is not IDrawingDoc && Probe.Plane(doc, 0).Select2(false, 0);
        doc.ClearSelection2(true);
        return new { added, set, deleted, selected };
    }
}
