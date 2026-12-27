using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Spikes.Spike11;

namespace SwAgent.Spikes.Spike12;

/// <summary>
/// An assembly closer to real work than the others: concentric, coincident, distance and angle mates, a flexible subassembly,
/// two parts made in the context of others, and a linked equation between two components.
/// </summary>
internal sealed partial class Fixtures12
{
    private void Mated(Probe p, ISldWorks app)
    {
        Part(p, app, "mbase", 60, 40, 10);
        Cylinder(p, app, "mpin", 4, 30);
        Box(p, app, "mblock", 20, 20, 14);
        Box(p, app, "mtilt", 20, 20, 6);
        Box(p, app, "mfree", 12, 12, 12);
        Box(p, app, "mfa", 10, 10, 10);
        Box(p, app, "mfb", 10, 10, 8);
        foreach (var name in new[] { "mfollow", "mfollow2", "mfollow3" })
            Probe.SaveAs(p.NewPart(app), PathOf(name));
        CloseAll(app, p.Log);
        Flexible(p, app);

        var asm = p.NewAssembly(app);
        var assembly = (AssemblyDoc)asm;
        var components = new Dictionary<string, Component2>();
        foreach (var (file, x, z) in new[]
                 {
                     ("mbase", 0.0, 0.0), ("mpin", 0.0, 60.0), ("mblock", 120.0, 0.0), ("mtilt", 200.0, 0.0), ("mfree", 280.0, 0.0),
                     ("mflex", 340.0, 0.0), ("mfollow", 0.0, 0.0), ("mfollow2", 0.0, 0.0), ("mfollow3", 0.0, 0.0),
                 })
        {
            Probe.Open(app, PathOf(file));
            Probe.Activate(app, asm);
            components[file] = Probe.Add(assembly, PathOf(file), x, 0, z);
        }
        asm.EditRebuild3();

        Mate(asm, swMateType_e.swMateCONCENTRIC, "SpikeConcentric", 0, 0,
            Cylindrical(components["mbase"]), Cylindrical(components["mpin"]));
        Mate(asm, swMateType_e.swMateCOINCIDENT, "SpikeCoincident", 0, 0, Plane(components["mbase"], "Front Plane"), Plane(components["mpin"], "Front Plane"));
        Mate(asm, swMateType_e.swMateDISTANCE, "SpikeDistance", 0.12, 0, Plane(components["mbase"], "Right Plane"), Plane(components["mblock"], "Right Plane"));
        Mate(asm, swMateType_e.swMateANGLE, "SpikeAngle", 0, 0.5, Plane(components["mbase"], "Right Plane"), Plane(components["mtilt"], "Right Plane"));
        Mate(asm, swMateType_e.swMateDISTANCE, "SpikeFree", 0.06, 0, Plane(components["mbase"], "Top Plane"), Plane(components["mfree"], "Top Plane"));

        asm.ClearSelection2(true);
        Probe.Require(components["mflex"].Select4(false, null, false), "select the subassembly");
        Probe.Require(assembly.CompConfigProperties5((int)swComponentSuppressionState_e.swComponentFullyResolved,
            (int)swComponentSolvingOption_e.swComponentFlexibleSolving, true, false, "", false, false), "make the subassembly flexible");
        Probe.Require(components["mflex"].Solving == (int)swComponentSolvingOption_e.swComponentFlexibleSolving, "see the subassembly flexible");

        // A reference out of a part's context needs the assembly to have a file.
        Probe.SaveAs(asm, PathOf("mated"));
        InContext(asm, components["mfollow"], Face(components["mbase"], largest: true));
        InContext(asm, components["mfollow2"], Face(components["mblock"], largest: true));
        // The smallest reference there is: one converted edge, the circle on top of the other part's boss.
        InContext(asm, components["mfollow3"], (Entity)((object[])((Face2)Face(components["mbase"], largest: false)).GetEdges())[0]);
        LinkedEquation(p, app, asm);

        asm.EditRebuild3();
        foreach (var model in Observer.Documents(app).Where(m => m.GetSaveFlag() && m.GetPathName().Length > 0))
        {
            int errors = 0, warnings = 0;
            Probe.Require(model.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings), $"save {model.GetTitle()} (errors {errors})");
        }
        CloseAll(app, p.Log);
    }

    private void Box(Probe p, ISldWorks app, string name, double w, double h, double d)
    {
        var doc = p.NewPart(app);
        Probe.Extrude(doc, Probe.Plane(doc, 0), sm => Probe.Rect(sm, 0, 0, w, h), d * Probe.Mm);
        Probe.SaveAs(doc, PathOf(name));
    }

    private void Cylinder(Probe p, ISldWorks app, string name, double radius, double length)
    {
        var doc = p.NewPart(app);
        Probe.Extrude(doc, Probe.Plane(doc, 0), sm => Probe.Circle(sm, 0, 0, radius), length * Probe.Mm);
        Probe.SaveAs(doc, PathOf(name));
    }

    /// <summary>Two boxes held by one coincident mate, so the subassembly can still move when it is made flexible.</summary>
    private void Flexible(Probe p, ISldWorks app)
    {
        var asm = p.NewAssembly(app);
        var components = new List<Component2>();
        foreach (var (file, x) in new[] { ("mfa", 0.0), ("mfb", 30.0) })
        {
            Probe.Open(app, PathOf(file));
            Probe.Activate(app, asm);
            components.Add(Probe.Add((AssemblyDoc)asm, PathOf(file), x, 0, 0));
        }
        asm.EditRebuild3();
        Mate(asm, swMateType_e.swMateCOINCIDENT, "SpikeSlide", 0, 0, Plane(components[0], "Front Plane"), Plane(components[1], "Front Plane"));
        asm.EditRebuild3();
        Probe.SaveAs(asm, PathOf("mflex"));
        CloseAll(app, p.Log);
    }

    private static Func<bool, bool> Plane(Component2 component, string name) =>
        append => ((Feature)component.FeatureByName(name)).Select2(append, 1);

    private static Func<bool, bool> Cylindrical(Component2 component) => append =>
    {
        var face = Faces(component).First(f => ((Surface)f.GetSurface()).IsCylinder());
        var data = (SelectData?)null;
        return ((Entity)face).Select4(append, data);
    };

    private static IEnumerable<Face2> Faces(Component2 component) =>
        ((object[])component.GetBodies3((int)swBodyType_e.swSolidBody, out _)).Cast<Body2>()
            .SelectMany(body => ((object[])body.GetFaces()).Cast<Face2>());

    private static void Mate(ModelDoc2 asm, swMateType_e type, string name, double distance, double angle,
        Func<bool, bool> first, Func<bool, bool> second)
    {
        asm.ClearSelection2(true);
        Probe.Require(first(false) && second(true), $"select for {name}");
        var mate = ((AssemblyDoc)asm).AddMate5((int)type, (int)swMateAlign_e.swMateAlignCLOSEST, false, distance, distance, distance,
            0, 0, angle, angle, angle, false, false, 0, out var error);
        Probe.Require(mate is not null, $"add {name} (error {error})");
        ((Feature)mate!).Name = name;
        asm.ClearSelection2(true);
        asm.EditRebuild3();
    }

    /// <summary>The largest or the smallest of a component's flat faces that look along +Z.</summary>
    private static Entity Face(Component2 component, bool largest)
    {
        var faces = Faces(component).Where(f => ((Surface)f.GetSurface()).IsPlane() && ((double[])f.Normal)[2] > 0.9)
            .OrderBy(f => f.GetArea()).ToList();
        return (Entity)(largest ? faces[^1] : faces[0]);
    }

    /// <summary>The follower's feature is converted from a face or an edge of another component: an external reference.</summary>
    private static void InContext(ModelDoc2 asm, Component2 follower, Entity source)
    {
        var assembly = (AssemblyDoc)asm;
        asm.ClearSelection2(true);
        Probe.Require(follower.Select4(false, null, false), "select the follower");
        var information = 0;
        var edit = assembly.EditPart2(true, false, ref information);
        Probe.Require(edit == (int)swEditPartCommandStatus_e.swEditPartSuccessful, $"edit the follower (status {edit}, information {information})");
        try
        {
            asm.ClearSelection2(true);
            Probe.Require(((Feature)follower.FeatureByName("Front Plane")).Select2(false, 0), "select the follower's plane");
            asm.SketchManager.InsertSketch(true);
            asm.ClearSelection2(true);
            Probe.Require(source.Select4(false, null), "select what to convert");
            Probe.Require(asm.SketchManager.SketchUseEdge3(false, false), "convert it");
            Probe.Require(asm.FeatureManager.FeatureExtrusion3(true, false, false, (int)swEndConditions_e.swEndCondBlind, 0,
                5 * Probe.Mm, 0, false, false, false, false, 0, 0, false, false, false, false, true, true, true,
                (int)swStartConditions_e.swStartSketchPlane, 0, false) is not null, "extrude in context");
        }
        finally
        {
            asm.ClearSelection2(true);
            assembly.EditAssembly();
        }
        var references = ((ModelDoc2)follower.GetModelDoc2()).Extension.ListExternalFileReferencesCount();
        Probe.Require(references > 0, "see an external reference in the follower (external references may be switched off)");
    }

    /// <summary>mblock's depth follows mbase's. Which spelling SolidWorks takes is tried, and said in the log.</summary>
    private void LinkedEquation(Probe p, ISldWorks app, ModelDoc2 asm)
    {
        var equations = (EquationMgr)asm.GetEquationMgr();
        var block = (ModelDoc2)app.GetOpenDocumentByName(PathOf("mblock"));
        foreach (var equation in new[]
                 {
                     "\"D1@Boss-Extrude1@mblock<1>.Part\" = \"D1@Boss-Extrude1@mbase<1>.Part\"",
                     "\"D1@Boss-Extrude1@mblock-1.Part\" = \"D1@Boss-Extrude1@mbase-1.Part\"",
                 })
        {
            var index = equations.Add2(-1, equation, true);
            asm.ForceRebuild3(false);
            var depth = ((Dimension)block.Parameter("D1@Boss-Extrude1")).SystemValue;
            var works = index >= 0 && Math.Abs(depth - 0.010) < 1e-9;
            p.Log.Event("mated.equation", new { equation, index, depth, works });
            if (works)
                return;
            if (index >= 0)
                equations.Delete(index);
        }
        p.Log.Event("mated.noLinkedEquation", new { });
    }
}
