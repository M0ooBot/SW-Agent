using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Spikes;
using SwAgent.Spikes.Spike11;

namespace SwAgent.Spikes.Spike13;

internal sealed partial class Experiments
{
    private const int Suppressed = (int)swComponentSuppressionState_e.swComponentSuppressed;
    private const int Lightweight = (int)swComponentSuppressionState_e.swComponentLightweight;
    private const int Resolved = (int)swComponentSuppressionState_e.swComponentResolved;

    // What a component reads after SetSuppression2: resolved and lightweight each have a fuller form.
    private static bool InState(int reads, int wanted) => reads == wanted ||
        wanted == Resolved && reads == (int)swComponentSuppressionState_e.swComponentFullyResolved ||
        wanted == Lightweight && reads == (int)swComponentSuppressionState_e.swComponentFullyLightweight;

    // Two cylinders in an assembly, the first fixed: concentric and distance between them, coincident with an assembly plane.
    private (string A, string B, string Assembly) BuildMated(ISldWorks app, string folder)
    {
        string a = Path.Combine(folder, "mate-a.SLDPRT");
        string b = Path.Combine(folder, "mate-b.SLDPRT");
        string top = Path.Combine(folder, "mated.SLDASM");
        var partA = p.CylinderPart(app, a, 10, 10);
        var partB = p.CylinderPart(app, b, 5, 30);
        string front = Probe.Plane(partA, 0).Name;
        string middle = Probe.Plane(partB, 1).Name;
        var doc = p.NewAssembly(app);
        var assembly = (AssemblyDoc)doc;
        var first = Probe.Add(assembly, a, 0, 0, 0);
        var second = Probe.Add(assembly, b, 40, 0, 5);
        doc.EditRebuild3();
        Mate(doc, swMateType_e.swMateCONCENTRIC, 0, CylinderFace(first), CylinderFace(second));
        Mate(doc, swMateType_e.swMateDISTANCE, 0.025, PlaneOf(first, front), PlaneOf(second, front));
        Mate(doc, swMateType_e.swMateCOINCIDENT, 0, PlaneOf(second, middle), Probe.Plane(doc, 1));
        doc.EditRebuild3();
        Probe.SaveAs(doc, top);
        return (a, b, top);
    }

    private static Feature PlaneOf(Component2 component, string name) =>
        component.FeatureByName(name) as Feature ?? throw new InvalidOperationException($"{component.Name2} has no {name}.");

    private static Face2 Face(Component2 component, Func<Surface, bool> wanted)
    {
        var bodies = component.GetBodies3((int)swBodyType_e.swSolidBody, out _) as object[] ?? [];
        foreach (var body in bodies.OfType<Body2>())
            foreach (var face in (body.GetFaces() as object[] ?? []).OfType<Face2>())
                if (face.GetSurface() is Surface surface && wanted(surface))
                    return face;
        throw new InvalidOperationException($"No wanted face on {component.Name2}.");
    }

    private static Face2 CylinderFace(Component2 component) => Face(component, surface => surface.IsCylinder());

    private static void Select(ModelDoc2 doc, object item, bool append)
    {
        var manager = (SelectionMgr)doc.SelectionManager;
        var data = (SelectData)manager.CreateSelectData();
        data.Mark = 1;
        bool selected = item is Feature feature ? feature.Select2(append, 1) : ((Entity)item).Select4(append, data);
        Probe.Require(selected, "select a mate or sketch reference");
    }

    private static void Mate(ModelDoc2 doc, swMateType_e type, double distance, object left, object right)
    {
        doc.ClearSelection2(true);
        Select(doc, left, append: false);
        Select(doc, right, append: true);
        var mate = ((AssemblyDoc)doc).AddMate5((int)type, (int)swMateAlign_e.swMateAlignCLOSEST, false,
            distance, distance, distance, 0, 0, 0, 0, 0, false, false, 0, out int status);
        doc.ClearSelection2(true);
        if (mate is null || status != (int)swAddMateError_e.swAddMateError_NoError)
            throw new InvalidOperationException($"AddMate5 {type} returned {(swAddMateError_e)status}.");
    }

    private static ModelDoc2 Loaded(ISldWorks app, string path) =>
        app.GetOpenDocumentByName(path) as ModelDoc2 ?? throw new InvalidOperationException($"{path} is not open.");

    private sealed record MateState(string[] Names, List<object> Rows, List<object> Resolutions, List<object> Components,
        Dictionary<string, string> Assembly)
    {
        public bool Reached { get; init; }
    }

    // 3a: what SolidWorks reports for the mates of a suppressed component.
    private async Task MatesOfSuppressed()
    {
        string folder = Folder("3a");
        var files = await p.Run("3a.build", app =>
        {
            var built = BuildMated(app, folder);
            Probe.CloseAllOwn(app, p.Log);
            return built;
        });
        var identities = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        string name = "";
        var before = await p.Run("3a.before", app =>
        {
            var doc = Probe.Open(app, files.Assembly);
            Probe.Activate(app, doc);
            doc.EditRebuild3();
            foreach (var mate in Reads.MateFeatures(doc))
                identities.Add(mate.Name, Reads.Identity(doc, mate));
            name = Reads.Components(doc).Find(c => string.Equals(c.GetPathName(), files.B, StringComparison.OrdinalIgnoreCase))!.Name2;
            return ReadMates(doc, identities);
        });
        p.Log.Event("3a.before", before);
        Task<MateState> Change(string step, int state) => p.Run(step, app =>
        {
            var doc = Loaded(app, files.Assembly);
            int result = Reads.Component(doc, name).SetSuppression2(state);
            doc.EditRebuild3();
            Probe.Collect();
            int reads = Reads.Component(doc, name).GetSuppression2();
            p.Log.Event(step + ".set", new { name, state, result, reads });
            return ReadMates(doc, identities) with { Reached = InState(reads, state) };
        });
        var suppressed = await Change("3a.suppressed", Suppressed);
        p.Log.Event("3a.suppressed", suppressed);
        var after = await Change("3a.unsuppressed", Resolved);
        p.Log.Event("3a.after", after);
        if (!suppressed.Reached)
        {
            foreach (string question in new[]
            {
                "Are all mates still listed, by the same names, while a mated component is suppressed?",
                "Does every mate's stored identity resolve with status 0 while the component is suppressed?",
                "Is at least one mate end unresolved while the component is suppressed?",
                "Does every unresolved end name a component that is suppressed?",
                "After unsuppressing, is everything read equal to before?",
            })
                verdicts.Add("3a", question, "unknown", new { note = "The component did not become suppressed.", suppressed });
            return;
        }

        var endsOfSuppressed = suppressed.Rows.Select(Reads.Json).ToArray();
        verdicts.Add("3a", "Are all mates still listed, by the same names, while a mated component is suppressed?",
            suppressed.Names.SequenceEqual(before.Names, StringComparer.Ordinal), new { before = before.Names, suppressed = suppressed.Names });
        verdicts.Add("3a", "Does every mate's stored identity resolve with status 0 while the component is suppressed?",
            suppressed.Resolutions.Select(Reads.Json).SequenceEqual(before.Resolutions.Select(Reads.Json)),
            new { before = before.Resolutions, suppressed = suppressed.Resolutions });
        var unresolved = await p.Run("3a.owners", app =>
        {
            var doc = Loaded(app, files.Assembly);
            Reads.Component(doc, name).SetSuppression2(Suppressed);
            doc.EditRebuild3();
            var found = new List<(string Mate, int End, string? Owner, bool OwnerSuppressed)>();
            foreach (var feature in Reads.MateFeatures(doc))
            {
                if (feature.GetSpecificFeature2() is not Mate2 mate) continue;
                for (int i = 0; i < mate.GetMateEntityCount(); i++)
                {
                    var end = mate.MateEntity(i);
                    var owner = end?.ReferenceComponent;
                    bool readable;
                    try { readable = end?.Reference is not null; }
                    catch (System.Runtime.InteropServices.COMException) { readable = false; }
                    if (!readable)
                        found.Add((feature.Name, i, owner?.Name2, owner?.GetSuppression2() == Suppressed));
                }
            }
            Reads.Component(doc, name).SetSuppression2(Resolved);
            doc.EditRebuild3();
            return found.Select(e => new { mate = e.Mate, end = e.End, owner = e.Owner, ownerSuppressed = e.OwnerSuppressed }).ToList();
        });
        verdicts.Add("3a", "Is at least one mate end unresolved while the component is suppressed?", unresolved.Count != 0, endsOfSuppressed);
        verdicts.Add("3a", "Does every unresolved end name a component that is suppressed?",
            unresolved.Count == 0 ? "unknown" : unresolved.TrueForAll(e => e.ownerSuppressed) ? "yes" : "no", unresolved);
        var changed = Reads.Differences(before.Assembly, after.Assembly);
        verdicts.Add("3a", "After unsuppressing, is everything read equal to before?",
            !after.Reached ? "unknown" : changed.Length == 0 ? "yes" : "no",
            new { changed, before = before.Rows, after = after.Rows });
    }

    private static MateState ReadMates(ModelDoc2 doc, Dictionary<string, byte[]> identities)
    {
        var mates = Reads.MateFeatures(doc);
        return new([.. mates.Select(f => f.Name)], [.. mates.Select(f => Reads.MateRow(doc, f))],
            [.. identities.Select(pair =>
            {
                var (status, found) = Reads.Resolve(doc, pair.Value);
                return (object)new { mate = pair.Key, status, found };
            })],
            [.. Reads.Components(doc).Select(Reads.ComponentRow)], Reads.Assembly(doc));
    }

    // 3b: what happens to a part's document, and to its unsaved changes, when its only occurrence is suppressed.
    private async Task SuppressOnlyOccurrence()
    {
        string folder = Folder("3b");
        foreach (var (dirty, window) in new[] { (false, false), (true, false), (false, true), (true, true) })
        {
            string variant = (dirty ? "dirty" : "clean") + (window ? "-window" : "-hidden");
            string part = Path.Combine(folder, $"only-{variant}.SLDPRT");
            string other = Path.Combine(folder, $"other-{variant}.SLDPRT");
            string top = Path.Combine(folder, $"only-{variant}.SLDASM");
            string name = await p.Run("3b.build", app =>
            {
                p.BoxPart(app, other, 20, 20, 10);
                p.BoxPart(app, part, 10, 10, 10);
                var doc = p.NewAssembly(app);
                Probe.Add((AssemblyDoc)doc, other, 0, 0, 0);
                Probe.Add((AssemblyDoc)doc, part, 40, 0, 0);
                doc.EditRebuild3();
                Probe.SaveAs(doc, top);
                Probe.CloseAllOwn(app, p.Log);
                var opened = Probe.Open(app, top);
                Probe.Activate(app, opened);
                return Reads.Components(opened).Find(c => string.Equals(c.GetPathName(), part, StringComparison.OrdinalIgnoreCase))!.Name2;
            });
            var before = await p.Run("3b.prepare", app =>
            {
                var doc = Loaded(app, top);
                var model = (ModelDoc2)Reads.Component(doc, name).GetModelDoc2();
                if (dirty)
                {
                    ModelEdits.SetCustomProperty(model, "SpikeMark", "unsaved");
                    var dimension = Reads.Features(model).Select(f => f.GetFirstDisplayDimension() as DisplayDimension)
                        .First(d => d is not null)!.GetDimension2(0);
                    dimension.SetSystemValue3(dimension.SystemValue + 0.001,
                        (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null);
                    model.EditRebuild3();
                }
                if (window)
                {
                    Probe.Activate(app, Probe.Open(app, part));
                    Probe.Activate(app, doc);
                }
                var state = PartState(model);
                Probe.Collect();
                return new { state, documents = Probe.Docs(app) };
            });
            var suppressed = await p.Run("3b.suppress", app =>
            {
                var doc = Loaded(app, top);
                int result = Reads.Component(doc, name).SetSuppression2(Suppressed);
                doc.EditRebuild3();
                Probe.Collect();
                var model = app.GetOpenDocumentByName(part) as ModelDoc2;
                return new
                {
                    result,
                    reads = Reads.Component(doc, name).GetSuppression2(),
                    open = model is not null,
                    state = model is null ? null : PartState(model),
                    documents = Probe.Docs(app),
                };
            });
            var after = await p.Run("3b.unsuppress", app =>
            {
                var doc = Loaded(app, top);
                int result = Reads.Component(doc, name).SetSuppression2(Resolved);
                doc.EditRebuild3();
                Probe.Collect();
                var model = Reads.Component(doc, name).GetModelDoc2() as ModelDoc2;
                return new { result, state = model is null ? null : PartState(model), documents = Probe.Docs(app) };
            });
            var evidence = new { variant, before, suppressed, after };
            verdicts.Add("3b", $"{variant}: is the part's document still open after suppressing its only occurrence?",
                suppressed.reads == Suppressed ? suppressed.open ? "yes" : "no" : "unknown", evidence);
            if (dirty)
                verdicts.Add("3b", $"{variant}: are the unsaved changes still there after unsuppressing?",
                    before.state is not { Mark: "unsaved", Dirty: true } || suppressed.reads != Suppressed ? "unknown" :
                        after.state is not null && Reads.Json(after.state) == Reads.Json(before.state) ? "yes" : "no", evidence);
            await p.Run("3b.close", app => Probe.CloseAllOwn(app, p.Log));
        }
    }

    private sealed record PartRow(string? Mark, List<double> Dimensions, bool Dirty);

    private static PartRow PartState(ModelDoc2 model) => new(ModelReads.CustomProperty(model, "SpikeMark"),
        Reads.Features(model).SelectMany(Reads.Dimensions).ToList(), model.GetSaveFlag());

    // 3d: does anything but the update stamp move while a private copy of a freshly opened assembly is made?
    private async Task StampDuringCapture()
    {
        foreach (string state in new[] { "fresh", "rebuilt", "created" })
        {
            string folder = Folder("3d-" + state);
            string top = await p.Run("3d.build", app =>
            {
                var files = BuildMated(app, folder);
                if (state != "created")
                {
                    Probe.CloseAllOwn(app, p.Log);
                    var opened = Probe.Open(app, files.Assembly);
                    Probe.Activate(app, opened);
                    if (state == "rebuilt")
                        opened.ForceRebuild3(false);
                }
                return files.Assembly;
            });
            var steps = new List<(string Step, int Stamp, bool Dirty, string[] Changed)>();
            await p.Run("3d.capture", app =>
            {
                var doc = Loaded(app, top);
                var last = (Stamp: doc.GetUpdateStamp(), Dirty: doc.GetSaveFlag());
                steps.Add(("start", last.Stamp, last.Dirty, []));
                var content = Reads.Assembly(doc);
                void Note(string step)
                {
                    // The stamp and flag are taken before and after the content read, which itself may move them.
                    int stamp = doc.GetUpdateStamp();
                    bool dirtyNow = doc.GetSaveFlag();
                    var now = Reads.Assembly(doc);
                    steps.Add((step, stamp, dirtyNow, Reads.Differences(content, now)));
                    steps.Add((step + " (after reading)", doc.GetUpdateStamp(), doc.GetSaveFlag(), []));
                    content = now;
                }
                Note("first read");
                for (int round = 1; round <= 2; round++)
                {
                    string copy = Path.Combine(folder, $"copy-{round}.SLDASM");
                    Probe.SaveAs(doc, copy, swSaveAsOptions_e.swSaveAsOptions_Copy | swSaveAsOptions_e.swSaveAsOptions_Silent);
                    Note($"save copy {round}");
                    var reopened = OpenHidden(app, copy);
                    Note($"open copy {round}");
                    _ = Reads.Assembly(reopened);
                    Note($"read copy {round}");
                    app.QuitDoc(reopened.GetTitle());
                    Note($"close copy {round}");
                }
            });
            var rows = steps.Select(s => new { step = s.Step, stamp = s.Stamp, dirty = s.Dirty, changed = s.Changed }).ToList();
            verdicts.Add("3d", $"{state}: did the update stamp move during the capture steps?",
                steps.Exists(s => s.Stamp != steps[0].Stamp), rows);
            verdicts.Add("3d", $"{state}: did anything else read (content or save flag) change during the capture steps?",
                steps.Exists(s => s.Changed.Length != 0 || s.Dirty != steps[0].Dirty), rows);
            await p.Run("3d.close", app => Probe.CloseAllOwn(app, p.Log));
        }
    }

    private static ModelDoc2 OpenHidden(ISldWorks app, string path)
    {
        int type = Probe.TypeOf(path);
        bool visible = app.GetDocumentVisible(type);
        app.DocumentVisible(false, type);
        try
        {
            return Probe.Open(app, path, swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_ReadOnly);
        }
        finally { app.DocumentVisible(visible, type); }
    }
}
