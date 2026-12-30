using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Spikes;
using SwAgent.Spikes.Spike11;

namespace SwAgent.Spikes.Spike13;

internal sealed partial class Experiments
{
    // Claims the untitled documents a call just made in the spike's own SolidWorks, so they can be closed afterwards.
    private static void ClaimUntitled(ISldWorks app)
    {
        foreach (var doc in (app.GetDocuments() as object[] ?? []).OfType<ModelDoc2>())
            if (doc.GetPathName().Length == 0)
                OwnDocuments.ClaimUntitled(app.GetProcessID(), doc.GetTitle());
    }

    private ModelDoc2 UntitledBox(ISldWorks app)
    {
        var doc = p.NewPart(app);
        Probe.Extrude(doc, Probe.Plane(doc, 0), sm => Probe.Rect(sm, 0, 0, 10, 10), 10 * Probe.Mm);
        doc.EditRebuild3();
        return doc;
    }

    private ModelDoc2 AnchoredAssembly(ISldWorks app, string folder, string prefix)
    {
        string anchor = Path.Combine(folder, prefix + "-anchor.SLDPRT");
        p.BoxPart(app, anchor, 20, 20, 10);
        var doc = p.NewAssembly(app);
        Probe.Add((AssemblyDoc)doc, anchor, 0, 0, 0);
        doc.EditRebuild3();
        Probe.SaveAs(doc, Path.Combine(folder, prefix + ".SLDASM"));
        return doc;
    }

    private static object References(ModelDoc2 doc) => new
    {
        title = doc.GetTitle(),
        path = doc.GetPathName(),
        visible = doc.Visible,
        externalReferences = Reads.Try(() => doc.Extension.ListExternalFileReferencesCount()),
        dependencies = Reads.Try(() => (doc.Extension.GetDependencies(false, false, false, true, false) as string[])?.Length ?? 0),
    };

    // Whether the product's rule would see that this component holds the part: the same object, or a path that is not complete.
    private static (bool Seen, object Row) Holds(ISldWorks app, Component2 component, ModelDoc2 part)
    {
        var model = component.GetModelDoc2() as ModelDoc2;
        string path = component.GetPathName() ?? "";
        bool same = model is not null && app.IsSame(model, part) == (int)swObjectEquality.swObjectSame;
        return (same || !Path.IsPathFullyQualified(path),
            new { component = component.Name2, suppression = component.GetSuppression2(), path, modelLoaded = model is not null, same });
    }

    private const string NotReached = " (state not reached)";

    // 1a: an unsaved part inside an open saved assembly, inserted by hand when the API refuses to.
    private async Task UnsavedPartInAssembly(bool hand)
    {
        string folder = Folder("1a");
        var names = await p.Run("1a.build", app =>
        {
            var assembly = AnchoredAssembly(app, folder, "holder");
            var part = UntitledBox(app);
            Probe.Activate(app, assembly);
            return (Assembly: assembly.GetPathName(), Part: part.GetTitle());
        });
        var viaApi = await p.Run("1a.api", app =>
        {
            var assembly = (AssemblyDoc)Loaded(app, names.Assembly);
            // AddComponent5 and 4 opened Save As in an earlier run (docs/spikes/09-assembly-edits.md, experiment 1); the other
            // insertion calls were not tried. A Save As is cancelled by the dialog watch.
            double[] placement = [1, 0, 0, 0, 1, 0, 0, 0, 1, 0.05, 0, 0, 1, 0, 0, 0];
            string[] noCoordinateSystem = [""];
            var attempts = new (string Call, Action Insert)[]
            {
                ("AddComponent5", () => assembly.AddComponent5(names.Part, 0, "", false, "", 0.05, 0, 0)),
                ("AddComponent4", () => assembly.AddComponent4(names.Part, "", 0.05, 0, 0)),
                ("AddComponent2", () => assembly.AddComponent2(names.Part, 0.05, 0, 0)),
                ("AddComponent", () => assembly.AddComponent(names.Part, 0.05, 0, 0)),
                ("AddComponents3", () => assembly.AddComponents3(new[] { names.Part },
                    placement, noCoordinateSystem)),
            };
            var tried = new List<object>();
            foreach (var (call, insert) in attempts)
            {
                var error = Reads.Try(() => { insert(); return null; });
                int count = assembly.GetComponentCount(false);
                tried.Add(new { call, error, components = count });
                if (count > 1)
                    break;
            }
            return new { tried, components = assembly.GetComponentCount(false) };
        });
        p.Log.Event("1a.api", viaApi);
        verdicts.Add("1a-api", "Can an API call insert an unsaved part into a saved assembly by its title?",
            viaApi.components > 1, viaApi);
        if (viaApi.components < 2 && hand)
        {
            p.Watch.CloseUnexpected = null;
            await UserPrompt.Step(p.Log, "1a",
                $"In the spike's SolidWorks, use Insert Components to put the open, unsaved part '{names.Part}' into the open " +
                "assembly 'holder'. Do not save anything.", askWhatYouSaw: true, p.Cancel);
            p.Watch.CloseUnexpected = TimeSpan.FromSeconds(20);
        }

        var states = await p.Run("1a.states", app =>
        {
            var doc = Loaded(app, names.Assembly);
            var part = Docs.Find(app, names.Part) ?? throw new InvalidOperationException("The unsaved part is gone.");
            var component = Reads.Components(doc).Find(c => !(c.GetPathName() ?? "").EndsWith("holder-anchor.SLDPRT",
                StringComparison.OrdinalIgnoreCase));
            var rows = new List<(string State, bool Seen, object Row)>();
            // A part that was saved during the hand step is no longer the case asked about.
            if (component is null || part.GetPathName().Length != 0)
                return rows;
            string name = component.Name2;
            foreach (var (label, state) in new[] { ("resolved", Resolved), ("lightweight", Lightweight), ("suppressed", Suppressed) })
            {
                int result = Reads.Component(doc, name).SetSuppression2(state);
                Probe.Collect();
                int now = Reads.Component(doc, name).GetSuppression2();
                var (seen, row) = Holds(app, Reads.Component(doc, name), part);
                rows.Add((InState(now, state) ? label : label + NotReached, seen, new { result, now, row, part = References(part) }));
            }
            Reads.Component(doc, name).SetSuppression2(Resolved);
            Probe.SaveAs(part, Path.Combine(folder, "saved-later.SLDPRT"));
            var (after, saved) = Holds(app, Reads.Component(doc, name), part);
            rows.Add(("after the part was saved", after, saved));
            return rows;
        });
        const string question = "Is an unsaved part held by a saved assembly visible to the walk (same object or incomplete path)";
        if (states.Count == 0)
            verdicts.Add("1a", question + "?", "unknown",
                new { viaApi, note = "Not inserted, or saved during the hand step. Run with --only 1a --hand." });
        else
            foreach (var (label, seen, row) in states.Where(s => s.State != "after the part was saved"))
                verdicts.Add("1a", $"{question}, component {label}?",
                    label.EndsWith(NotReached, StringComparison.Ordinal) ? "unknown" : seen ? "yes" : "no",
                    new { viaApi, row, all = states.Select(s => s.Row) });
    }

    // 1b: a virtual part, opened in its own window.
    private async Task VirtualPart()
    {
        string folder = Folder("1b");
        var result = await p.Run("1b.run", app =>
        {
            var doc = AnchoredAssembly(app, folder, "virtual");
            var assembly = (AssemblyDoc)doc;
            // InsertNewVirtualPart returned status 6 and no component here, so a saved part is inserted and made virtual.
            string source = Path.Combine(folder, "to-virtual.SLDPRT");
            p.BoxPart(app, source, 5, 5, 5);
            Probe.Activate(app, doc);
            var component = Probe.Add(assembly, source, 40, 0, 0);
            bool status = component.MakeVirtual2(false);
            doc.EditRebuild3();
            app.CloseDoc(source);
            ClaimUntitled(app);
            var model = component.GetModelDoc2() as ModelDoc2
                ?? throw new InvalidOperationException($"MakeVirtual2 left no model ({status}).");
            var hidden = References(model);
            Probe.Activate(app, model);
            ClaimUntitled(app);
            var (seen, row) = Holds(app, component, model);
            return new { status, hidden, windowed = References(model), emptyPath = model.GetPathName().Length == 0, seen, row };
        });
        verdicts.Add("1b", "Does a virtual part in its own window have an empty path (and so look untitled)?", result.emptyPath, result);
        verdicts.Add("1b", "Does the walk see that the assembly holds it (same object or incomplete path)?", result.seen, result);
    }

    // 1c: a suppressed component in folder A, then a new part of the same file name first saved in folder B.
    private async Task SameNameElsewhere()
    {
        string a = Path.Combine(Folder("1c-a"), "twin.SLDPRT");
        string b = Path.Combine(Folder("1c-b"), "twin.SLDPRT");
        string top = Path.Combine(Folder("1c-a"), "twin-holder.SLDASM");
        var result = await p.Run("1c.run", app =>
        {
            p.BoxPart(app, a, 10, 10, 10);
            var doc = p.NewAssembly(app);
            var name = Probe.Add((AssemblyDoc)doc, a, 0, 0, 0).Name2;
            Probe.Require(Reads.Component(doc, name).SetSuppression2(Suppressed) == (int)swSuppressionError_e.swSuppressionChangeOk,
                "suppress the component");
            Probe.SaveAs(doc, top);
            Probe.CloseAllOwn(app, p.Log);
            var assembly = Probe.Open(app, top);
            var other = p.NewPart(app);
            Probe.Extrude(other, Probe.Plane(other, 0), sm => Probe.Circle(sm, 0, 0, 5), 10 * Probe.Mm);
            string? refused = null;
            try { Probe.SaveAs(other, b); }
            catch (InvalidOperationException ex) { refused = ex.Message; }
            Probe.Activate(app, assembly);
            int changed = Reads.Component(assembly, name).SetSuppression2(Resolved);
            assembly.EditRebuild3();
            var component = Reads.Component(assembly, name);
            var model = component.GetModelDoc2() as ModelDoc2;
            return new
            {
                refused,
                changed,
                suppression = component.GetSuppression2(),
                componentPath = component.GetPathName(),
                modelPath = model?.GetPathName(),
                documents = Probe.Docs(app),
            };
        });
        verdicts.Add("1c", "Did unsuppressing take the new file of the same name in the other folder?",
            result.refused is not null || result.modelPath is null ? "unknown" :
                string.Equals(result.modelPath, b, StringComparison.OrdinalIgnoreCase) ? "yes" : "no", result);
    }

    // 1, in-context: a saved part edited inside the assembly, with geometry converted from another component.
    private async Task InContext()
    {
        string folder = Folder("1in-context");
        var result = await p.Run("1context.run", app =>
        {
            var doc = AnchoredAssembly(app, folder, "context");
            var assembly = (AssemblyDoc)doc;
            string edited = Path.Combine(folder, "context-edited.SLDPRT");
            p.BoxPart(app, edited, 8, 8, 8);
            Probe.Activate(app, doc);
            var second = Probe.Add(assembly, edited, 60, 0, 0);
            doc.EditRebuild3();
            var first = Reads.Components(doc).Find(c => c.Name2 != second.Name2)!;
            var face = Face(first, surface => surface.IsPlane());
            doc.ClearSelection2(true);
            Probe.Require(second.Select4(false, null, false), "select the component to edit");
            int information = 0;
            int status = assembly.EditPart2(true, false, ref information);
            doc.ClearSelection2(true);
            Select(doc, face, append: false);
            var sketches = doc.SketchManager;
            sketches.InsertSketch(true);
            Select(doc, face, append: false);
            bool converted = sketches.SketchUseEdge3(false, false);
            sketches.InsertSketch(true);
            assembly.EditAssembly();
            doc.EditRebuild3();
            var model = (ModelDoc2)second.GetModelDoc2();
            return new { status, information, converted, part = References(model), count = model.Extension.ListExternalFileReferencesCount() };
        });
        verdicts.Add("1in-context", "Does a part edited in context report external file references?",
            !result.converted ? "unknown" : result.count > 0 ? "yes" : "no", result);
    }

    // 1, derived: an unsaved part derived from a saved one, and a part derived from an unsaved one.
    private async Task Derived()
    {
        string folder = Folder("1derived");
        var result = await p.Run("1derived.run", app =>
        {
            string basePath = Path.Combine(folder, "derived-base.SLDPRT");
            p.BoxPart(app, basePath, 10, 10, 10);
            var fromSaved = p.NewPart(app);
            bool made = ((PartDoc)fromSaved).InsertPart2(basePath, (int)swInsertPartOptions_e.swInsertPartImportSolids) is not null;
            var unsaved = UntitledBox(app);
            var fromUnsaved = p.NewPart(app);
            var reverse = Reads.Try(() => ((PartDoc)fromUnsaved).InsertPart2(unsaved.GetTitle(),
                (int)swInsertPartOptions_e.swInsertPartImportSolids) is not null);
            return new
            {
                made,
                derived = References(fromSaved),
                count = fromSaved.Extension.ListExternalFileReferencesCount(),
                reverse,
                unsavedBase = References(unsaved),
                fromUnsaved = References(fromUnsaved),
            };
        });
        verdicts.Add("1derived", "Does an unsaved part derived from a saved part report external references?",
            !result.made ? "unknown" : result.count > 0 ? "yes" : "no", result);
        verdicts.Add("1derived", "Can the API derive a part from an unsaved part?",
            result.reverse is bool reversed ? reversed ? "yes" : "no" : "unknown", result);
    }

    // 1, mirrored: the same two directions with a mirrored part.
    private async Task Mirrored()
    {
        string folder = Folder("1mirrored");
        foreach (bool savedBase in new[] { true, false })
        {
            string label = savedBase ? "saved" : "unsaved";
            var result = await p.Run("1mirrored.run", app =>
            {
                var source = UntitledBox(app);
                if (savedBase)
                    Probe.SaveAs(source, Path.Combine(folder, "mirror-base.SLDPRT"));
                Probe.Activate(app, source);
                source.ClearSelection2(true);
                Probe.Require(Probe.Plane(source, 0).Select2(false, 0), "select the mirror plane");
                var feature = ((PartDoc)source).MirrorPart2(false, (int)swInsertPartOptions_e.swInsertPartImportSolids, out var mirrored);
                ClaimUntitled(app);
                return new
                {
                    madeFeature = feature is not null,
                    made = mirrored is not null,
                    mirrored = mirrored is null ? null : References(mirrored),
                    count = mirrored?.Extension.ListExternalFileReferencesCount(),
                    source = References(source),
                };
            });
            verdicts.Add("1mirrored", $"Does the API mirror a part from a {label} base?", result.made, result);
            if (result.made)
                verdicts.Add("1mirrored", $"Does the part mirrored from a {label} base report external references?",
                    result.count > 0, result);
            await p.Run("1mirrored.close", app => Probe.CloseAllOwn(app, p.Log));
        }
    }

    // 1d: does a file's dependency list name a part inside a sub-assembly that is suppressed or lightweight in the top assembly?
    private async Task UnloadedDependencies()
    {
        string folder = Folder("1d");
        var result = await p.Run("1d.run", app =>
        {
            string part = Path.Combine(folder, "deep.SLDPRT");
            string sub = Path.Combine(folder, "deep-sub.SLDASM");
            string quiet = Path.Combine(folder, "deep-suppressed.SLDASM");
            string light = Path.Combine(folder, "deep-lightweight.SLDASM");
            p.BoxPart(app, part, 10, 10, 10);
            var below = p.NewAssembly(app);
            Probe.Add((AssemblyDoc)below, part, 0, 0, 0);
            Probe.SaveAs(below, sub);
            var states = new List<object>();
            var found = new List<bool>();
            bool set = true;
            bool[] bothWays = [true, false];
            foreach (var (path, state) in new[] { (quiet, Suppressed), (light, Lightweight) })
            {
                var top = p.NewAssembly(app);
                var component = Probe.Add((AssemblyDoc)top, sub, 0, 0, 0);
                int changed = component.SetSuppression2(state);
                set &= InState(component.GetSuppression2(), state);
                Probe.SaveAs(top, path);
                foreach (bool traverse in bothWays)
                {
                    var listed = app.GetDocumentDependencies2(path, traverse, false, false) as string[] ?? [];
                    bool names = listed.Contains(part, StringComparer.OrdinalIgnoreCase);
                    found.Add(names);
                    states.Add(new { state, changed, traverse, names, listed });
                }
            }
            return new { set, found, states };
        });
        verdicts.Add("1d", "With traversal, is the part below the suppressed and below the lightweight sub-assembly listed?",
            !result.set ? "unknown" : result.found[0] && result.found[2] ? "yes" : "no", result);
    }
}
