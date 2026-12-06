using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Spikes;

namespace SwAgent.Spikes.Spike11;

/// <summary>
/// S0d: read a lightweight component's geometry without changing the user's assembly. The assembly is opened
/// lightweight (OpenDoc6 LoadLightweight with the override), then each read is followed by a state comparison:
/// the assembly's save flag and update stamp, its lightweight component count, every component's suppression state,
/// and the open document list (title, path, visibility, dirty flag, update stamp).
/// </summary>
public static class Lightweight
{
    private sealed record ComponentRow(string Name, string Path, int Suppression, bool Suppressed);

    private sealed record AsmState(bool Dirty, int Stamp, int LightweightCount, IReadOnlyList<ComponentRow> Components,
        IReadOnlyList<DocRow> Docs, string? Active)
    {
        public bool SameAs(AsmState o) => Dirty == o.Dirty && Stamp == o.Stamp && LightweightCount == o.LightweightCount &&
            Components.SequenceEqual(o.Components) && Docs.SequenceEqual(o.Docs) && Active == o.Active;
    }

    public static async Task Run(Probe p)
    {
        string dir = Path.Combine(p.Folder, "s0d");
        string a = Path.Combine(dir, "lw-a.SLDPRT");
        string b = Path.Combine(dir, "lw-b.SLDPRT");
        string c = Path.Combine(dir, "lw-c.SLDPRT");
        string sub = Path.Combine(dir, "lw-sub.SLDASM");
        string top = Path.Combine(dir, "lw-top.SLDASM");

        await p.Run("s0d.build", app =>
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
            var ca = Probe.Add(asm, a, 0, 0, 0);
            var cb = Probe.Add(asm, b, 60, 0, 0);
            Probe.Add(asm, sub, 0, 60, 0);
            Mate(t, asm, ca, cb, "Front Plane", p.Log);
            Mate(t, asm, ca, cb, "Top Plane", p.Log);
            t.EditRebuild3();
            Probe.SaveAs(t, top);
            Probe.CloseAllOwn(app, p.Log);
        });

        const swOpenDocOptions_e lightweight = swOpenDocOptions_e.swOpenDocOptions_Silent |
            swOpenDocOptions_e.swOpenDocOptions_OverrideDefaultLoadLightweight | swOpenDocOptions_e.swOpenDocOptions_LoadLightweight;

        // Sequence A: reads through the assembly and the component objects.
        await p.Run("s0d.openA", app => { Probe.Open(app, top, lightweight); });
        var baseline = await p.Run("s0d.baseline", app => State(app, top));
        p.Log.Event("s0d.baseline", baseline);
        foreach (var (name, read) in new (string, Func<ISldWorks, AssemblyDoc, object?>)[]
        {
            ("GetOpenDocumentByName", (app, asm) => Components(asm).Select(x =>
            {
                var d = app.GetOpenDocumentByName(x.GetPathName()) as ModelDoc2;
                return new { x.Name2, loaded = d is not null, visible = d?.Visible, type = d?.GetType() };
            }).ToList()),
            ("IComponent2.GetModelDoc2", (app, asm) => Components(asm).Select(x =>
            {
                var d = x.GetModelDoc2() as ModelDoc2;
                return new { x.Name2, model = d is not null, title = d?.GetTitle() };
            }).ToList()),
            ("IComponent2.GetBodies3", (app, asm) => Components(asm).Select(x =>
            {
                var bodies = x.GetBodies3((int)swBodyType_e.swSolidBody, out object info) as object[];
                var first = bodies?.FirstOrDefault() as Body2;
                var faces = (first?.GetFaces() as object[] ?? []).Cast<Face2>().Select(face =>
                {
                    var surface = face.GetSurface() as Surface;
                    return new { area = Math.Round(face.GetArea() * 1e6, 3), kind = surface is null ? "none" : surface.IsPlane() ? "plane" : surface.IsCylinder() ? "cylinder" : "other",
                        edges = face.GetEdgeCount() };
                }).ToList();
                return new { x.Name2, bodies = bodies?.Length, faceCount = first?.GetFaceCount(), box = first?.GetBodyBox() as double[], faces };
            }).ToList()),
            ("IComponent2.GetBody", (app, asm) => Components(asm).Select(x =>
            {
                var body = x.GetBody() as Body2;
                return new { x.Name2, body = body is not null, faces = body?.GetFaceCount() };
            }).ToList()),
            ("IComponent2.GetBox", (app, asm) => Components(asm).Select(x => new { x.Name2, box = x.GetBox(false, false) as double[] }).ToList()),
            ("IComponent2.properties", (app, asm) => Components(asm).Select(x => new
            {
                x.Name2, path = x.GetPathName(), configuration = x.ReferencedConfiguration, x.IsVirtual,
                transform = (x.Transform2 as MathTransform)?.ArrayData as double[], children = (x.GetChildren() as object[])?.Length,
            }).ToList()),
            ("IMate2.MateEntity", (app, asm) => Mates((ModelDoc2)asm)),
        })
        {
            object? value = null;
            string? error = null;
            int dialogs = p.Watch.Count;
            var after = await p.Run($"s0d.{name}", app =>
            {
                var asm = (AssemblyDoc)app.GetOpenDocumentByName(top);
                try { value = read(app, asm); }
                catch (Exception ex) { error = Probe.Describe(ex); }
                Probe.Collect();
                return State(app, top);
            });
            p.Log.Event("s0d.read", new { sequence = "A", name, value, error, unchanged = after.SameAs(baseline), after = after.SameAs(baseline) ? null : after,
                dialogs = p.Watch.Since(dialogs) });
        }
        await p.Run("s0d.closeA", app => Probe.CloseAllOwn(app, p.Log));

        // Sequence B: open the component's own file, hidden and read-only, then close it again.
        foreach (var file in new[] { a, sub })
        {
            await p.Run("s0d.openB", app => { Probe.Open(app, top, lightweight); });
            var before = await p.Run("s0d.baselineB", app => State(app, top));
            int dialogs = p.Watch.Count;
            var opened = await p.Run("s0d.hiddenOpen", app =>
            {
                int type = Probe.TypeOf(file);
                var asm = (AssemblyDoc)app.GetOpenDocumentByName(top);
                var component = Components(asm).First(x => string.Equals(x.GetPathName(), file, StringComparison.OrdinalIgnoreCase));
                bool visibleDefault = app.GetDocumentVisible(type);
                app.DocumentVisible(false, type);
                ModelDoc2? doc = null;
                int errors = 0, warnings = 0;
                try
                {
                    doc = app.OpenDoc6(file, type, (int)(swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_ReadOnly),
                        "", ref errors, ref warnings) as ModelDoc2;
                }
                finally { app.DocumentVisible(visibleDefault, type); }
                var model = component.GetModelDoc2() as ModelDoc2;
                object? geometry = null;
                if (doc is PartDoc part)
                {
                    var bodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
                    geometry = new { bodies = bodies?.Length, faces = (bodies?.FirstOrDefault() as Body2)?.GetFaceCount(),
                        box = (bodies?.FirstOrDefault() as Body2)?.GetBodyBox() as double[] };
                }
                else if (doc is AssemblyDoc subAsm)
                {
                    geometry = new { components = (subAsm.GetComponents(false) as object[])?.Length };
                }
                var componentBodies = component.GetBodies3((int)swBodyType_e.swSolidBody, out object info) as object[];
                var result = new
                {
                    file, errors, warnings,
                    returned = doc is not null,
                    title = doc?.GetTitle(),
                    visible = doc?.Visible,
                    readOnly = doc?.IsOpenedReadOnly(),
                    componentModelNow = model is not null,
                    sameObjectAsComponentModel = doc is not null && model is not null && SameObject(doc, model),
                    componentSuppressionNow = component.GetSuppression2(),
                    componentBodiesNow = componentBodies?.Length,
                    geometry,
                    stateWhileOpen = State(app, top),
                };
                Probe.Collect();
                return result;
            });
            var whileOpen = opened.stateWhileOpen;
            p.Log.Event("s0d.read", new { sequence = "B", name = "OpenDoc6 hidden read-only", opened,
                assemblyUnchanged = whileOpen.Dirty == before.Dirty && whileOpen.Stamp == before.Stamp &&
                    whileOpen.LightweightCount == before.LightweightCount && whileOpen.Components.SequenceEqual(before.Components),
                before, dialogs = p.Watch.Since(dialogs) });
            var closed = await p.Run("s0d.closeOpened", app =>
            {
                if (opened.title is { } title) app.CloseDoc(title);
                Probe.Collect();
                return State(app, top);
            });
            p.Log.Event("s0d.read", new { sequence = "B", name = "CloseDoc of the hidden open", unchanged = closed.SameAs(before),
                after = closed.SameAs(before) ? null : closed, dialogs = p.Watch.Since(dialogs) });
            await p.Run("s0d.closeB", app => Probe.CloseAllOwn(app, p.Log));
        }
    }

    private static bool SameObject(object x, object y)
    {
        IntPtr ux = Marshal.GetIUnknownForObject(x), uy = Marshal.GetIUnknownForObject(y);
        try { return ux == uy; }
        finally
        {
            Marshal.Release(ux);
            Marshal.Release(uy);
        }
    }

    private static List<Component2> Components(AssemblyDoc asm) =>
        (asm.GetComponents(false) as object[] ?? []).Cast<Component2>().ToList();

    private static AsmState State(ISldWorks app, string top)
    {
        var doc = (ModelDoc2)app.GetOpenDocumentByName(top);
        var asm = (AssemblyDoc)doc;
        var rows = Components(asm).Select(x => new ComponentRow(x.Name2, x.GetPathName(), x.GetSuppression2(), x.IsSuppressed()))
            .OrderBy(r => r.Name, StringComparer.Ordinal).ToList();
        return new(doc.GetSaveFlag(), doc.GetUpdateStamp(), asm.GetLightWeightComponentCount(), rows, Probe.Docs(app), Probe.ActiveTitle(app));
    }

    private static List<object> Mates(ModelDoc2 doc)
    {
        var rows = new List<object>();
        for (var f = doc.FirstFeature() as Feature; f is not null; f = f.GetNextFeature() as Feature)
        {
            if (f.GetTypeName2() != "MateGroup") continue;
            for (var m = f.GetFirstSubFeature() as Feature; m is not null; m = m.GetNextSubFeature() as Feature)
            {
                if (m.GetSpecificFeature2() is not Mate2 mate) continue;
                var entities = new List<object>();
                for (int i = 0; i < mate.GetMateEntityCount(); i++)
                {
                    var e = mate.MateEntity(i);
                    entities.Add(new { component = e.ReferenceComponent?.Name2, type = e.ReferenceType2, reference = e.Reference is not null,
                        parameters = e.EntityParams as double[] });
                }
                rows.Add(new { m.Name, type = mate.Type, error = m.GetErrorCode2(out bool warning), warning, entities });
            }
        }
        return rows;
    }

    private static void Mate(ModelDoc2 doc, AssemblyDoc asm, Component2 x, Component2 y, string plane, JsonLog log)
    {
        doc.ClearSelection2(true);
        var px = x.FeatureByName(plane) as Feature ?? throw new InvalidOperationException($"{x.Name2} has no {plane}.");
        var py = y.FeatureByName(plane) as Feature ?? throw new InvalidOperationException($"{y.Name2} has no {plane}.");
        Probe.Require(px.Select2(false, 1) && py.Select2(true, 1), $"select {plane} of both components");
        var mate = asm.AddMate5((int)swMateType_e.swMateCOINCIDENT, (int)swMateAlign_e.swMateAlignCLOSEST, false,
            0, 0, 0, 0, 0, 0, 0, 0, false, false, 0, out int status);
        doc.ClearSelection2(true);
        log.Event("fixtures.mate", new { plane, x = x.Name2, y = y.Name2, made = mate is not null, status });
    }
}
