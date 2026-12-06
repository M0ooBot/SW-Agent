using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Spikes;

namespace SwAgent.Spikes.Spike11;

/// <summary>One open document, as the probes compare it before and after.</summary>
public sealed record DocRow(string Title, string Path, int Type, bool Visible, bool Dirty, int Stamp);

/// <summary>What the S0 probes share: the session, the log, the dialog watch and the model builders.</summary>
public sealed partial class Probe(SwSession session, JsonLog log, DialogWatch watch, string folder, string runFolder, CancellationToken cancel)
{
    public const double Mm = 0.001;

    public SwSession Session { get; } = session;
    public JsonLog Log { get; } = log;
    public DialogWatch Watch { get; } = watch;
    public string Folder { get; } = folder;
    public string RunFolder { get; } = runFolder;
    public CancellationToken Cancel { get; } = cancel;

    public string PartTemplate => Template("Part.PRTDOT");
    public string AssemblyTemplate => Template("Assembly.ASMDOT");

    private string Template(string name)
    {
        string path = Path.Combine(@"C:\ProgramData\SOLIDWORKS", $"SOLIDWORKS {(int)Session.Version}", "templates", name);
        return File.Exists(path) ? path : throw new FileNotFoundException("Template missing.", path);
    }

    /// <summary>Runs one step on the STA with a timeout; the step's own exception is rethrown.</summary>
    public Task<T> Run<T>(string step, Func<ISldWorks, T> work, int minutes = 5) =>
        Session.Run(work).WaitAsync(TimeSpan.FromMinutes(minutes), Cancel);

    public Task Run(string step, Action<ISldWorks> work, int minutes = 5) =>
        Session.Run(work).WaitAsync(TimeSpan.FromMinutes(minutes), Cancel);

    public static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    // ---- documents -------------------------------------------------------------------------------

    public static List<DocRow> Docs(ISldWorks app)
    {
        var rows = new List<DocRow>();
        if (app.GetDocuments() is not object[] all) return rows;
        foreach (var item in all)
        {
            if (item is ModelDoc2 doc)
                rows.Add(new(doc.GetTitle(), doc.GetPathName(), doc.GetType(), doc.Visible, doc.GetSaveFlag(), doc.GetUpdateStamp()));
            Snap.Release(item);
        }
        return rows;
    }

    public static string? ActiveTitle(ISldWorks app)
    {
        var active = app.ActiveDoc as ModelDoc2;
        try { return active?.GetTitle(); }
        finally { Snap.Release(active); }
    }

    /// <summary>Closes, without saving, every document open in the spike's own instance, after checking that each is
    /// under the spikes' fixtures root or untitled and claimed (OwnDocuments): never anything else.</summary>
    public static void CloseAllOwn(ISldWorks app, JsonLog log)
    {
        var snapshot = Snap.Of(app);
        var foreign = OwnDocuments.ForeignOrUnknown(snapshot);
        if (foreign is null || foreign.Count > 0)
        {
            log.Event("close.refused", new { foreign, snapshot.Errors });
            return;
        }
        Collect();
        foreach (var type in new[] { swDocumentTypes_e.swDocDRAWING, swDocumentTypes_e.swDocASSEMBLY, swDocumentTypes_e.swDocPART })
            foreach (var d in Snap.Of(app).Documents.Where(d => d.Type == (int)type))
                app.QuitDoc(d.Title);
        log.Event("close.done", new { left = Snap.Of(app).Documents.Select(d => d.Title).ToArray() });
    }

    public static ModelDoc2 Open(ISldWorks app, string path, swOpenDocOptions_e options = swOpenDocOptions_e.swOpenDocOptions_Silent, string configuration = "")
    {
        int errors = 0, warnings = 0;
        var doc = app.OpenDoc6(path, TypeOf(path), (int)options, configuration, ref errors, ref warnings) as ModelDoc2;
        return doc ?? throw new InvalidOperationException($"OpenDoc6 {path} failed (errors {errors}, warnings {warnings}).");
    }

    public static int TypeOf(string path) => Path.GetExtension(path).ToUpperInvariant() switch
    {
        ".SLDPRT" => (int)swDocumentTypes_e.swDocPART,
        ".SLDASM" => (int)swDocumentTypes_e.swDocASSEMBLY,
        ".SLDDRW" => (int)swDocumentTypes_e.swDocDRAWING,
        _ => throw new ArgumentException($"Not a model: {path}"),
    };

    public static void Activate(ISldWorks app, ModelDoc2 doc)
    {
        int errors = 0;
        var activated = app.ActivateDoc3(doc.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref errors);
        Snap.Release(activated);
        if (ActiveTitle(app) != doc.GetTitle()) throw new InvalidOperationException($"Could not activate {doc.GetTitle()} ({errors}).");
    }

    // ---- builders --------------------------------------------------------------------------------

    public ModelDoc2 NewPart(ISldWorks app) => NewDocument(app, PartTemplate, swDocumentTypes_e.swDocPART);

    public ModelDoc2 NewAssembly(ISldWorks app) => NewDocument(app, AssemblyTemplate, swDocumentTypes_e.swDocASSEMBLY);

    private static ModelDoc2 NewDocument(ISldWorks app, string template, swDocumentTypes_e type)
    {
        var doc = app.NewDocument(template, 0, 0, 0) as ModelDoc2
                  ?? throw new InvalidOperationException($"NewDocument made nothing from {template}.");
        OwnDocuments.ClaimUntitled(app.GetProcessID(), doc.GetTitle());
        if (doc.GetType() != (int)type) throw new InvalidOperationException($"{template} made type {doc.GetType()}.");
        var ext = doc.Extension;
        if (ext.GetUserPreferenceInteger((int)swUserPreferenceIntegerValue_e.swUnitsLinear, 0) != (int)swLengthUnit_e.swMM)
            ext.SetUserPreferenceInteger((int)swUserPreferenceIntegerValue_e.swUnitSystem, 0, (int)swUnitSystem_e.swUnitSystem_MMGS);
        return doc;
    }

    public static Feature Plane(ModelDoc2 doc, int index)
    {
        int seen = 0;
        for (var f = doc.FirstFeature() as Feature; f is not null; f = f.GetNextFeature() as Feature)
            if (f.GetTypeName2() == "RefPlane" && seen++ == index) return f;
        throw new InvalidOperationException($"No reference plane {index}.");
    }

    /// <summary>A sketch on <paramref name="plane"/> extruded blind to <paramref name="depth"/>; returns the extrude.</summary>
    public static Feature Extrude(ModelDoc2 doc, Feature plane, Action<SketchManager> draw, double depth)
    {
        var sm = doc.SketchManager;
        doc.ClearSelection2(true);
        Require(plane.Select2(false, 0), "select the sketch plane");
        sm.InsertSketch(true);
        sm.AddToDB = true;
        try { draw(sm); }
        finally { sm.AddToDB = false; }
        sm.InsertSketch(true);
        var sketch = doc.FeatureByPositionReverse(0) as Feature ?? throw new InvalidOperationException("No sketch.");
        doc.ClearSelection2(true);
        Require(sketch.Select2(false, 0), "select the sketch");
        var f = doc.FeatureManager.FeatureExtrusion3(true, false, false, (int)swEndConditions_e.swEndCondBlind, 0,
            depth, 0, false, false, false, false, 0, 0, false, false, false, false, true, true, true,
            (int)swStartConditions_e.swStartSketchPlane, 0, false);
        return f ?? throw new InvalidOperationException("An extrude was not made.");
    }

    public static void Rect(SketchManager sm, double cx, double cy, double w, double h) =>
        sm.CreateCenterRectangle(cx * Mm, cy * Mm, 0, (cx + w / 2) * Mm, (cy + h / 2) * Mm, 0);

    public static void Circle(SketchManager sm, double cx, double cy, double r) =>
        sm.CreateCircle(cx * Mm, cy * Mm, 0, (cx + r) * Mm, cy * Mm, 0);

    /// <summary>A box part (w x h on the Front plane, extruded d, millimetres), saved and left open.</summary>
    public ModelDoc2 BoxPart(ISldWorks app, string path, double w, double h, double d)
    {
        var doc = NewPart(app);
        Extrude(doc, Plane(doc, 0), sm => Rect(sm, 0, 0, w, h), d * Mm);
        doc.EditRebuild3();
        SaveAs(doc, path);
        return doc;
    }

    /// <summary>A cylinder part (radius r on the Front plane, length l), saved and left open.</summary>
    public ModelDoc2 CylinderPart(ISldWorks app, string path, double r, double l)
    {
        var doc = NewPart(app);
        Extrude(doc, Plane(doc, 0), sm => Circle(sm, 0, 0, r), l * Mm);
        doc.EditRebuild3();
        SaveAs(doc, path);
        return doc;
    }

    public static void SaveAs(ModelDoc2 doc, string path, swSaveAsOptions_e options = swSaveAsOptions_e.swSaveAsOptions_Silent)
    {
        if (File.Exists(path)) throw new IOException($"{path} exists; SaveAs3 would overwrite it silently.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        int errors = 0, warnings = 0;
        bool ok = doc.Extension.SaveAs3(path, (int)swSaveAsVersion_e.swSaveAsCurrentVersion, (int)options, null, null, ref errors, ref warnings);
        if (!ok || !File.Exists(path))
            throw new InvalidOperationException($"SaveAs3 to {path} failed (returned {ok}, errors {errors}, warnings {warnings}).");
    }

    public static Component2 Add(AssemblyDoc asm, string path, double x, double y, double z)
    {
        return asm.AddComponent5(path, 0, "", false, "", x * Mm, y * Mm, z * Mm)
               ?? throw new InvalidOperationException($"AddComponent5 returned nothing for {path}.");
    }

    public static void Require(bool ok, string what)
    {
        if (!ok) throw new InvalidOperationException($"Could not {what}.");
    }

    // ---- STEP files ------------------------------------------------------------------------------

    /// <summary>What a STEP file holds: solid count, product names, and the box of all its Cartesian points (mm).</summary>
    public sealed record StepSummary(string Path, long Bytes, int ManifoldSolids, int BrepsWithVoids, IReadOnlyList<string> Products,
        double[]? Box, double[]? Size);

    public static StepSummary ReadStep(string path)
    {
        string text = File.ReadAllText(path);
        int solids = ManifoldRegex().Count(text);
        int voids = VoidsRegex().Count(text);
        var products = ProductRegex().Matches(text).Select(m => m.Groups[1].Value).Distinct().ToList();
        double[]? box = null;
        foreach (Match m in PointRegex().Matches(text))
        {
            var p = m.Groups[1].Value.Split(',').Select(v => double.Parse(v.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture)).ToArray();
            if (p.Length != 3) continue;
            box ??= [p[0], p[1], p[2], p[0], p[1], p[2]];
            for (int i = 0; i < 3; i++)
            {
                box[i] = Math.Min(box[i], p[i]);
                box[i + 3] = Math.Max(box[i + 3], p[i]);
            }
        }
        double[]? size = box is null ? null : [Math.Round(box[3] - box[0], 4), Math.Round(box[4] - box[1], 4), Math.Round(box[5] - box[2], 4)];
        return new(path, new FileInfo(path).Length, solids, voids, products, box, size);
    }

    [GeneratedRegex(@"=\s*MANIFOLD_SOLID_BREP\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex ManifoldRegex();

    [GeneratedRegex(@"=\s*BREP_WITH_VOIDS\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex VoidsRegex();

    [GeneratedRegex(@"=\s*PRODUCT\s*\(\s*'([^']*)'", RegexOptions.IgnoreCase)]
    private static partial Regex ProductRegex();

    [GeneratedRegex(@"CARTESIAN_POINT\s*\(\s*'[^']*'\s*,\s*\(([^)]*)\)", RegexOptions.IgnoreCase)]
    private static partial Regex PointRegex();

    public static readonly System.Text.Json.JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static string Hex(int hr) => $"0x{hr:X8}";

    public static string Describe(Exception ex) => ex is COMException com ? $"{com.Message} ({Hex(com.HResult)})" : ex.Message;
}
