using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Spikes.Spike11;

namespace SwAgent.Spikes.Spike12;

/// <summary>
/// The disposable documents of one run. Built once into <c>pristine</c> and copied over the working folder before every case, so
/// references keep their paths and a case that saves or reloads cannot reach the next one.
/// </summary>
internal sealed partial class Fixtures12(string root)
{
    public string Work { get; } = Path.Combine(root, "work");
    private string Pristine { get; } = Path.Combine(root, "pristine");

    /// <summary>Every name a case may use. <c>untitled</c> and <c>virtual</c> have no file of their own.</summary>
    public static readonly string[] Names =
        ["part", "other", "asm", "drw", "derived", "target", "untitled", "loose", "readonly", "lwasm", "vasm", "sub", "virtual", "bigasm",
            "mated", "mbase", "mpin", "mblock", "mtilt", "mfree", "mflex", "mfa", "mfb", "mfollow", "mfollow2", "mfollow3"];

    /// <summary>The parts of the assembly that stands for an ordinary session: how many untouched parts hear a normal edit.</summary>
    public static readonly string[] BigParts = [.. Enumerable.Range(1, 16).Select(i => $"b{i:00}")];

    private readonly Dictionary<string, DocRead> _pristine = [];
    private int _serial;

    /// <summary>A number no file of this run has had yet, for names a case invents.</summary>
    public int Next() => ++_serial + System.Environment.ProcessId * 1000;

    public static string FileName(string name) => name + name switch { "asm" or "lwasm" or "vasm" or "sub" or "bigasm" or "mated" or "mflex" => ".SLDASM", "drw" => ".SLDDRW", _ => ".SLDPRT" };

    public string PathOf(string name) => Path.Combine(Work, FileName(name));

    /// <param name="victims">The victims the run will open: each gets its pristine read.</param>
    public void Build(Probe p, ISldWorks app, IEnumerable<string> victims)
    {
        _probe = p;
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
        CloseAll(app, p.Log);

        foreach (var name in new[] { "loose", "readonly", "lwpart", "inner", "vpart" })
            Part(p, app, name, 24, 18, 7);
        CloseAll(app, p.Log);
        // The same documents as someone else saved them later: what a real reload brings in.
        foreach (var name in new[] { "part", "readonly" })
            Changed(app, name);
        CloseAll(app, p.Log);
        if (victims.Contains("bigasm"))
        {
            foreach (var name in BigParts)
                Part(p, app, name, 20, 16, 5);
            CloseAll(app, p.Log);
            Assembly(p, app, "bigasm", [.. BigParts.Select(FileName)]);
        }
        if (victims.Contains("mated"))
            Mated(p, app);
        Assembly(p, app, "lwasm", "lwpart.SLDPRT");
        Assembly(p, app, "sub", "inner.SLDPRT");
        Assembly(p, app, "vasm", "sub.SLDASM", "vpart.SLDPRT");
        // vpart becomes a virtual component of vasm, saved inside it.
        Probe.Open(app, PathOf("vasm"));
        var vasm = Find(app, "vasm");
        Probe.Activate(app, vasm);
        var component = ((object[])((AssemblyDoc)vasm).GetComponents(true)).Cast<Component2>().Single(c => c.Name2.StartsWith("vpart", StringComparison.OrdinalIgnoreCase));
        Probe.Require(component.MakeVirtual2(false), "make vpart virtual");
        vasm.EditRebuild3();
        int errors = 0, warnings = 0;
        Probe.Require(vasm.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings), $"save vasm (errors {errors})");
        CloseAll(app, p.Log);
        Copy(Work, Pristine);

        // What each document reads as when nothing has been done to it.
        foreach (var victim in victims.Distinct())
        {
            Reset();
            Open(app, victim);
            // A document that cannot be read even now is kept as it is: its runs then have no evidence, and say so.
            foreach (var row in Observer.Full(app).Where(r => r.Name is not ("untitled" or "target")))
                _pristine.TryAdd(victim + "/" + row.Name, row);
            CloseAll(app, p.Log);
        }
    }

    /// <summary>The changed version of a part's file, for the reload cases.</summary>
    public string ChangedCopyOf(string name) => Path.Combine(Work, name + "_changed.SLDPRT");

    private void Changed(ISldWorks app, string name)
    {
        var doc = Probe.Open(app, PathOf(name));
        doc.Extension.get_CustomPropertyManager("").Add3("Changed", 30, "elsewhere", 2);
        ((Feature)doc.FirstFeature()).Name = "ChangedElsewhere";
        int errors = 0, warnings = 0;
        Probe.Require(doc.Extension.SaveAs3(ChangedCopyOf(name), (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
            (int)(swSaveAsOptions_e.swSaveAsOptions_Silent | swSaveAsOptions_e.swSaveAsOptions_Copy), null, null, ref errors, ref warnings),
            $"save the changed copy of {name} (errors {errors})");
    }

    private void Assembly(Probe p, ISldWorks app, string name, params string[] files)
    {
        var asm = p.NewAssembly(app);
        var x = 0.0;
        foreach (var file in files)
        {
            var path = Path.Combine(Work, file);
            Probe.Open(app, path);
            Probe.Activate(app, asm);
            Probe.Add((AssemblyDoc)asm, path, x, 0, 0);
            x += 60;
        }
        asm.EditRebuild3();
        Probe.SaveAs(asm, PathOf(name));
        CloseAll(app, p.Log);
    }

    /// <summary>Closes everything and proves it: a document left open would carry one case's changes into the next.</summary>
    public static void CloseAll(ISldWorks app, JsonLog log)
    {
        Probe.CloseAllOwn(app, log);
        var left = Observer.Documents(app).Select(d => d.GetTitle()).ToList();
        if (left.Count > 0)
        {
            // An assembly's hidden documents go with it; a second pass takes what only the first one released.
            Probe.CloseAllOwn(app, log);
            left = Observer.Documents(app).Select(d => d.GetTitle()).ToList();
        }
        if (left.Count > 0)
            throw new InvalidOperationException("Documents are still open: " + string.Join(", ", left));
    }

    /// <summary>The fresh files back over the working folder, and no others; only when nothing is open.</summary>
    public void Reset()
    {
        foreach (var file in Directory.GetFiles(Work))
        {
            var name = Path.GetFileName(file);
            if (!name.StartsWith('~') && !File.Exists(Path.Combine(Pristine, name)))
                File.Delete(file);
        }
        Copy(Pristine, Work);
    }

    /// <summary>Every document just opened reads as it did when the fixtures were built.</summary>
    public void RequirePristine(ISldWorks app)
    {
        var victim = _opened;
        foreach (var row in Observer.Full(app).Where(r => r.Name is not ("untitled" or "target")))
        {
            if (!_pristine.TryGetValue(victim + "/" + row.Name, out var was))
                throw new InvalidOperationException($"{row.Name} is open but was not in the pristine session.");
            Probe.Require(was.Error == row.Error && was.Configuration == row.Configuration && was.Visible == row.Visible &&
                (was.Content is null ? row.Content is null : row.Content is not null && was.Content.SameAs(row.Content)) &&
                (row.Selection?.Picks.Count ?? 0) == 0, $"find {row.Name} as it was built ({row.Error})");
        }
    }

    private string _opened = "";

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
    public void Open(ISldWorks app, string victim)
    {
        _opened = victim;
        foreach (var name in new[] { "asm", "drw", "derived", "part", "target" })
            Probe.Open(app, PathOf(name));
        switch (victim)
        {
            case "bigasm" or "mated":
                Probe.Open(app, PathOf(victim));
                break;
            case "loose": // hidden, and not as anyone's component
                app.DocumentVisible(false, (int)swDocumentTypes_e.swDocPART);
                try { Probe.Open(app, PathOf("loose")); }
                finally { app.DocumentVisible(true, (int)swDocumentTypes_e.swDocPART); }
                break;
            case "readonly":
                Probe.Open(app, PathOf("readonly"), swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_ReadOnly);
                break;
            case "lwasm":
                Probe.Open(app, PathOf("lwasm"), swOpenDocOptions_e.swOpenDocOptions_Silent |
                    swOpenDocOptions_e.swOpenDocOptions_OverrideDefaultLoadLightweight | swOpenDocOptions_e.swOpenDocOptions_LoadLightweight);
                break;
            case "vasm" or "sub": // vasm holds sub and the virtual component
                Probe.Open(app, PathOf("vasm"));
                break;
            case "untitled":
                NewUntitled(app);
                break;
        }
        // The part gets a window of its own; other stays loaded only as the assembly's component.
        Activate(app, "part");
        Activate(app, "target");
    }

    public ModelDoc2 Find(ISldWorks app, string name) => name switch
    {
        "untitled" or "virtual" => Observer.Documents(app).SingleOrDefault(d => Observer.NameOf(d) == name),
        _ => app.GetOpenDocumentByName(PathOf(name)) as ModelDoc2,
    } ?? throw new InvalidOperationException($"{name} is not open.");

    private Probe? _probe;

    /// <summary>A part that was never saved.</summary>
    private void NewUntitled(ISldWorks app)
    {
        var doc = _probe!.NewPart(app);
        Probe.Extrude(doc, Probe.Plane(doc, 0), sm => Probe.Rect(sm, 0, 0, 24, 18), 7 * Probe.Mm);
        Probe.Extrude(doc, Probe.Plane(doc, 0), sm => Probe.Circle(sm, 0, 0, 5), 15 * Probe.Mm);
        doc.EditRebuild3();
    }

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
