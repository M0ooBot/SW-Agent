using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SwAgent.Spikes.Spike11;

/// <summary>
/// SPEC/11 S3 acceptance fixture, held for a test-instance bridge: the #26 fixture of S0a (the nested virtual sub-assembly of
/// module 6 is issue #23's shape; its mates are the #26 audit), opened as a user would, plus issue #7's shape: a small assembly
/// opened lightweight (two parts with two mates and a sub-assembly, as S0d built it). Writes ready-s3.json (PID, start ticks,
/// revision, the paths) once both are open and waits for the release file, watching the process. Nothing is saved.
/// </summary>
public static class ObservedReadFixture
{
    public static async Task Run(Probe p, int holdMinutes, string? reuse)
    {
        // The S0a fixture opens first (its own ready.json is not the signal: holdMinutes 0 returns at once).
        await Fixture26.Run(p, holdMinutes: 0, reuse);

        string dir = Path.Combine(p.Folder, "s3-lightweight");
        string a = Path.Combine(dir, "lw-a.SLDPRT"), b = Path.Combine(dir, "lw-b.SLDPRT"), c = Path.Combine(dir, "lw-c.SLDPRT");
        string sub = Path.Combine(dir, "lw-sub.SLDASM"), top = Path.Combine(dir, "lw-top.SLDASM");
        // A closed assembly that references lw-a, which lw-top holds lightweight: an observed read must refuse it before opening it.
        string other = Path.Combine(dir, "lw-other.SLDASM");
        string extra = Path.Combine(p.Folder, "s3-extra");
        // A closed assembly whose part the user has open in its own window (retainLoadedDependencies), a closed drawing, and a part
        // open in a window that a script saves, changes preferences on, or holds while it is cancelled.
        string retainPart = Path.Combine(extra, "ret-part.SLDPRT"), retainAssembly = Path.Combine(extra, "ret-asm.SLDASM");
        string drawingPart = Path.Combine(extra, "drw-part.SLDPRT"), drawing = Path.Combine(extra, "drw.SLDDRW");
        string scratch = Path.Combine(extra, "scratch.SLDPRT");
        var previous = await p.Run("s3.active", app => (app.ActiveDoc as ModelDoc2)?.GetPathName());
        await p.Run("s3.lightweight.build", app =>
        {
            p.BoxPart(app, a, 30, 20, 10);
            p.CylinderPart(app, b, 8, 40);
            p.BoxPart(app, c, 5, 5, 50);
            var s = p.NewAssembly(app);
            Probe.Add((AssemblyDoc)s, c, 0, 0, 0);
            s.EditRebuild3();
            Probe.SaveAs(s, sub);
            var t = p.NewAssembly(app);
            var asm = (AssemblyDoc)t;
            Probe.Add(asm, a, 0, 0, 0);
            Probe.Add(asm, b, 60, 0, 0);
            Probe.Add(asm, sub, 0, 60, 0);
            t.EditRebuild3();
            Probe.SaveAs(t, top);
            var o = p.NewAssembly(app);
            Probe.Add((AssemblyDoc)o, a, 0, 0, 0);
            o.EditRebuild3();
            Probe.SaveAs(o, other);
            // Close only what this step made: the S0a fixture stays open as the user left it.
            foreach (var path in new[] { other, top, sub, a, b, c })
                app.QuitDoc(path);
            var left = Probe.Docs(app).Where(d => d.Path.StartsWith(dir, StringComparison.OrdinalIgnoreCase)).Select(d => d.Path).ToList();
            if (left.Count > 0)
                throw new InvalidOperationException("The lightweight fixture's documents did not close: " + string.Join(", ", left));
        });
        await p.Run("s3.extra.build", app =>
        {
            Directory.CreateDirectory(extra);
            p.BoxPart(app, retainPart, 20, 20, 20);
            var r = p.NewAssembly(app);
            Probe.Add((AssemblyDoc)r, retainPart, 0, 0, 0);
            r.EditRebuild3();
            Probe.SaveAs(r, retainAssembly);
            p.CylinderPart(app, drawingPart, 10, 30);
            var template = Path.Combine(Path.GetDirectoryName(p.PartTemplate)!, "Drawing.DRWDOT");
            if (!File.Exists(template))
                template = app.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swDefaultTemplateDrawing);
            var d = app.NewDocument(template, (int)swDwgPaperSizes_e.swDwgPaperA4size, 0.297, 0.21) as ModelDoc2
                ?? throw new InvalidOperationException($"NewDocument {template} returned no drawing.");
            if (((DrawingDoc)d).CreateDrawViewFromModelView3(drawingPart, "*Front", 0.1, 0.1, 0) is null)
                throw new InvalidOperationException("CreateDrawViewFromModelView3 made no view.");
            Probe.SaveAs(d, drawing);
            p.BoxPart(app, scratch, 15, 10, 5);
            foreach (var path in new[] { drawing, drawingPart, retainAssembly, retainPart, scratch })
                app.QuitDoc(path);
            var left = Probe.Docs(app).Where(doc => doc.Path.StartsWith(extra, StringComparison.OrdinalIgnoreCase)).Select(doc => doc.Path).ToList();
            if (left.Count > 0)
                throw new InvalidOperationException("The extra fixtures did not close: " + string.Join(", ", left));
            Probe.Open(app, retainPart);
            Probe.Open(app, scratch);
        });

        const swOpenDocOptions_e lightweight = swOpenDocOptions_e.swOpenDocOptions_Silent |
            swOpenDocOptions_e.swOpenDocOptions_OverrideDefaultLoadLightweight | swOpenDocOptions_e.swOpenDocOptions_LoadLightweight;
        var state = await p.Run("s3.lightweight.open", app =>
        {
            var doc = Probe.Open(app, top, lightweight);
            var asm = (AssemblyDoc)doc;
            var rows = ((object[])asm.GetComponents(false)).Cast<Component2>()
                .Select(x => new { x.Name2, path = x.GetPathName(), suppression = x.GetSuppression2() }).ToList();
            // The S0a top assembly stays the active document, as the user left it.
            if (previous is not null && app.GetOpenDocumentByName(previous) is ModelDoc2 earlier)
                Probe.Activate(app, earlier);
            return new { lightweightCount = asm.GetLightWeightComponentCount(), components = rows, documentCount = app.GetDocumentCount() };
        });
        p.Log.Event("s3.lightweight", state);

        var ready = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(p.RunFolder, "ready.json")))!.AsObject();
        ready["lightweightTop"] = top;
        ready["lightweightParts"] = new JsonArray(a, b, c);
        ready["lightweightSub"] = sub;
        ready["lightweightOther"] = other;
        ready["retainAssembly"] = retainAssembly;
        ready["retainPart"] = retainPart;
        ready["drawing"] = drawing;
        ready["scratch"] = scratch;
        ready["lightweightCount"] = state.lightweightCount;
        ready["documentCount"] = state.documentCount;
        string release = Path.Combine(p.RunFolder, "release");
        string readyS3 = Path.Combine(p.RunFolder, "ready-s3.json");
        await File.WriteAllTextAsync(readyS3, ready.ToJsonString(Probe.Indented));
        p.Log.Event("s3.ready", new { readyS3, release, holdMinutes });

        var deadline = DateTime.UtcNow.AddMinutes(holdMinutes);
        using var process = Process.GetProcessById(p.Session.Pid);
        while (!File.Exists(release) && DateTime.UtcNow < deadline)
        {
            p.Cancel.ThrowIfCancellationRequested();
            if (process.HasExited)
            {
                p.Log.Event("s3.solidWorksExited", new { at = JsonLog.Now() }); // not this process's child: no exit code
                return;
            }
            await Task.Delay(2000, p.Cancel);
        }
        p.Log.Event("s3.released", new { byFile = File.Exists(release) });
        var after = await p.Run("s3.after", app => new
        {
            documentCount = app.GetDocumentCount(),
            dirty = Probe.Docs(app).Where(d => d.Dirty).Select(d => d.Title).ToList(),
            lightweightCount = (app.GetOpenDocumentByName(top) as AssemblyDoc)?.GetLightWeightComponentCount(),
        });
        p.Log.Event("s3.after", after);
    }
}
