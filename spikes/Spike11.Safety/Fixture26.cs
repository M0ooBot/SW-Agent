using System.Diagnostics;
using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Spikes;

namespace SwAgent.Spikes.Spike11;

/// <summary>
/// S0a: a fixture shaped like issue #26's session, built in the spike's own SolidWorks, then opened like a user would
/// and held for a test-instance bridge. A top assembly of eight module sub-assemblies, each with two shafts, two
/// gears and a housing mated with coincident, distance, concentric (one with Lock rotation) and gear mates; structure
/// sub-assemblies holding a virtual frame part; virtual belt parts directly in modules; a nested virtual
/// sub-assembly (a structure made virtual inside its module); a part imported from a STEP file outside the project
/// folder plus a part derived from it; and a chain sub-assembly of 48 mated links. Opening the top assembly loads
/// about 70 documents. The spike then writes ready.json (PID, start ticks, revision, assemblies) and waits for a
/// release file, watching the process.
/// </summary>
public static class Fixture26
{
    private const int Modules = 8;
    private const int Links = 48;
    private static readonly int[] StructureModules = [1, 2, 4, 5, 6, 8];
    private static readonly int[] BeltModules = [2, 5];
    private const int NestedVirtualModule = 6;
    private const int StepModule = 3;
    private const int ChainModule = 7;

    /// <summary>
    /// S0a isolation: in the opened fixture, subscribe the same document events ReadSessionNotices.Track subscribes
    /// (14 on a part, 15 on an assembly; each += is its own connection-point Advise in the interop's event provider),
    /// document by document in the given order (names, or *parts / *assemblies for every open one), with a log line
    /// before and after each document, so a Windows crash record can be placed against one document. No bridge.
    /// </summary>
    public static async Task Advise(Probe p, string reuse, string[] order)
    {
        await Run(p, holdMinutes: 0, reuse);
        var detach = new List<Action>();
        var names = await p.Run("s0a.advise.order", app => order.SelectMany(token => token switch
        {
            "*parts" => Probe.Docs(app).Where(d => d.Type == (int)swDocumentTypes_e.swDocPART).Select(d => d.Title),
            "*assemblies" => Probe.Docs(app).Where(d => d.Type == (int)swDocumentTypes_e.swDocASSEMBLY).Select(d => d.Title),
            _ => [token],
        }).ToList());
        foreach (var name in names)
        {
            var result = await p.Run($"s0a.advise.{name}", app =>
            {
                var row = Probe.Docs(app).FirstOrDefault(d => d.Title == name);
                var doc = row is null ? null : app.GetOpenDocumentByName(row.Path.Length > 0 ? row.Path : row.Title) as ModelDoc2;
                if (doc is null) return "not open";
                p.Log.Event("s0a.advise.begin", new { name });
                var clock = Stopwatch.StartNew();
                int count = Subscribe(doc, detach);
                p.Log.Event("s0a.advise.end", new { name, count, ms = clock.Elapsed.TotalMilliseconds });
                return $"{count} subscriptions";
            }, minutes: 3);
            p.Log.Event("s0a.advise.result", new { name, result });
        }
        await Task.Delay(5000, p.Cancel);
        await p.Run("s0a.unadvise", app => { for (int i = detach.Count - 1; i >= 0; i--) detach[i](); });
        p.Log.Event("s0a.advise.done", new { subscriptions = detach.Count });
    }

    /// <summary>S0a control: the same subscriptions on a fresh two-part assembly with no virtual components, no STEP
    /// source and no chain, opened alone in a fresh session.</summary>
    public static async Task AdviseSimple(Probe p)
    {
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
        var detach = new List<Action>();
        await p.Run("s0a.simple.advise", app =>
        {
            var doc = (ModelDoc2)app.GetOpenDocumentByName(top);
            p.Log.Event("s0a.advise.begin", new { name = "simple.SLDASM" });
            var clock = Stopwatch.StartNew();
            int count = Subscribe(doc, detach);
            p.Log.Event("s0a.advise.end", new { name = "simple.SLDASM", count, ms = clock.Elapsed.TotalMilliseconds });
        });
        await Task.Delay(5000, p.Cancel);
        await p.Run("s0a.unadvise", app => { for (int i = detach.Count - 1; i >= 0; i--) detach[i](); });
    }

    /// <summary>When set, only these event names are subscribed (S0a bisection).</summary>
    public static HashSet<string>? EventFilter { get; set; }

    private static int Subscribe(ModelDoc2 doc, List<Action> detach)
    {
        int before = detach.Count;
        void Add(Action attach, Action remove, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(attach))] string expression = "")
        {
            string name = expression.Split('.', '+')[1].Trim();
            if (EventFilter is not null && !EventFilter.Contains(name)) return;
            attach();
            detach.Add(remove);
        }
        switch (doc)
        {
            case DPartDocEvents_Event e:
            {
                DPartDocEvents_ModifyNotifyEventHandler m = () => 0;
                DPartDocEvents_DimensionChangeNotifyEventHandler d = _ => 0;
                DPartDocEvents_ActiveConfigChangePostNotifyEventHandler c = () => 0;
                DPartDocEvents_UndoPostNotifyEventHandler u = () => 0;
                DPartDocEvents_RedoPostNotifyEventHandler r = () => 0;
                DPartDocEvents_ChangeCustomPropertyNotifyEventHandler cp = (_, _, _, _, _) => 0;
                DPartDocEvents_AddCustomPropertyNotifyEventHandler ap = (_, _, _, _) => 0;
                DPartDocEvents_DeleteCustomPropertyNotifyEventHandler dp = (_, _, _, _) => 0;
                DPartDocEvents_RenameItemNotifyEventHandler ri = (_, _, _) => 0;
                DPartDocEvents_AddItemNotifyEventHandler ai = (_, _) => 0;
                DPartDocEvents_DeleteItemNotifyEventHandler di = (_, _) => 0;
                DPartDocEvents_FileSavePostNotifyEventHandler s = (_, _) => 0;
                DPartDocEvents_NewSelectionNotifyEventHandler ns = () => 0;
                DPartDocEvents_DestroyNotify2EventHandler de = _ => 0;
                Add(() => e.ModifyNotify += m, () => e.ModifyNotify -= m);
                Add(() => e.DimensionChangeNotify += d, () => e.DimensionChangeNotify -= d);
                Add(() => e.ActiveConfigChangePostNotify += c, () => e.ActiveConfigChangePostNotify -= c);
                Add(() => e.UndoPostNotify += u, () => e.UndoPostNotify -= u);
                Add(() => e.RedoPostNotify += r, () => e.RedoPostNotify -= r);
                Add(() => e.ChangeCustomPropertyNotify += cp, () => e.ChangeCustomPropertyNotify -= cp);
                Add(() => e.AddCustomPropertyNotify += ap, () => e.AddCustomPropertyNotify -= ap);
                Add(() => e.DeleteCustomPropertyNotify += dp, () => e.DeleteCustomPropertyNotify -= dp);
                Add(() => e.RenameItemNotify += ri, () => e.RenameItemNotify -= ri);
                Add(() => e.AddItemNotify += ai, () => e.AddItemNotify -= ai);
                Add(() => e.DeleteItemNotify += di, () => e.DeleteItemNotify -= di);
                Add(() => e.FileSavePostNotify += s, () => e.FileSavePostNotify -= s);
                Add(() => e.NewSelectionNotify += ns, () => e.NewSelectionNotify -= ns);
                Add(() => e.DestroyNotify2 += de, () => e.DestroyNotify2 -= de);
                break;
            }
            case DAssemblyDocEvents_Event e:
            {
                DAssemblyDocEvents_ModifyNotifyEventHandler m = () => 0;
                DAssemblyDocEvents_DimensionChangeNotifyEventHandler d = _ => 0;
                DAssemblyDocEvents_ActiveConfigChangePostNotifyEventHandler c = () => 0;
                DAssemblyDocEvents_UndoPostNotifyEventHandler u = () => 0;
                DAssemblyDocEvents_RedoPostNotifyEventHandler r = () => 0;
                DAssemblyDocEvents_ChangeCustomPropertyNotifyEventHandler cp = (_, _, _, _, _) => 0;
                DAssemblyDocEvents_AddCustomPropertyNotifyEventHandler ap = (_, _, _, _) => 0;
                DAssemblyDocEvents_DeleteCustomPropertyNotifyEventHandler dp = (_, _, _, _) => 0;
                DAssemblyDocEvents_RenameItemNotifyEventHandler ri = (_, _, _) => 0;
                DAssemblyDocEvents_AddItemNotifyEventHandler ai = (_, _) => 0;
                DAssemblyDocEvents_DeleteItemNotifyEventHandler di = (_, _) => 0;
                DAssemblyDocEvents_FileSavePostNotifyEventHandler s = (_, _) => 0;
                DAssemblyDocEvents_NewSelectionNotifyEventHandler ns = () => 0;
                DAssemblyDocEvents_DestroyNotify2EventHandler de = _ => 0;
                DAssemblyDocEvents_ComponentConfigurationChangeNotifyEventHandler cc = (_, _, _) => 0;
                Add(() => e.ModifyNotify += m, () => e.ModifyNotify -= m);
                Add(() => e.DimensionChangeNotify += d, () => e.DimensionChangeNotify -= d);
                Add(() => e.ActiveConfigChangePostNotify += c, () => e.ActiveConfigChangePostNotify -= c);
                Add(() => e.UndoPostNotify += u, () => e.UndoPostNotify -= u);
                Add(() => e.RedoPostNotify += r, () => e.RedoPostNotify -= r);
                Add(() => e.ChangeCustomPropertyNotify += cp, () => e.ChangeCustomPropertyNotify -= cp);
                Add(() => e.AddCustomPropertyNotify += ap, () => e.AddCustomPropertyNotify -= ap);
                Add(() => e.DeleteCustomPropertyNotify += dp, () => e.DeleteCustomPropertyNotify -= dp);
                Add(() => e.RenameItemNotify += ri, () => e.RenameItemNotify -= ri);
                Add(() => e.AddItemNotify += ai, () => e.AddItemNotify -= ai);
                Add(() => e.DeleteItemNotify += di, () => e.DeleteItemNotify -= di);
                Add(() => e.FileSavePostNotify += s, () => e.FileSavePostNotify -= s);
                Add(() => e.NewSelectionNotify += ns, () => e.NewSelectionNotify -= ns);
                Add(() => e.DestroyNotify2 += de, () => e.DestroyNotify2 -= de);
                Add(() => e.ComponentConfigurationChangeNotify += cc, () => e.ComponentConfigurationChangeNotify -= cc);
                break;
            }
        }
        return detach.Count - before;
    }

    public static async Task Run(Probe p, int holdMinutes, string? reuse = null)
    {
        // --reuse <earlier run's s0a folder>: skip the 20-minute module build and open the fixture an earlier run made.
        string root = reuse ?? Path.Combine(p.Folder, "s0a");
        string project = Path.Combine(root, "project");
        string vendor = Path.Combine(root, "vendor");
        Directory.CreateDirectory(project);
        Directory.CreateDirectory(vendor);
        string step = Path.Combine(vendor, "gearbox.step");
        string imported = Path.Combine(project, $"m{StepModule}", $"m{StepModule}-gearbox-imported.SLDPRT");
        string derived = Path.Combine(project, $"m{StepModule}", $"m{StepModule}-gearbox-derived.SLDPRT");
        string top = Path.Combine(project, "top.SLDASM");
        var clock = Stopwatch.StartNew();

        var modules = Enumerable.Range(1, Modules).Select(m => Path.Combine(project, $"m{m}", $"m{m}.SLDASM")).ToList();
        if (reuse is null)
        {
            await p.Run("s0a.step", app => BuildStep(p, app, step, imported, derived), minutes: 10);
            for (int i = 1; i <= Modules; i++)
            {
                int m = i;
                await p.Run($"s0a.module{m}", app => BuildModule(p, app, project, m, imported, derived), minutes: 15);
                await p.Run("s0a.closeModule", app => Probe.CloseAllOwn(app, p.Log));
            }
        }
        if (!File.Exists(top))
        {
            await p.Run("s0a.top", app =>
            {
                // AddComponent5 inserts only open documents (GOTCHAS §99).
                foreach (var module in modules) Probe.Open(app, module);
                var doc = p.NewAssembly(app);
                var asm = (AssemblyDoc)doc;
                for (int i = 0; i < modules.Count; i++)
                    Probe.Add(asm, modules[i], i * 400, 0, 0);
                doc.EditRebuild3();
                Probe.SaveAs(doc, top);
                Probe.CloseAllOwn(app, p.Log);
            }, minutes: 20);
        }
        p.Log.Event("s0a.built", new { seconds = clock.Elapsed.TotalSeconds, top });

        // Open it as a user would: the top assembly, then two module windows, the top assembly active.
        var opened = await p.Run("s0a.open", app =>
        {
            var openClock = Stopwatch.StartNew();
            var doc = Probe.Open(app, top);
            double openSeconds = openClock.Elapsed.TotalSeconds;
            Probe.Open(app, Path.Combine(project, $"m{ChainModule}", $"m{ChainModule}-chain.SLDASM"));
            Probe.Open(app, modules[0]);
            Probe.Activate(app, doc);
            var docs = Probe.Docs(app);
            var virtualCount = 0;
            foreach (Component2 c in (object[])((AssemblyDoc)doc).GetComponents(false))
                if (c.IsVirtual) virtualCount++;
            return new
            {
                openSeconds,
                documentCount = app.GetDocumentCount(),
                virtualComponents = virtualCount,
                assemblies = docs.Where(d => d.Type == (int)swDocumentTypes_e.swDocASSEMBLY).Select(d => new { d.Title, d.Path, d.Visible, d.Dirty }).ToList(),
                parts = docs.Count(d => d.Type == (int)swDocumentTypes_e.swDocPART),
                dirty = docs.Where(d => d.Dirty).Select(d => d.Title).ToList(),
                docs,
            };
        }, minutes: 15);
        p.Log.Event("s0a.opened", opened);

        var instance = OwnedInstances.Require(p.Session.Pid);
        string ready = Path.Combine(p.RunFolder, "ready.json");
        string release = Path.Combine(p.RunFolder, "release");
        await File.WriteAllTextAsync(ready, JsonSerializer.Serialize(new
        {
            pid = p.Session.Pid,
            startTicks = instance.StartTimeUtcTicks,
            revision = p.Session.Revision,
            top,
            step,
            opened.documentCount,
            opened.virtualComponents,
            opened.assemblies,
            release,
        }, Probe.Indented));
        p.Log.Event("s0a.ready", new { ready, release, holdMinutes });
        if (holdMinutes == 0) return;

        var deadline = DateTime.UtcNow.AddMinutes(holdMinutes);
        using var process = Process.GetProcessById(p.Session.Pid);
        while (!File.Exists(release) && DateTime.UtcNow < deadline)
        {
            p.Cancel.ThrowIfCancellationRequested();
            if (process.HasExited)
            {
                p.Log.Event("s0a.solidWorksExited", new { at = JsonLog.Now(), process.ExitCode });
                return;
            }
            await Task.Delay(2000, p.Cancel);
        }
        p.Log.Event("s0a.released", new { byFile = File.Exists(release) });
        var after = await p.Run("s0a.after", app => new { documentCount = app.GetDocumentCount(), dirty = Probe.Docs(app).Where(d => d.Dirty).Select(d => d.Title).ToList() });
        p.Log.Event("s0a.after", after);
    }

    private static void BuildStep(Probe p, ISldWorks app, string step, string imported, string derived)
    {
        // The vendor's model, written only as STEP outside the project folder.
        var source = p.NewPart(app);
        Probe.Extrude(source, Probe.Plane(source, 0), sm => Probe.Rect(sm, 0, 0, 60, 40), 30 * Probe.Mm);
        Probe.Extrude(source, Probe.Plane(source, 0), sm => Probe.Circle(sm, 0, 0, 8), 50 * Probe.Mm);
        source.EditRebuild3();
        Probe.SaveAs(source, step, swSaveAsOptions_e.swSaveAsOptions_Silent | swSaveAsOptions_e.swSaveAsOptions_Copy);
        app.QuitDoc(source.GetTitle());

        bool interconnect = app.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swMultiCAD_Enable3DInterconnect);
        var data = app.GetImportFileData(step);
        int error = 0;
        var model = app.LoadFile4(step, "r", data, ref error) as ModelDoc2
                    ?? throw new InvalidOperationException($"LoadFile4 {step} failed ({error}).");
        var features = new List<string>();
        for (var f = model.FirstFeature() as Feature; f is not null; f = f.GetNextFeature() as Feature)
            features.Add($"{f.Name}:{f.GetTypeName2()}");
        Probe.SaveAs(model, imported);
        var dependencies = app.GetDocumentDependencies2(imported, false, false, false) as string[];
        p.Log.Event("s0a.imported", new { step, imported, interconnect, error, features, dependencies });

        var d = p.NewPart(app);
        var inserted = ((PartDoc)d).InsertPart3(imported, (int)swInsertPartOptions_e.swInsertPartImportSolids, "");
        d.EditRebuild3();
        Probe.SaveAs(d, derived);
        p.Log.Event("s0a.derived", new { derived, inserted = inserted?.Name, dependencies = app.GetDocumentDependencies2(derived, false, false, false) as string[] });
        Probe.CloseAllOwn(app, p.Log);
    }

    private static string BuildModule(Probe p, ISldWorks app, string project, int m, string imported, string derived)
    {
        string dir = Path.Combine(project, $"m{m}");
        string scratch = Path.Combine(Path.GetDirectoryName(project)!, "virtual-sources");
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(scratch);
        string N(string name) => Path.Combine(dir, $"m{m}-{name}");
        p.BoxPart(app, N("housing.SLDPRT"), 80, 60, 20);
        p.CylinderPart(app, N("shaft-1.SLDPRT"), 5, 60);
        p.CylinderPart(app, N("shaft-2.SLDPRT"), 5, 60);
        p.CylinderPart(app, N("gear-1.SLDPRT"), 20, 10);
        p.CylinderPart(app, N("gear-2.SLDPRT"), 12, 10);
        string? structure = null;
        if (StructureModules.Contains(m))
        {
            p.BoxPart(app, N("bracket.SLDPRT"), 10, 100, 10);
            var s = p.NewAssembly(app);
            var sAsm = (AssemblyDoc)s;
            Probe.Add(sAsm, N("bracket.SLDPRT"), 0, 0, 0);
            VirtualPart(p, app, s, sAsm, scratch, "frame", 120, 8, 30);
            s.EditRebuild3();
            structure = N("structure.SLDASM");
            Probe.SaveAs(s, structure);
        }
        string? chain = null;
        if (m == ChainModule)
        {
            p.BoxPart(app, N("link.SLDPRT"), 25, 10, 3);
            var ch = p.NewAssembly(app);
            var chAsm = (AssemblyDoc)ch;
            var topPlane = Probe.Plane(ch, 1);
            for (int k = 0; k < Links; k++)
            {
                // An oval loop: two straight runs and two half circles.
                double t = (double)k / Links * 2 * Math.PI;
                var link = Probe.Add(chAsm, N("link.SLDPRT"), 300 * Math.Cos(t), 0, 120 * Math.Sin(t));
                if (k == 0) continue;
                ch.ClearSelection2(true);
                var linkTop = link.FeatureByName("Top Plane") as Feature;
                if (linkTop is null || !topPlane.Select2(false, 1) || !linkTop.Select2(true, 1)) continue;
                chAsm.AddMate5((int)swMateType_e.swMateCOINCIDENT, (int)swMateAlign_e.swMateAlignCLOSEST, false,
                    0, 0, 0, 0, 0, 0, 0, 0, false, false, 0, out int _);
                ch.ClearSelection2(true);
            }
            ch.EditRebuild3();
            chain = N("chain.SLDASM");
            Probe.SaveAs(ch, chain);
        }

        var doc = p.NewAssembly(app);
        var asm = (AssemblyDoc)doc;
        var housing = Probe.Add(asm, N("housing.SLDPRT"), 0, 0, 0);
        var s1 = Probe.Add(asm, N("shaft-1.SLDPRT"), 20, 0, 0);
        var s2 = Probe.Add(asm, N("shaft-2.SLDPRT"), 52, 0, 0);
        var g1 = Probe.Add(asm, N("gear-1.SLDPRT"), 20, 0, 30);
        var g2 = Probe.Add(asm, N("gear-2.SLDPRT"), 52, 0, 30);
        var mates = new List<object>
        {
            Mate(doc, asm, "coincident", swMateType_e.swMateCOINCIDENT, 0, false, (housing, "Top Plane"), (s1, "Top Plane")),
            Mate(doc, asm, "coincident", swMateType_e.swMateCOINCIDENT, 0, false, (housing, "Front Plane"), (s1, "Front Plane")),
            Mate(doc, asm, "distance", swMateType_e.swMateDISTANCE, 0.020, false, (housing, "Right Plane"), (s1, "Right Plane")),
            Mate(doc, asm, "coincident", swMateType_e.swMateCOINCIDENT, 0, false, (housing, "Top Plane"), (s2, "Top Plane")),
            Mate(doc, asm, "coincident", swMateType_e.swMateCOINCIDENT, 0, false, (housing, "Front Plane"), (s2, "Front Plane")),
            Mate(doc, asm, "distance", swMateType_e.swMateDISTANCE, 0.052, false, (housing, "Right Plane"), (s2, "Right Plane")),
            MateFaces(app, doc, asm, "concentric locked", swMateType_e.swMateCONCENTRIC, true, g1, s1),
            MateFaces(app, doc, asm, "concentric", swMateType_e.swMateCONCENTRIC, false, g2, s2),
            Mate(doc, asm, "coincident", swMateType_e.swMateCOINCIDENT, 0, false, (g1, "Front Plane"), (s1, "Front Plane")),
            Mate(doc, asm, "coincident", swMateType_e.swMateCOINCIDENT, 0, false, (g2, "Front Plane"), (s2, "Front Plane")),
            MateFaces(app, doc, asm, "gear", swMateType_e.swMateGEAR, false, g1, g2),
        };
        if (structure is not null)
        {
            var sc = Probe.Add(asm, structure, 0, 100, 0);
            if (m == NestedVirtualModule)
            {
                bool made = sc.MakeVirtual2(true);
                p.Log.Event("s0a.nestedVirtual", new { module = m, made, virtualNow = sc.IsVirtual, name = sc.Name2 });
            }
        }
        if (BeltModules.Contains(m)) VirtualPart(p, app, doc, asm, scratch, "belt", 90, 4, 40);
        if (chain is not null) Probe.Add(asm, chain, 0, -200, 0);
        if (m == StepModule)
        {
            // AddComponent5 inserts only open parts (GOTCHAS §99).
            Probe.Open(app, imported);
            Probe.Open(app, derived);
            Probe.Activate(app, doc);
            Probe.Add(asm, imported, -150, 0, 0);
            Probe.Add(asm, derived, -150, 100, 0);
        }
        doc.EditRebuild3();
        string path = Path.Combine(dir, $"m{m}.SLDASM");
        Probe.SaveAs(doc, path);
        p.Log.Event("s0a.module", new { m, path, mates, components = asm.GetComponentCount(false) });
        return path;
    }

    /// <summary>A virtual part with geometry: a box part saved to a scratch folder outside the project, inserted, then
    /// made virtual (<c>IComponent2.MakeVirtual2</c>), so the assembly embeds it. (Sketching inside a new
    /// <c>InsertNewVirtualPart</c> component through its hidden model threw RPC_E_SERVERFAULT on 34.1.1, the hidden-part
    /// fault SW-Macro-Database assemblies/15 describes, so the fixture does not do that.)</summary>
    private static void VirtualPart(Probe p, ISldWorks app, ModelDoc2 doc, AssemblyDoc asm, string scratch, string role, double w, double h, double depth)
    {
        string source = Path.Combine(scratch, $"{role}-{Guid.NewGuid():N}.SLDPRT");
        string? problem = null;
        Component2? component = null;
        bool made = false;
        try
        {
            p.BoxPart(app, source, w, h, depth);
            Probe.Activate(app, doc);
            component = Probe.Add(asm, source, 0, 0, 0);
            made = component.MakeVirtual2(false);
            doc.EditRebuild3();
            if (!made) problem = "MakeVirtual2 returned false";
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            problem = Probe.Describe(ex);
        }
        finally
        {
            p.Log.Event("s0a.virtualPart", new { role, source, made, name = component?.Name2, isVirtual = component?.IsVirtual, problem });
        }
    }

    private static object Mate(ModelDoc2 doc, AssemblyDoc asm, string kind, swMateType_e type, double distance, bool lockRotation,
        (Component2 Component, string Plane) x, (Component2 Component, string Plane) y)
    {
        doc.ClearSelection2(true);
        var px = x.Component.FeatureByName(x.Plane) as Feature;
        var py = y.Component.FeatureByName(y.Plane) as Feature;
        if (px is null || py is null || !px.Select2(false, 1) || !py.Select2(true, 1))
            return new { kind, made = false, problem = "selection" };
        var mate = asm.AddMate5((int)type, (int)swMateAlign_e.swMateAlignCLOSEST, false, distance, distance, distance,
            0, 0, 0, 0, 0, false, lockRotation, 0, out int status);
        doc.ClearSelection2(true);
        return new { kind, made = mate is not null, status };
    }

    /// <summary>A mate between the cylindrical faces of two cylinder components (concentric, gear).</summary>
    private static object MateFaces(ISldWorks app, ModelDoc2 doc, AssemblyDoc asm, string kind, swMateType_e type, bool lockRotation,
        Component2 x, Component2 y)
    {
        doc.ClearSelection2(true);
        if (!SelectCylinder(doc, x, false) || !SelectCylinder(doc, y, true))
            return new { kind, made = false, problem = "selection" };
        var mate = asm.AddMate5((int)type, (int)swMateAlign_e.swMateAlignCLOSEST, false, 0, 0, 0,
            type == swMateType_e.swMateGEAR ? 20 : 0, type == swMateType_e.swMateGEAR ? 12 : 0, 0, 0, 0, false, lockRotation, 0, out int status);
        doc.ClearSelection2(true);
        return new { kind, made = mate is not null, status };
    }

    private static bool SelectCylinder(ModelDoc2 assembly, Component2 component, bool append)
    {
        if (component.GetModelDoc2() is not PartDoc part) return false;
        foreach (Body2 body in (object[])part.GetBodies2((int)swBodyType_e.swSolidBody, true))
            foreach (Face2 face in (object[])body.GetFaces())
            {
                if (face.GetSurface() is not Surface surface || !surface.IsCylinder()) continue;
                if (component.GetCorresponding(face) is not Entity entity) continue;
                var selection = (SelectionMgr)assembly.SelectionManager;
                var data = (SelectData)selection.CreateSelectData();
                data.Mark = 1;
                return entity.Select4(append, data);
            }
        return false;
    }
}
