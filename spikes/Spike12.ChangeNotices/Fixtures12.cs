using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Spikes.Spike11;

namespace SwAgent.Spikes.Spike12;

/// <summary>
/// The disposable documents of one run. Built once into <c>pristine</c> and copied over the working folder before every case, so
/// references keep their paths and a case that saves or reloads cannot reach the next one.
/// </summary>
internal sealed class Fixtures12(string root)
{
    public string Work { get; } = Path.Combine(root, "work");
    private string Pristine { get; } = Path.Combine(root, "pristine");

    public static readonly string[] Names = ["part", "other", "asm", "drw", "derived", "target"];

    public static string FileName(string name) => name + name switch { "asm" => ".SLDASM", "drw" => ".SLDDRW", _ => ".SLDPRT" };

    public string PathOf(string name) => Path.Combine(Work, FileName(name));

    public void Build(Probe p, ISldWorks app)
    {
        Directory.CreateDirectory(Work);
        Part(p, app, "part", 40, 30, 10);
        Part(p, app, "other", 30, 30, 8);
        Part(p, app, "spare", 20, 20, 6);
        Probe.CloseAllOwn(app, p.Log);

        var asm = p.NewAssembly(app);
        foreach (var (name, x) in new[] { ("part", 0.0), ("other", 80.0) })
        {
            Probe.Open(app, PathOf(name));
            Probe.Activate(app, asm);
            Probe.Add((AssemblyDoc)asm, PathOf(name), x, 0, 0);
        }
        Tamper.AddDistanceMate(asm, 0.02);
        asm.Extension.get_CustomPropertyManager("").Add3("P_doc", 30, "one", 2);
        asm.ConfigurationManager.AddConfiguration2("Alt", "", "", 0, "", "", true);
        asm.ShowConfiguration2("Default");
        asm.EditRebuild3();
        Probe.SaveAs(asm, PathOf("asm"));
        Probe.CloseAllOwn(app, p.Log);

        Probe.Open(app, PathOf("part"));
        var drw = app.NewDocument(SwInstalls.DrawingTemplate(p.Session.Version), (int)swDwgPaperSizes_e.swDwgPaperA4size, 0.297, 0.21) as ModelDoc2
                  ?? throw new InvalidOperationException("NewDocument made no drawing.");
        OwnDocuments.ClaimUntitled(app.GetProcessID(), drw.GetTitle());
        var drawing = (DrawingDoc)drw;
        Probe.Require(drawing.CreateDrawViewFromModelView3(PathOf("part"), "*Front", 0.1, 0.12, 0) is not null, "create a drawing view");
        drw.ClearSelection2(true);
        Probe.Require(drw.InsertNote("note one") is not null, "insert a note");
        drw.Extension.get_CustomPropertyManager("").Add3("P_doc", 30, "one", 2);
        drw.ForceRebuild3(false);
        Probe.SaveAs(drw, PathOf("drw"));
        Probe.CloseAllOwn(app, p.Log);

        Probe.Open(app, PathOf("part"));
        var derived = p.NewPart(app);
        Probe.Require(((PartDoc)derived).InsertPart3(PathOf("part"), (int)swInsertPartOptions_e.swInsertPartImportSolids, "Default") is not null, "insert the base part");
        derived.EditRebuild3();
        Probe.SaveAs(derived, PathOf("derived"));
        Probe.CloseAllOwn(app, p.Log);

        var target = p.NewPart(app);
        Probe.SaveAs(target, PathOf("target"));
        Probe.CloseAllOwn(app, p.Log);
        Copy(Work, Pristine);
    }

    /// <summary>The fresh files back over the working folder; only when nothing is open.</summary>
    public void Reset() => Copy(Pristine, Work);

    private static void Copy(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from))
        {
            if (Path.GetFileName(file).StartsWith('~'))
                continue;
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
        }
    }

    /// <summary>
    /// Opens the case's session: the assembly (which loads part and other), the drawing, the derived part, the part in its own
    /// window and the write's stand-in target, which ends up active. <c>other</c> stays loaded without a window.
    /// </summary>
    public void Open(ISldWorks app)
    {
        foreach (var name in new[] { "asm", "drw", "derived", "part", "target" })
            Probe.Open(app, PathOf(name));
        // The part gets a window of its own; other stays loaded only as the assembly's component.
        Activate(app, "part");
        Activate(app, "target");
    }

    public ModelDoc2 Find(ISldWorks app, string name) =>
        app.GetOpenDocumentByName(PathOf(name)) as ModelDoc2 ?? throw new InvalidOperationException($"{name} is not open.");

    public void Activate(ISldWorks app, string name) => Probe.Activate(app, Find(app, name));

    private void Part(Probe p, ISldWorks app, string name, double w, double h, double d)
    {
        var doc = p.NewPart(app);
        Probe.Extrude(doc, Probe.Plane(doc, 0), sm => Probe.Rect(sm, 0, 0, w, h), d * Probe.Mm);
        Probe.Extrude(doc, Probe.Plane(doc, 0), sm => Probe.Circle(sm, 0, 0, 5), (d + 8) * Probe.Mm);

        // A sketch no feature consumes, for the sketch and visibility cases.
        doc.ClearSelection2(true);
        Probe.Require(Probe.Plane(doc, 1).Select2(false, 0), "select the Top plane");
        doc.SketchManager.InsertSketch(true);
        Probe.Circle(doc.SketchManager, 3, 3, 2);
        doc.SketchManager.InsertSketch(true);
        ((Feature)doc.FeatureByPositionReverse(0)).Name = "Sketch3";

        doc.Extension.get_CustomPropertyManager("").Add3("P_doc", 30, "one", 2);
        doc.ConfigurationManager.AddConfiguration2("Alt", "", "", 0, "", "", true);
        doc.ShowConfiguration2("Default");
        doc.Extension.get_CustomPropertyManager("Default").Add3("P_cfg", 30, "a", 2);
        var equations = (EquationMgr)doc.GetEquationMgr();
        equations.Add2(-1, "\"gv\" = 18", true);
        equations.Add2(-1, "\"D1@Boss-Extrude2\" = \"gv\"", true);
        doc.EditRebuild3();
        Probe.SaveAs(doc, PathOf(name));
    }
}
