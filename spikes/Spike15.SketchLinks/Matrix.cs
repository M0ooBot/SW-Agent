using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Spikes.Spike11;

namespace SwAgent.Spikes.Spike15;

/// <summary>Case names are shape:where; shape is what is converted, where is "ctx" (another part, in context) or "same".</summary>
internal sealed class Matrix(Probe probe, IReadOnlyList<ContentReader> readers, bool tamper)
{
    public static readonly string[] Names =
    [
        .. new[] { "face", "edge", "circle", "darc", "offsetface", "offsetedge", "intersect" }
            .SelectMany(shape => new[] { shape + ":ctx", shape + ":same" }),
    ];

    private const double Mm = Probe.Mm;
    private readonly string _results = Path.Combine(probe.RunFolder, "results.jsonl");
    private readonly Dictionary<string, string> _first = [];

    public void Say(string name, string state, object? value)
    {
        File.AppendAllText(_results, JsonSerializer.Serialize(new { name, state, value }) + "\n");
        Console.WriteLine($"{name} {state} {(value is string text && text.Length > 160 ? text[..160] : value as string ?? "")}");
    }

    public void Run(ISldWorks app, string name)
    {
        var (shape, where) = (name.Split(':')[0], name.Split(':')[1]);
        var noise = name.EndsWith(":noise", StringComparison.Ordinal);
        var tag = shape + "-" + where + (noise ? "-n" : "");
        var source = Path.Combine(probe.Folder, tag + "-src.SLDPRT");
        var follower = where == "ctx" ? Path.Combine(probe.Folder, tag + "-fol.SLDPRT") : source;
        var assembly = where == "ctx" ? Path.Combine(probe.Folder, tag + ".SLDASM") : null;
        Build(app, shape, where, source, follower, assembly);

        (ModelDoc2 Top, ModelDoc2 Part) Load()
        {
            Probe.CloseAllOwn(app, probe.Log);
            var top = Probe.Open(app, assembly ?? source);
            Probe.Activate(app, top);
            var part = assembly is null ? top : (ModelDoc2)Component(top, tag + "-fol").GetModelDoc2();
            top.ForceRebuild3(false);
            return (top, part);
        }

        var (top, part) = Load();
        Record(app, name, "base", part, tag);
        if (noise)
        {
            Noise(app, name, tag, assembly, follower, source, Load);
            return;
        }
        Record(app, name, "again", part, tag);
        top.ForceRebuild3(false);
        Record(app, name, "rebuilt", part, tag);
        if (assembly is not null)
        {
            part.LockAllExternalReferences();
            top.ForceRebuild3(false);
            Record(app, name, "locked", part, tag);
            part.UnlockAllExternalReferences();
            Probe.CloseAllOwn(app, probe.Log);
            var alone = Probe.Open(app, follower);
            Record(app, name, "alone", alone, tag);
        }
        if (!tamper) return;

        (top, part) = Load();
        MoveSource(app, top, assembly is null ? null : tag, shape);
        Record(app, name, "moved", part, tag);

        (top, part) = Load();
        EditFollowerSketch(top, assembly is null ? null : tag, part, shape, where, () =>
        {
            var sketch = (Sketch)top.SketchManager.ActiveSketch ?? throw new InvalidOperationException("No active sketch.");
            var segment = (SketchSegment)((object[])sketch.GetSketchSegments())[0];
            top.ClearSelection2(true);
            Probe.Require(segment.Select4(false, null), "select a converted segment");
            top.EditDelete();
        });
        Record(app, name, "deleted", part, tag);

        (top, part) = Load();
        if (assembly is not null)
            part.Extension.BreakAllExternalFileReferences2(false);
        else
            EditFollowerSketch(top, null, part, shape, where, () =>
            {
                var sketch = (Sketch)top.SketchManager.ActiveSketch;
                var manager = sketch.RelationManager;
                foreach (var relation in ((object[])manager.GetRelations((int)swSketchRelationFilterType_e.swAll)).Cast<SketchRelation>()
                             .Where(r => r.GetRelationType() is (int)swConstraintType_e.swConstraintType_OFFSETEDGE
                                 or (int)swConstraintType_e.swConstraintType_USEEDGE
                                 or (int)swConstraintType_e.swConstraintType_INTERSECTION).ToArray())
                    manager.DeleteRelation(relation);
            });
        top.ForceRebuild3(false);
        Record(app, name, "broken", part, tag);

        if (!shape.StartsWith("offset", StringComparison.Ordinal)) return;
        (top, part) = Load();
        var feature = SketchFeature(part, where);
        var display = (DisplayDimension)feature.GetFirstDisplayDimension()
            ?? throw new InvalidOperationException("No offset dimension.");
        var dimension = (Dimension)display.GetDimension2(0);
        dimension.SystemValue = 3.5 * Mm;
        top.ForceRebuild3(false);
        Record(app, name, "offset-changed", part, tag);
    }

    /// <summary>States that leave the part's content alone, so every read must equal the first. Then the two relation deletions.</summary>
    private void Noise(ISldWorks app, string name, string tag, string? assembly, string follower, string source,
        Func<(ModelDoc2 Top, ModelDoc2 Part)> load)
    {
        void State(string state, Func<ModelDoc2, ModelDoc2, ModelDoc2?> act)
        {
            try
            {
                var (top, part) = load();
                Record(app, name, state, act(top, part) ?? part, tag);
            }
            catch (Exception error) { Say(name, state + "-failed", error.Message); }
        }
        ModelDoc2 Window(string path)
        {
            var doc = Probe.Open(app, path);
            Probe.Activate(app, doc);
            return doc;
        }
        State("edit-rebuild", (top, _) => { top.EditRebuild3(); return null; });
        State("force-rebuild", (top, _) => { top.ForceRebuild3(false); return null; });
        State("saved", (top, part) => { Save(part); if (assembly is not null) Save(top); return null; });
        State("drawing-open", (_, _) =>
        {
            var year = int.Parse(app.RevisionNumber().Split('.')[0], System.Globalization.CultureInfo.InvariantCulture) + 1992;
            var template = Path.Combine(@"C:\ProgramData\SOLIDWORKS", $"SOLIDWORKS {year}", "templates", "Drawing.DRWDOT");
            var drawing = (ModelDoc2)app.NewDocument(template, (int)swDwgPaperSizes_e.swDwgPaperA4size, 0, 0)
                ?? throw new InvalidOperationException("No drawing template " + template);
            SwAgent.Spikes.OwnDocuments.ClaimUntitled(app.GetProcessID(), drawing.GetTitle());
            Say(name, "drawing-view", (((DrawingDoc)drawing).CreateDrawViewFromModelView3(assembly ?? source, "*Front", 0.1, 0.1, 0) is not null).ToString());
            return null;
        });
        if (assembly is null)
        {
            State("part-hidden", (top, _) => { top.Visible = false; return null; });
            return;
        }
        Component2 Src(ModelDoc2 top) => Component(top, tag + "-src");
        State("follower-window", (_, _) => Window(follower));
        State("source-window", (_, _) => { _ = Window(source); return null; });
        State("assembly-closed", (top, _) =>
        {
            var alone = Window(follower);
            app.QuitDoc(top.GetTitle());
            return alone;
        });
        State("assembly-hidden", (top, _) => { _ = Window(follower); top.Visible = false; return null; });
        State("source-hidden", (top, _) => { Src(top).Visible = (int)swComponentVisibilityState_e.swComponentHidden; return null; });
        foreach (var (state, suppression, force) in new[]
                 {
                     ("source-lightweight", swComponentSuppressionState_e.swComponentLightweight, false),
                     ("source-suppressed", swComponentSuppressionState_e.swComponentSuppressed, false),
                     ("source-suppressed-forced", swComponentSuppressionState_e.swComponentSuppressed, true),
                 })
            State(state, (top, _) =>
            {
                var component = Src(top);
                var result = component.SetSuppression2((int)suppression);
                Say(name, state + "-result", $"{result} now {component.GetSuppression2()}");
                if (force) top.ForceRebuild3(false);
                else top.EditRebuild3();
                return null;
            });
        State("source-moved-in-assembly", (top, _) =>
        {
            var component = Src(top);
            top.ClearSelection2(true);
            Probe.Require(component.Select4(false, null, false), "select the source");
            ((AssemblyDoc)top).UnfixComponent();
            var transform = component.Transform2;
            var data = (double[])transform.ArrayData;
            data[11] += 4 * Mm;
            transform.ArrayData = data;
            component.Transform2 = transform;
            top.ForceRebuild3(false);
            return null;
        });
        State("edited-in-context", (top, part) =>
        {
            InPart(top, Component(top, tag + "-fol"), () => Record(app, name, "during-in-context", part, tag));
            return null;
        });
        foreach (var (state, group) in new[] { ("link-relation-deleted", false), ("group-relation-deleted", true) })
            State(state, (top, part) =>
            {
                EditFollowerSketch(top, tag, part, "", "ctx", () =>
                {
                    var manager = ((Sketch)top.SketchManager.ActiveSketch).RelationManager;
                    var relation = ((object[])manager.GetRelations((int)swSketchRelationFilterType_e.swAll)).Cast<SketchRelation>()
                        .FirstOrDefault(r => (r.GetEntitiesCount() == 0) == group);
                    if (relation is null) Say(name, state + "-absent", "no such relation");
                    else Say(name, state + "-result", manager.DeleteRelation(relation).ToString());
                });
                return null;
            });
    }

    /// <summary>The cost of one read of a part whose sketch has many link relations.</summary>
    public void Cost(ISldWorks app, string kind)
    {
        if (kind == "ctx")
        {
            CostInContext(app);
            return;
        }
        var path = Path.Combine(probe.Folder, "cost-" + kind + ".SLDPRT");
        var part = probe.NewPart(app);
        Probe.Extrude(part, Probe.Plane(part, 0), sm =>
        {
            Probe.Rect(sm, 0, 0, 220, 110);
            for (var i = 0; i < 50; i++)
                Probe.Circle(sm, -90 + 20 * (i % 10), -40 + 20 * (i / 10), 4);
        }, 10 * Mm);
        part.EditRebuild3();
        Probe.SaveAs(part, path);
        var top = ((object[])((PartDoc)part).GetBodies2((int)swBodyType_e.swSolidBody, false)).Cast<Body2>()
            .SelectMany(body => ((object[])body.GetFaces()).Cast<Face2>())
            .Single(face => ((Surface)face.GetSurface()).IsPlane() && ((double[])face.Normal)[2] > 0.9);
        part.ClearSelection2(true);
        Probe.Require(Probe.Plane(part, 0).Select2(false, 0), "select Front");
        var plane = (Feature)part.FeatureManager.InsertRefPlane((int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_Distance,
            5 * Mm, 0, 0, 0, 0);
        part.ClearSelection2(true);
        Probe.Require(plane.Select2(false, 0), "select the offset plane");
        part.SketchManager.InsertSketch(true);
        part.ClearSelection2(true);
        if (kind == "face")
        {
            Probe.Require(((Entity)top).Select4(false, null), "select the face");
            Probe.Require(part.SketchManager.SketchUseEdge3(false, true), "convert the face");
        }
        else
        {
            foreach (var edge in ((object[])top.GetEdges()).Cast<Entity>())
                Probe.Require(edge.Select4(true, null), "select an edge");
            Probe.Require(part.SketchManager.SketchUseEdge3(false, false), "convert the edges");
        }
        part.SketchManager.InsertSketch(true);
        part.EditRebuild3();
        var sketch = (Sketch)SketchFeature(part, "same").GetSpecificFeature2();
        var relations = sketch.RelationManager.GetRelationsCount((int)swSketchRelationFilterType_e.swAll);
        var feature = SketchFeature(part, "same");
        var list = ((object[])sketch.RelationManager.GetRelations((int)swSketchRelationFilterType_e.swAll)).Cast<SketchRelation>().ToArray();
        void Time(string what, Action act)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            act();
            Say("cost:" + kind, "member", $"{what} {clock.Elapsed.TotalMilliseconds:F1} ms over {list.Length} relations");
        }
        Time("GetRelations", () => _ = sketch.RelationManager.GetRelations((int)swSketchRelationFilterType_e.swAll));
        Time("GetRelationType", () => { foreach (var r in list) _ = r.GetRelationType(); });
        Time("GetEntities", () => { foreach (var r in list) _ = r.GetEntities(); });
        Time("GetEntities+points", () =>
        {
            foreach (var r in list)
                foreach (var line in (r.GetEntities() as object[] ?? []).OfType<SketchLine>())
                    _ = ((SketchPoint)line.GetStartPoint2()).X + ((SketchPoint)line.GetEndPoint2()).X;
        });
        Time("GetDefinitionEntities2", () => { foreach (var r in list) _ = r.GetDefinitionEntities2(); });
        Time("ListExternalFileReferencesCount", () => _ = feature.ListExternalFileReferencesCount());
        Time("ListExternalFileReferences2", () => feature.ListExternalFileReferences2(out _, out _, out _, out _, out _, out _, out _, out _, out _));
        Time("Extension.ListExternalFileReferences", () => part.Extension.ListExternalFileReferences(out _, out _, out _, out _, out _, out _, out _, out _, out _));
        var segments = (sketch.GetSketchSegments() as object[] ?? []).Cast<SketchSegment>().ToArray();
        Time("segment.GetID", () => { foreach (var s in segments) _ = s.GetID(); });
        Time("segment.ConstructionGeometry", () => { foreach (var s in segments) _ = s.ConstructionGeometry; });
        Time("arc/line geometry", () =>
        {
            foreach (var s in segments)
                if (s is SketchArc arc)
                {
                    _ = arc.IsCircle() + arc.GetRadius() + ((SketchPoint)arc.GetCenterPoint2()).X;
                }
                else if (s is SketchLine line)
                    _ = ((SketchPoint)line.GetStartPoint2()).X + ((SketchPoint)line.GetEndPoint2()).X;
        });
        Measure(kind, part, Path.GetFileName(path), $"{relations} relations");
        var reader = readers[^1];
        Time("structure without relations", () => reader.Structure(part, false));
        Time("structure with relations", () => reader.Structure(part, true));
        Time("content read", () => _ = reader.Read(part, Path.GetFileName(path)));
    }

    /// <summary>Median of eight reads for each build, the builds taking turns so that drift falls on all of them.</summary>
    private void Measure(string kind, ModelDoc2 model, string file, string what)
    {
        var times = readers.ToDictionary(reader => reader.Label, _ => new List<double>());
        var outcomes = new Dictionary<string, string>();
        for (var i = 0; i < 9; i++)
            foreach (var reader in readers)
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var content = reader.Read(model, file);
                times[reader.Label].Add(Math.Round(clock.Elapsed.TotalMilliseconds, 1));
                outcomes[reader.Label] = content.StartsWith("REFUSED", StringComparison.Ordinal) ? "refused" : "read";
            }
        foreach (var (label, all) in times)
            Say("cost:" + kind, "median", $"{label}: {what}, {outcomes[label]}, median {all.Skip(1).Order().ElementAt(4)} ms, all {string.Join(" ", all)}");
    }

    /// <summary>The same 54 edges converted into another part in context, so the sketch holds 54 external references.</summary>
    private void CostInContext(ISldWorks app)
    {
        var source = Path.Combine(probe.Folder, "cost-ctx-src.SLDPRT");
        var follower = Path.Combine(probe.Folder, "cost-ctx-fol.SLDPRT");
        var part = probe.NewPart(app);
        Probe.Extrude(part, Probe.Plane(part, 0), sm =>
        {
            Probe.Rect(sm, 0, 0, 220, 110);
            for (var i = 0; i < 50; i++)
                Probe.Circle(sm, -90 + 20 * (i % 10), -40 + 20 * (i / 10), 4);
        }, 10 * Mm);
        part.EditRebuild3();
        Probe.SaveAs(part, source);
        Probe.SaveAs(probe.NewPart(app), follower);
        var top = probe.NewAssembly(app);
        Probe.Activate(app, top);
        var components = new List<Component2>();
        foreach (var file in new[] { source, follower })
        {
            Probe.Open(app, file);
            Probe.Activate(app, top);
            components.Add(Probe.Add((AssemblyDoc)top, file, 0, 0, 0));
        }
        Probe.SaveAs(top, Path.Combine(probe.Folder, "cost-ctx.SLDASM"));
        var face = ((object[])components[0].GetBodies3((int)swBodyType_e.swSolidBody, out _)).Cast<Body2>()
            .SelectMany(body => ((object[])body.GetFaces()).Cast<Face2>())
            .Single(f => ((Surface)f.GetSurface()).IsPlane() && ((double[])f.Normal)[2] > 0.9);
        InPart(top, components[1], () =>
        {
            Probe.Require(((Feature)components[1].FeatureByName("Front Plane")).Select2(false, 0), "select the follower's plane");
            top.SketchManager.InsertSketch(true);
            top.ClearSelection2(true);
            foreach (var edge in ((object[])face.GetEdges()).Cast<Entity>())
                Probe.Require(edge.Select4(true, null), "select an edge");
            Probe.Require(top.SketchManager.SketchUseEdge3(false, false), "convert the edges");
            top.SketchManager.InsertSketch(true);
        });
        top.ForceRebuild3(false);
        var model = (ModelDoc2)components[1].GetModelDoc2();
        Measure("ctx", model, "cost-ctx-fol.SLDPRT", "54 converted edges in context");
        var feature = SketchFeature(model, "ctx");
        var one = System.Diagnostics.Stopwatch.StartNew();
        var count = feature.ListExternalFileReferencesCount();
        feature.ListExternalFileReferences2(out _, out _, out _, out _, out _, out _, out _, out _, out _);
        Say("cost:ctx", "references", $"{count} external references, both calls {one.Elapsed.TotalMilliseconds:F1} ms");
    }

    private static string SketchName(string where) => where == "ctx" ? "Sketch1" : "Sketch2";

    private static Feature SketchFeature(ModelDoc2 part, string where)
    {
        for (var feature = part.FirstFeature() as Feature; feature is not null; feature = feature.GetNextFeature() as Feature)
        {
            if (feature.Name == SketchName(where)) return feature;
            for (var sub = feature.GetFirstSubFeature() as Feature; sub is not null; sub = sub.GetNextSubFeature() as Feature)
                if (sub.Name == SketchName(where)) return sub;
        }
        throw new InvalidOperationException("No follower sketch.");
    }

    private static Component2 Component(ModelDoc2 assembly, string name) =>
        ((object[])((AssemblyDoc)assembly).GetComponents(true)).Cast<Component2>()
            .Single(component => component.Name2.StartsWith(name + "-", StringComparison.OrdinalIgnoreCase));

    private void Build(ISldWorks app, string shape, string where, string source, string follower, string? assembly)
    {
        var part = probe.NewPart(app);
        Probe.Extrude(part, Probe.Plane(part, 0), sm =>
        {
            if (shape == "circle")
                Probe.Circle(sm, 0, 0, 8);
            else if (shape == "darc")
            {
                sm.CreateLine(0, -10 * Mm, 0, -15 * Mm, -10 * Mm, 0);
                sm.CreateLine(-15 * Mm, -10 * Mm, 0, -15 * Mm, 10 * Mm, 0);
                sm.CreateLine(-15 * Mm, 10 * Mm, 0, 0, 10 * Mm, 0);
                sm.CreateArc(0, 0, 0, 0, -10 * Mm, 0, 0, 10 * Mm, 0, 1);
            }
            else
                Probe.Rect(sm, 0, 0, 40, 30);
        }, 10 * Mm);
        part.EditRebuild3();
        Probe.SaveAs(part, source);
        if (assembly is null)
        {
            part.ClearSelection2(true);
            Probe.Require(Probe.Plane(part, 0).Select2(false, 0), "select Front");
            var plane = (Feature)part.FeatureManager.InsertRefPlane((int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_Distance,
                5 * Mm, 0, 0, 0, 0) ?? throw new InvalidOperationException("No plane.");
            var picked = Pick(((object[])((PartDoc)part).GetBodies2((int)swBodyType_e.swSolidBody, false)), shape);
            part.ClearSelection2(true);
            Probe.Require(plane.Select2(false, 0), "select the offset plane");
            part.SketchManager.InsertSketch(true);
            part.ClearSelection2(true);
            Convert(part, shape, picked);
            part.SketchManager.InsertSketch(true);
            part.EditRebuild3();
            Save(part);
            return;
        }
        var empty = probe.NewPart(app);
        Probe.SaveAs(empty, follower);
        var top = probe.NewAssembly(app);
        Probe.Activate(app, top);
        Probe.Open(app, source);
        Probe.Activate(app, top);
        var sourceComponent = Probe.Add((AssemblyDoc)top, source, 0, 0, 0);
        Probe.Open(app, follower);
        Probe.Activate(app, top);
        var followerComponent = Probe.Add((AssemblyDoc)top, follower, 0, 0, 0);
        Probe.SaveAs(top, assembly);
        var entity = Pick((object[])sourceComponent.GetBodies3((int)swBodyType_e.swSolidBody, out _), shape);
        InPart(top, followerComponent, () =>
        {
            Probe.Require(((Feature)followerComponent.FeatureByName("Front Plane")).Select2(false, 0), "select the follower's plane");
            top.SketchManager.InsertSketch(true);
            top.ClearSelection2(true);
            Convert(top, shape, entity);
            top.SketchManager.InsertSketch(true);
        });
        top.ForceRebuild3(false);
        Save((ModelDoc2)followerComponent.GetModelDoc2());
        Save(top);
    }

    private static void Save(ModelDoc2 model)
    {
        int errors = 0, warnings = 0;
        Probe.Require(model.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings), $"save ({errors})");
    }

    private static void InPart(ModelDoc2 top, Component2 component, Action act)
    {
        var assembly = (AssemblyDoc)top;
        top.ClearSelection2(true);
        Probe.Require(component.Select4(false, null, false), "select the follower");
        var information = 0;
        var status = assembly.EditPart2(true, false, ref information);
        Probe.Require(status == (int)swEditPartCommandStatus_e.swEditPartSuccessful, $"edit the follower ({status}, {information})");
        try
        {
            top.ClearSelection2(true);
            act();
        }
        finally
        {
            top.ClearSelection2(true);
            assembly.EditAssembly();
        }
    }

    private static Entity Pick(object[] bodies, string shape)
    {
        var faces = bodies.Cast<Body2>().SelectMany(body => ((object[])body.GetFaces()).Cast<Face2>())
            .Where(face => ((Surface)face.GetSurface()).IsPlane()).ToList();
        if (shape == "intersect")
            return (Entity)faces.First(face => ((double[])face.Normal)[0] > 0.9);
        var top = faces.Where(face => ((double[])face.Normal)[2] > 0.9).OrderByDescending(face => face.GetArea()).First();
        if (shape is "edge" or "offsetedge" or "circle")
            return (Entity)((object[])top.GetEdges())[0];
        return (Entity)top;
    }

    private void Convert(ModelDoc2 active, string shape, Entity entity)
    {
        bool Made() => (((Sketch?)active.SketchManager.ActiveSketch)?.GetSketchSegments() as object[])?.Length > 0;
        bool Select()
        {
            active.ClearSelection2(true);
            return entity.Select4(false, null);
        }
        Probe.Require(Select(), "select what to convert");
        if (shape == "intersect")
            active.Sketch3DIntersections();
        else if (!shape.StartsWith("offset", StringComparison.Ordinal))
            Probe.Require(active.SketchManager.SketchUseEdge3(false, false), "convert it");
        else
        {
            // Which call offsets model geometry is not documented plainly: each is tried, and judged by what it made.
            var ways = new (string Name, Func<bool> Make)[]
            {
                ("SketchOffset2 chain", () => active.SketchManager.SketchOffset2(2 * Mm, false, true, 0, 0, true)),
                ("SketchOffset2 inward", () => active.SketchManager.SketchOffset2(-2 * Mm, false, true, 0, 0, true)),
                ("SketchOffset2 no dimension", () => active.SketchManager.SketchOffset2(2 * Mm, false, true, 0, 0, false)),
                ("SketchOffsetEntities2", () => active.SketchOffsetEntities2(2 * Mm, false, true)),
                ("SketchOffsetEdges", () => { active.SketchOffsetEdges(2 * Mm); return true; }),
                ("face edges selected", () =>
                {
                    active.ClearSelection2(true);
                    foreach (var edge in entity is Face2 face ? ((object[])face.GetEdges()).Cast<Entity>() : [entity])
                        _ = edge.Select4(true, null);
                    return active.SketchManager.SketchOffset2(2 * Mm, false, true, 0, 0, true);
                }),
                ("converted, then offset", () =>
                {
                    _ = active.SketchManager.SketchUseEdge3(false, false);
                    var segments = (object[])((Sketch)active.SketchManager.ActiveSketch).GetSketchSegments();
                    active.ClearSelection2(true);
                    foreach (var segment in segments.Cast<SketchSegment>())
                        _ = segment.Select4(true, null);
                    return active.SketchManager.SketchOffset2(2 * Mm, false, true, 0, 0, true);
                }),
            };
            foreach (var (way, make) in ways)
            {
                _ = Select();
                var answered = make();
                Say(shape, "offset-way", $"{way}: returned {answered}, made segments {Made()}");
                if (Made()) break;
            }
            Probe.Require(Made(), "offset it");
        }
        active.ClearSelection2(true);
    }

    private static void EditFollowerSketch(ModelDoc2 top, string? tag, ModelDoc2 part, string shape, string where, Action act)
    {
        void Edit(Func<bool> select)
        {
            top.ClearSelection2(true);
            Probe.Require(select(), "select the sketch");
            top.EditSketch();
            top.ClearSelection2(true);
            act();
            top.ClearSelection2(true);
            top.SketchManager.InsertSketch(true);
        }
        if (tag is null)
            Edit(() => SketchFeature(part, where).Select2(false, 0));
        else
        {
            var component = Component(top, tag + "-fol");
            InPart(top, component, () => Edit(() => ((Feature)component.FeatureByName(SketchName(where))).Select2(false, 0)));
        }
        top.ForceRebuild3(false);
    }

    private static void MoveSource(ISldWorks app, ModelDoc2 top, string? tag, string shape)
    {
        var part = tag is null ? top : (ModelDoc2)Component(top, tag + "-src").GetModelDoc2();
        if (tag is not null) Probe.Activate(app, Probe.Open(app, part.GetPathName()));
        part.ClearSelection2(true);
        var feature = (Feature)((PartDoc)part).FeatureByName("Sketch1") ?? throw new InvalidOperationException("No source sketch.");
        Probe.Require(feature.Select2(false, 0), "select the source sketch");
        part.EditSketch();
        var sketch = (Sketch)part.SketchManager.ActiveSketch;
        var points = ((object[])sketch.GetSketchPoints2()).Cast<SketchPoint>().Select(p => (Point: p, p.X, p.Y, p.Z)).ToList();
        if (shape == "circle")
        {
            var center = (SketchPoint)((SketchArc)((object[])sketch.GetSketchSegments())[0]).GetCenterPoint2();
            Probe.Require(center.SetCoords(center.X + 3 * Mm, center.Y, 0), "move the center");
        }
        else
        {
            var most = points.Max(p => p.X);
            foreach (var p in points.Where(p => p.X > most - 1e-9))
                Probe.Require(p.Point.SetCoords(p.X + 3 * Mm, p.Y, p.Z), "move a point");
        }
        part.SketchManager.InsertSketch(true);
        part.ForceRebuild3(false);
        if (tag is not null) Probe.Activate(app, top);
        top.ForceRebuild3(false);
    }

    private void Record(ISldWorks app, string name, string state, ModelDoc2 part, string tag)
    {
        var where = name.Split(':')[1];
        var dirty = part.GetSaveFlag();
        object? dump = null;
        try { dump = Dump(SketchFeature(part, where)); }
        catch (Exception error) { dump = error.ToString(); }
        foreach (var reader in readers)
        {
            var content = reader.Read(part, Path.GetFileName(part.GetPathName()));
            var hash = System.Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)))[..12];
            var key = name + reader.Label;
            if (state == "base") _first[key] = content;
            var text = content.StartsWith("REFUSED", StringComparison.Ordinal) ? content
                : $"{hash} {(content == _first.GetValueOrDefault(key) ? "same" : "DIFFERENT")}";
            File.AppendAllText(Path.Combine(probe.RunFolder, "content.txt"), $"== {name} {state} {reader.Label}\n{content}\n");
            File.AppendAllText(_results, JsonSerializer.Serialize(new { name, state, build = reader.Label, read = text, dirtyBefore = dirty, dirtyAfter = part.GetSaveFlag(), dump }) + "\n");
            Console.WriteLine($"{name} {state} {reader.Label} {(text.Length > 90 ? text[..90] : text)}");
        }
    }

    private static object Dump(Feature feature)
    {
        var sketch = (Sketch)feature.GetSpecificFeature2();
        var manager = sketch.RelationManager;
        var relations = (manager.GetRelations((int)swSketchRelationFilterType_e.swAll) as object[] ?? [])
            .Cast<SketchRelation>().Select(relation => new
            {
                type = relation.GetRelationType(),
                relation.Suppressed,
                count = relation.GetEntitiesCount(),
                entities = Each(() => relation.GetEntities()),
                types = Try(() => relation.GetEntitiesType()),
                definition = Each(() => relation.GetDefinitionEntities2()),
            }).ToArray();
        object? references = Try(() =>
        {
            feature.ListExternalFileReferences2(out var models, out var components, out var features, out var data, out var status,
                out var entities, out var featureComponents, out var option, out var configuration);
            return new
            {
                count = feature.ListExternalFileReferencesCount(),
                models = Leaves(models), components = Leaves(components), features = Leaves(features), data = Leaves(data),
                status, entities = Leaves(entities), featureComponents = Leaves(featureComponents), option, configuration,
            };
        });
        return new
        {
            segments = (sketch.GetSketchSegments() as object[] ?? []).Select(Describe).ToArray(),
            relations,
            references,
        };
    }

    private static object? Leaves(object? values) =>
        (values as System.Collections.IEnumerable)?.Cast<object?>().Select(v => v is string s ? Path.GetFileName(s) : v).ToArray() ?? values;

    private static object? Try(Func<object?> read)
    {
        try { return read(); }
        catch (Exception error) { return "threw " + error.GetType().Name + " " + error.Message; }
    }

    private static object? Each(Func<object?> read) => Try(() =>
        read() is { } values ? values is object[] array ? array.Select(Describe).ToArray() : values.GetType().Name : "null");

    private static object? Describe(object? entity) => Try(() =>
    {
        static string N(double v) => Math.Round(v * 1000, 4).ToString(System.Globalization.CultureInfo.InvariantCulture);
        static string At(SketchPoint p) => $"{N(p.X)},{N(p.Y)},{N(p.Z)}";
        var component = entity is Entity owner ? Try(() => ((Component2?)owner.GetComponent())?.Name2) : null;
        return entity switch
        {
            null => "null",
            Face2 face => $"face area={face.GetArea():R} box={string.Join(",", ((double[])face.GetBox()).Select(N))} component={component}",
            Edge edge => $"edge {string.Join(",", ((double[])edge.GetCurveParams2()).Take(6).Select(N))} component={component}",
            SketchPoint point => $"point {At(point)} id={string.Join("/", (int[])point.GetID())}",
            SketchLine line => $"line {At((SketchPoint)line.GetStartPoint2())} {At((SketchPoint)line.GetEndPoint2())} id={string.Join("/", (int[])((SketchSegment)entity).GetID())}",
            SketchArc arc => $"arc c={At((SketchPoint)arc.GetCenterPoint2())} r={N(arc.GetRadius())} id={string.Join("/", (int[])((SketchSegment)entity).GetID())}",
            SketchSegment segment => "segment " + segment.GetType(),
            Feature f => "feature " + f.GetTypeName2() + " " + f.Name,
            Vertex vertex => "vertex " + string.Join(",", ((double[])vertex.GetPoint()).Select(N)),
            _ => "other " + entity.GetType().Name,
        };
    });
}
