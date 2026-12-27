using System.Runtime.InteropServices;
using System.Globalization;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Spikes.Spike11;

namespace SwAgent.Spikes.Spike12;

/// <summary>
/// One change through the API. <paramref name="Read"/> reads back the very thing being changed, so a call that silently did
/// nothing is reported as not applied instead of as a change nobody noticed; <paramref name="Apply"/> makes the change.
/// </summary>
internal sealed record Mutation(Func<string> Read, Action Apply, Action? Setup = null);

/// <summary>
/// The changes of the matrix. They run in a separate process (another COM client), or in the observer's own for the
/// <c>self</c> mode (a snippet in the worker).
/// </summary>
internal static class Tamper
{
    private const int Text = (int)swCustomInfoType_e.swCustomInfoText;
    private const int ReplaceValue = (int)swCustomPropertyAddOption_e.swCustomPropertyReplaceValue;
    private const int This = (int)swInConfigurationOpts_e.swThisConfiguration;

    public const string Unreadable = "unreadable: ";

    /// <summary>What the change call was: the value read before it, when it started and ended, and what it threw.</summary>
    public sealed record Changed(string Before, long Start, long End, string? Error);

    /// <summary>A change that was made and whose mode is still in force, until <see cref="Restore"/>.</summary>
    public sealed class Pending(Changed changed, Func<string> read, Action restore)
    {
        private bool _restored;

        public Changed Changed { get; } = changed;

        /// <summary>Puts the flag and the graphics back; returns when it started to.</summary>
        public long Restore()
        {
            var at = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!_restored)
                restore();
            _restored = true;
            return at;
        }

        public string ReadBack() => Safe(read);
    }

    public static void Setup(ISldWorks app, Fixtures12 fixtures, Case test) =>
        Ops[test.Op](new Context(app, fixtures, test.Victim)).Setup?.Invoke();

    /// <summary>Makes one case's change in the mode asked, and leaves the mode in force: the caller checks first.</summary>
    public static Pending Begin(ISldWorks app, Fixtures12 fixtures, Case test, string mode)
    {
        var mutation = Ops[test.Op](new Context(app, fixtures, test.Victim));
        var before = Safe(mutation.Read);
        var flag = mode is "cip" or "self-cip";
        var victim = mode == "gfx" ? fixtures.Find(app, test.Victim) : null;
        var graphics = new List<ModelView>();
        var tree = true;
        if (victim is not null)
        {
            if (victim.GetFirstModelView() is ModelView first)
                for (var view = first; view is not null; view = view.GetNext() as ModelView)
                {
                    view.EnableGraphicsUpdate = false;
                    graphics.Add(view);
                }
            tree = victim.FeatureManager.EnableFeatureTree;
            victim.FeatureManager.EnableFeatureTree = false;
        }
        var inProgress = app.CommandInProgress;
        string? error = null;
        if (flag)
            app.CommandInProgress = true;
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        try { mutation.Apply(); }
        catch (Exception ex) { error = $"the change threw {ex.GetType().Name}: {ex.Message}"; }
        var end = System.Diagnostics.Stopwatch.GetTimestamp();
        return new(new(before, start, end, error), mutation.Read, () =>
        {
            if (flag)
                app.CommandInProgress = inProgress;
            if (victim is null)
                return;
            // The change may have closed or reloaded the victim; restoring its views is then moot.
            try
            {
                foreach (var view in graphics)
                    view.EnableGraphicsUpdate = true;
                victim.FeatureManager.EnableFeatureTree = tree;
            }
            catch (System.Runtime.InteropServices.COMException) { }
            catch (System.Runtime.InteropServices.InvalidComObjectException) { }
        });
    }

    private static string Safe(Func<string> read)
    {
        try { return read(); }
        catch (Exception ex) { return Unreadable + ex.GetType().Name + ": " + ex.Message; }
    }

    // ---- making a document dirty -----------------------------------------------------------------

    /// <summary>
    /// A real, small edit of every open document but the target, made before the subscription: what a user's earlier work leaves.
    /// </summary>
    public static void Dirty(ISldWorks app, Fixtures12 fixtures)
    {
        var active = app.ActiveDoc as ModelDoc2;
        var documents = Observer.Documents(app).Where(d => Observer.NameOf(d) != "target")
            .OrderBy(d => d.GetType()).ToList(); // parts, then assemblies, then drawings
        foreach (var doc in documents)
        {
            switch ((swDocumentTypes_e)doc.GetType())
            {
                case swDocumentTypes_e.swDocPART when doc.Parameter("D1@Boss-Extrude1") is not null:
                    SetDimension(doc, "D1@Boss-Extrude1", 1.001);
                    doc.EditRebuild3();
                    break;
                case swDocumentTypes_e.swDocASSEMBLY when Features(doc).Any(f => f.GetTypeName2() == "MateGroup" && f.GetFirstSubFeature() is not null):
                    var mate = (Dimension)((DisplayDimension)MateFeature(doc).GetFirstDisplayDimension()).GetDimension();
                    mate.SetSystemValue3(mate.SystemValue + 0.0001, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null);
                    doc.EditRebuild3();
                    break;
                case swDocumentTypes_e.swDocDRAWING:
                    var position = (double[])View(doc).Position;
                    View(doc).Position = new[] { position[0] + 0.001, position[1] };
                    break;
            }
        }
        foreach (var doc in documents)
        {
            // No dimension to nudge, or it did not take: a reference plane, which needs the document active.
            if (doc.GetSaveFlag())
                continue;
            var visible = doc.Visible;
            void Edit()
            {
                Probe.Activate(app, doc);
                doc.ClearSelection2(true);
                if (doc.GetType() == (int)swDocumentTypes_e.swDocDRAWING)
                {
                    // A drawing has no planes, and moving its view by the API leaves the save flag as it was.
                    Probe.Require(doc.InsertNote("dirtied") is not null, "insert a note in " + Observer.NameOf(doc));
            }
                else
                {
                    Probe.Require(Probe.Plane(doc, 0).Select2(false, 0), "select a plane");
                    Probe.Require(doc.FeatureManager.InsertRefPlane((int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_Distance,
                        0.05, 0, 0, 0, 0) is not null, "insert a plane in " + Observer.NameOf(doc));
            }
                doc.ClearSelection2(true);
            }

            Edit();
            if (!visible)
                doc.Visible = false;
            // Hiding a hidden document's window again can take the change with it (CloseDoc does); it then keeps its window.
            if (!doc.GetSaveFlag())
                Edit();
            Probe.Require(doc.GetSaveFlag(), "dirty " + Observer.NameOf(doc));
        }
        // Nothing is left waiting for a rebuild: that is a case of its own.
        foreach (var doc in documents)
            doc.EditRebuild3();
        if (active is not null)
            Probe.Activate(app, active);
    }

    internal sealed class Context(ISldWorks app, Fixtures12 fixtures, string victim)
    {
        public string Victim => victim;
        public ISldWorks App { get; } = app;
        public Fixtures12 Fixtures { get; } = fixtures;
        public ModelDoc2 Doc => Fixtures.Find(App, victim);
        public ModelDoc2 Named(string name) => Fixtures.Find(App, name);
        public AssemblyDoc Asm => (AssemblyDoc)Doc;
        public DrawingDoc Drawing => (DrawingDoc)Doc;
    }

    // ---- helpers -----------------------------------------------------------------------------------

    private static string F(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static Feature Feature(ModelDoc2 doc, string name) =>
        Features(doc).FirstOrDefault(f => f.Name == name) ?? throw new InvalidOperationException($"No feature {name}.");

    private static IEnumerable<Feature> Features(ModelDoc2 doc)
    {
        for (var f = doc.FirstFeature() as Feature; f is not null; f = f.GetNextFeature() as Feature)
            yield return f;
    }

    private static string Tree(ModelDoc2 doc) => string.Join(",", Features(doc).Select(f => f.Name));

    private static void Select(ModelDoc2 doc, string feature)
    {
        doc.ClearSelection2(true);
        Probe.Require(Feature(doc, feature).Select2(false, 0), "select " + feature);
    }

    private static string Properties(ModelDoc2 doc, string configuration = "")
    {
        var manager = doc.Extension.get_CustomPropertyManager(configuration);
        if (manager.GetNames() is not string[] names)
            return "";
        return string.Join(";", names.Select(name =>
        {
            manager.Get4(name, false, out var value, out _);
            return name + "=" + value;
        }));
    }

    private static Mutation Property(ModelDoc2 doc, string configuration, Action<CustomPropertyManager> change) =>
        new(() => Properties(doc, configuration), () => change(doc.Extension.get_CustomPropertyManager(configuration)));

    private static string Dimension(ModelDoc2 doc, string name, string configuration = "")
    {
        var dimension = (Dimension)doc.Parameter(name);
        var values = configuration.Length == 0
            ? (double[])dimension.GetSystemValue3(This, null)
            : (double[])dimension.GetSystemValue3((int)swInConfigurationOpts_e.swSpecifyConfiguration, new[] { configuration });
        return F(values[0]);
    }

    private static void SetDimension(ModelDoc2 doc, string name, double factor, string configuration = "")
    {
        var dimension = (Dimension)doc.Parameter(name) ?? throw new InvalidOperationException($"No dimension {name}.");
        var values = (double[])dimension.GetSystemValue3(This, null);
        var status = configuration.Length == 0
            ? dimension.SetSystemValue3(values[0] * factor, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null)
            : dimension.SetSystemValue3(values[0] * factor, (int)swSetValueInConfiguration_e.swSetValue_InSpecificConfigurations, new[] { configuration });
        Probe.Require(status == 0, $"set {name} (status {status})");
    }

    private static string Equations(ModelDoc2 doc)
    {
        var manager = (EquationMgr)doc.GetEquationMgr();
        return string.Join(";", Enumerable.Range(0, manager.GetCount()).Select(i => manager.get_Equation(i)));
    }

    private static string Configurations(ModelDoc2 doc) =>
        $"{((Configuration)doc.ConfigurationManager.ActiveConfiguration).Name}|{string.Join(",", (string[])doc.GetConfigurationNames())}";

    private static string Suppressed(Feature feature) => ((bool[])feature.IsSuppressed2(This, null))[0].ToString();

    private static void Suppress(Feature feature, bool suppress) =>
        Probe.Require(feature.SetSuppression2((int)(suppress ? swFeatureSuppressionAction_e.swSuppressFeature : swFeatureSuppressionAction_e.swUnSuppressFeature), This, null),
            "set suppression");

    private static Mutation Suppression(ModelDoc2 doc, string name, bool suppress) =>
        new(() => Suppressed(Feature(doc, name)), () => Suppress(Feature(doc, name), suppress),
            suppress ? null : () => { Suppress(Feature(doc, name), true); doc.EditRebuild3(); });

    private static string Appearance(object? values) =>
        values is double[] v ? string.Join(",", v.Select(F)) : "none";

    private static readonly double[] Red = [1, 0, 0, 1, 1, 0.5, 0.3, 0, 0];

    private static void EditSketch(ModelDoc2 doc, bool rebuild, bool leaveOpen)
    {
        Select(doc, "Sketch3");
        doc.SketchManager.InsertSketch(true);
        Probe.Require(doc.SketchManager.ActiveSketch is not null, "open Sketch3");
        doc.SketchManager.CreateLine(0.001, 0.001, 0, 0.008, 0.006, 0);
        if (!leaveOpen)
            doc.SketchManager.InsertSketch(rebuild);
    }

    private static string Sketch(ModelDoc2 doc)
    {
        var sketch = (Sketch)Feature(doc, "Sketch3").GetSpecificFeature2();
        return $"segments={(sketch.GetSketchSegments() as object[])?.Length ?? 0},open={doc.SketchManager.ActiveSketch is not null}";
    }

    private static string Volume(ModelDoc2 doc)
    {
        var bodies = (object[])((PartDoc)doc).GetBodies2((int)swBodyType_e.swSolidBody, false);
        return "volume=" + F(Math.Round(bodies.Cast<Body2>().Sum(b => ((double[])b.GetMassProperties(1))[3]), 12));
    }

    /// <summary>A dimension change and its rebuild, recorded as one step of the undo list.</summary>
    private static void RecordedChange(ModelDoc2 doc)
    {
        doc.Extension.StartRecordingUndoObject();
        SetDimension(doc, "D1@Boss-Extrude1", 1.2);
        doc.EditRebuild3();
        Probe.Require(doc.Extension.FinishRecordingUndoObject2("spike change", false), "record the step");
    }

    private static Component2 VirtualComponent(ModelDoc2 asm) =>
        Components(asm).FirstOrDefault(c => c.IsVirtual) ?? throw new InvalidOperationException("No virtual component.");

    /// <summary>Sketch3 where there is one, else (assembly, derived part) the first plane.</summary>
    private static void Rename(ModelDoc2 doc) =>
        (Features(doc).FirstOrDefault(f => f.Name == "Sketch3") ?? Feature(doc, "Front Plane")).Name = "Renamed";

    private static void DeleteSketch(ModelDoc2 doc)
    {
        doc.ClearSelection2(true);
        Probe.Require(Feature(doc, "Sketch3").Select2(false, 0), "select Sketch3");
        doc.EditDelete();
        Probe.Require(Features(doc).All(f => f.Name != "Sketch3"), "Sketch3 was deleted");
    }

    private static void Save(ModelDoc2 doc)
    {
        int errors = 0, warnings = 0;
        Probe.Require(doc.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings), $"save (errors {errors})");
    }

    /// <summary>A change saved before the check: the save flag is false again by then.</summary>
    private static Mutation AndSave(ModelDoc2 doc, Func<string> read, Action change) => new(read, () =>
    {
        change();
        Save(doc);
    });

    private static string Several(ModelDoc2 doc) =>
        Properties(doc) + "|" + Tree(doc) + "|" + Dimension(doc, "D1@Boss-Extrude1");

    private static void ChangeSeveral(ModelDoc2 doc)
    {
        doc.Extension.get_CustomPropertyManager("").Add3("Tamper", Text, "x", ReplaceValue);
        Rename(doc);
        SetDimension(doc, "D1@Boss-Extrude1", 1.1);
    }

    /// <summary>A text macro written beside the fixtures and run in SolidWorks' own process. Nothing is installed.</summary>
    private static Mutation Macro(Context c, Func<string> read, string statement)
    {
        var file = Path.Combine(c.Fixtures.Work, "spike12-macro.swb");
        return new(read, () =>
        {
            File.WriteAllLines(file,
            [
                "Sub main()",
                "    Dim swApp As Object",
                "    Set swApp = Application.SldWorks",
                "    Dim doc As Object",
                $"    Set doc = swApp.GetOpenDocumentByName(\"{c.Fixtures.PathOf(c.Victim)}\")",
                "    " + statement,
                "End Sub",
            ]);
            var errors = new List<string>();
            foreach (var module in new[] { "", "spike12-macro1", "spike12-macro", "Macro1" })
            {
                if (c.App.RunMacro2(file, module, "main", (int)swRunMacroOption_e.swRunMacroUnloadAfterRun, out var error))
                    return;
                errors.Add($"'{module}': {error}");
            }
            throw new InvalidOperationException("RunMacro2 ran nothing: " + string.Join(", ", errors));
        });
    }

    private static Sketch Sketch(ModelDoc2 doc, string name) =>
        (Sketch)SketchFeature(doc, name).GetSpecificFeature2();

    // Sketch1 sits under its feature, so the top-level walk does not reach it.
    private static Feature SketchFeature(ModelDoc2 doc, string name) =>
        (Feature?)((PartDoc)doc).FeatureByName(name) ?? throw new InvalidOperationException($"No feature {name}.");

    private static SketchPoint[] SketchPoints(Sketch sketch) =>
        ((object[]?)sketch.GetSketchPoints2() ?? []).Cast<SketchPoint>().ToArray();

    private static string Points(ModelDoc2 doc, string name) =>
        string.Join(";", SketchPoints(Sketch(doc, name)).Select(p => FormattableString.Invariant($"{p.X:R},{p.Y:R}")));

    private static void Move(Sketch sketch, Func<SketchPoint, bool> which)
    {
        foreach (var point in SketchPoints(sketch).Where(which).ToArray())
            point.SetCoords(point.X + 0.001, point.Y, point.Z);
    }

    private static object[] RelationList(Sketch sketch) =>
        (object[]?)sketch.RelationManager.GetRelations((int)swSketchRelationFilterType_e.swAll) ?? [];

    private static string Relations(ModelDoc2 doc, string name) =>
        string.Join(",", RelationList(Sketch(doc, name)).Cast<SketchRelation>().Select(r => r.GetRelationType()));

    private static void AddFix(Sketch sketch)
    {
        var line = ((object[])sketch.GetSketchSegments())[0];
        sketch.RelationManager.AddRelation(new[] { new DispatchWrapper(line) }, (int)swConstraintType_e.swConstraintType_FIXED);
    }

    private static void DeleteOne(Sketch sketch)
    {
        var relations = RelationList(sketch);
        Probe.Require(relations.Length > 0, "the sketch has a relation to delete");
        sketch.RelationManager.DeleteRelation((SketchRelation)relations[0]);
    }

    private static void Selected(ModelDoc2 doc, string name, Action change)
    {
        doc.ClearSelection2(true);
        Probe.Require(SketchFeature(doc, name).Select2(false, 0), $"select {name}");
        change();
        doc.ClearSelection2(true);
    }

    private static void Edited(ModelDoc2 doc, string name, Action<Sketch> change)
    {
        doc.ClearSelection2(true);
        Probe.Require(SketchFeature(doc, name).Select2(false, 0), $"select {name}");
        doc.SketchManager.InsertSketch(true);
        change((Sketch)(doc.SketchManager.ActiveSketch ?? throw new InvalidOperationException("No sketch opened.")));
        doc.SketchManager.InsertSketch(true);
        doc.ClearSelection2(true);
    }

    private static void SuppressAndRebuild(ModelDoc2 asm, Func<bool> rebuild)
    {
        Component(asm, "b01").SetSuppression2((int)swComponentSuppressionState_e.swComponentSuppressed);
        Probe.Require(rebuild(), "rebuild the assembly");
    }

    private static void AddDerived(ModelDoc2 doc)
    {
        Probe.Require(doc.ConfigurationManager.AddConfiguration2("Der", "", "", 0, "Alt", "", false) is not null, "add a derived configuration");
        Probe.Require(doc.ShowConfiguration2("Default"), "show Default");
    }

    // GetDesignTable answers for a part with no table too, so the feature is what says there is one.
    private static string TableRows(ModelDoc2 doc) =>
        Features(doc).Any(f => f.GetTypeName2() == "DesignTableFeature") ? "table" : "none";

    private static void InsertTable(Context c)
    {
        var path = Path.Combine(c.Fixtures.Work, "spike12-table.xlsx");
        Xlsx.Write(path, [["Design Table for: part"], ["", "D1@Boss-Extrude1"], ["Default", "10"], ["Alt", "10"], ["Tall", "14"]]);
        Probe.Require(c.Doc.InsertFamilyTableOpen(path), "insert the design table");
        c.Doc.CloseFamilyTable();
        if (!((string[])c.Doc.GetConfigurationNames()).Contains("Tall") && c.Doc.GetDesignTable() is DesignTable table)
        {
            Probe.Require(table.Attach(), "attach the design table");
            table.UpdateTable((int)swDesignTableUpdateOptions_e.swUpdateDesignTableAll, true);
            table.Detach();
        }
        Probe.Require(((string[])c.Doc.GetConfigurationNames()).Contains("Tall"), "the table made its configuration");
    }

    private static void SuppressComponent(ModelDoc2 asm, string file)
    {
        Component(asm, file).SetSuppression2((int)swComponentSuppressionState_e.swComponentSuppressed);
        Probe.Require(asm.EditRebuild3(), "rebuild the assembly");
    }

    private static void SetMate(ModelDoc2 asm, string name, Func<double, double> next)
    {
        var mate = Features(asm).Where(f => f.GetTypeName2() == "MateGroup").SelectMany(SubFeatures).Single(f => f.Name == name);
        var dimension = (Dimension)((DisplayDimension)mate.GetFirstDisplayDimension()).GetDimension();
        Probe.Require(dimension.SetSystemValue3(next(dimension.SystemValue),
            (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null) == 0, "set " + name);
        Probe.Require(asm.EditRebuild3(), "rebuild the assembly");
    }

    private static IEnumerable<Feature> SubFeatures(Feature feature)
    {
        for (var f = feature.GetFirstSubFeature() as Feature; f is not null; f = f.GetNextSubFeature() as Feature)
            yield return f;
    }

    private static int closes;

    private static void CloseCycle(Context c)
    {
        var path = c.Doc.GetPathName();
        var cycles = int.TryParse(System.Environment.GetEnvironmentVariable("SPIKE12_CLOSES"), out var asked) ? asked : 20;
        for (var i = 0; i < cycles; i++)
        {
            var asm = c.Doc;
            using var sinks = new Observer();
            sinks.Watch(c.App);
            c.App.CommandInProgress = i % 2 == 1;
            try
            {
                Component(asm, "mfree").SetSuppression2((int)(i % 2 == 0
                    ? swComponentSuppressionState_e.swComponentSuppressed : swComponentSuppressionState_e.swComponentFullyResolved));
                asm.EditRebuild3();
                c.App.QuitDoc(asm.GetTitle());
                closes++;
            }
            finally { c.App.CommandInProgress = false; }
            Probe.Open(c.App, path);
        }
    }

    private static string Selection(ModelDoc2 doc) =>
        ((SelectionMgr)doc.SelectionManager).GetSelectedObjectCount2(-1).ToString(CultureInfo.InvariantCulture);

    private static Component2[] Components(ModelDoc2 asm) =>
        (((AssemblyDoc)asm).GetComponents(true) as object[] ?? []).Cast<Component2>().ToArray();

    private static Component2 Component(ModelDoc2 asm, string file) =>
        Components(asm).FirstOrDefault(c => c.Name2.StartsWith(file, StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidOperationException($"No component {file}.");

    private static string ComponentRows(ModelDoc2 asm) => string.Join(";", Components(asm).Select(c =>
        $"{c.Name2}:{c.GetSuppression2()}:{c.Visible}:{c.ReferencedConfiguration}:{c.IsFixed()}:{Path.GetFileName(c.GetPathName())}:" +
        string.Join(",", ((double[])((MathTransform?)c.Transform2)?.ArrayData! ?? []).Select(v => F(Math.Round(v, 6))))));

    private static void SelectComponent(ModelDoc2 asm, string file)
    {
        asm.ClearSelection2(true);
        Probe.Require(Component(asm, file).Select4(false, null, false), "select the component " + file);
    }

    public static void AddDistanceMate(ModelDoc2 asm, double distance)
    {
        var components = Components(asm);
        asm.ClearSelection2(true);
        var part = components.First(c => c.Name2.StartsWith("part", StringComparison.OrdinalIgnoreCase));
        var other = components.First(c => c.Name2.StartsWith("other", StringComparison.OrdinalIgnoreCase));
        Probe.Require(((Feature)part.FeatureByName("Right Plane")).Select2(false, 1), "select the first plane");
        Probe.Require(((Feature)other.FeatureByName("Right Plane")).Select2(true, 1), "select the second plane");
        var mate = ((AssemblyDoc)asm).AddMate5((int)swMateType_e.swMateDISTANCE, (int)swMateAlign_e.swMateAlignCLOSEST, false,
            distance, distance, distance, 0, 0, 0, 0, 0, false, false, 0, out var error);
        Probe.Require(mate is not null, $"add a distance mate (error {error})");
        asm.ClearSelection2(true);
        asm.EditRebuild3();
    }

    private static Feature MateFeature(ModelDoc2 asm)
    {
        var group = Features(asm).First(f => f.GetTypeName2() == "MateGroup");
        return group.GetFirstSubFeature() as Feature ?? throw new InvalidOperationException("No mate.");
    }

    private static string MateValue(ModelDoc2 asm)
    {
        var display = (DisplayDimension)MateFeature(asm).GetFirstDisplayDimension();
        return F(((Dimension)display.GetDimension()).SystemValue);
    }

    private static void SetMateValue(ModelDoc2 asm, bool rebuild)
    {
        var display = (DisplayDimension)MateFeature(asm).GetFirstDisplayDimension();
        var dimension = (Dimension)display.GetDimension();
        Probe.Require(dimension.SetSystemValue3(dimension.SystemValue + 0.01, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null) == 0, "set the mate value");
        if (rebuild)
            asm.EditRebuild3();
    }

    private static string Mates(ModelDoc2 asm)
    {
        var group = Features(asm).First(f => f.GetTypeName2() == "MateGroup");
        var rows = new List<string>();
        for (var f = group.GetFirstSubFeature() as Feature; f is not null; f = f.GetNextSubFeature() as Feature)
            rows.Add(f.Name + ":" + Suppressed(f));
        return string.Join(";", rows);
    }

    private static View View(ModelDoc2 drw) =>
        (View?)((View)((DrawingDoc)drw).GetFirstView()).GetNextView() ?? throw new InvalidOperationException("No drawing view.");

    private static string Views(ModelDoc2 drw)
    {
        var rows = new List<string>();
        for (var view = (View?)((View)((DrawingDoc)drw).GetFirstView()).GetNextView(); view is not null; view = (View?)view.GetNextView())
            rows.Add($"{view.Name}:{string.Join(",", ((double[])view.Position).Select(F))}:{F(view.ScaleDecimal)}:{view.GetDisplayMode2()}");
        return string.Join(";", rows);
    }

    private static Note Note(ModelDoc2 drw)
    {
        for (var view = (View?)((DrawingDoc)drw).GetFirstView(); view is not null; view = (View?)view.GetNextView())
            if (view.GetFirstNote() is Note note)
                return note;
        throw new InvalidOperationException("No note.");
    }

    private static string Sheets(ModelDoc2 drw) => string.Join(",", (string[])((DrawingDoc)drw).GetSheetNames());

    private static void InContext(ISldWorks app, ModelDoc2 asm, Action<ModelDoc2> change)
    {
        SelectComponent(asm, "part");
        var information = 0;
        ((AssemblyDoc)asm).EditPart2(true, false, ref information);
        try
        {
            var component = Component(asm, "part");
            change((ModelDoc2)component.GetModelDoc2());
        }
        finally
        {
            asm.ClearSelection2(true);
            ((AssemblyDoc)asm).EditAssembly();
        }
    }

    // ---- the table ---------------------------------------------------------------------------------

    private static Mutation Control(Action apply) => new(() => "", apply);

    internal static readonly IReadOnlyDictionary<string, Func<Context, Mutation>> Ops = new Dictionary<string, Func<Context, Mutation>>
    {
        // No change to any measured document: what still raises notices is a false alarm.
        ["ctl-nothing"] = c => Control(() => { }),
        // Whatever is open in this case's session, and no name that is not.
        ["ctl-reads"] = c => Control(() =>
        {
            foreach (var doc in Observer.Documents(c.App).Where(d => d.GetType() != (int)swDocumentTypes_e.swDocDRAWING))
                _ = Tree(doc) + Properties(doc) + Equations(doc) + Configurations(doc);
        }),
        ["ctl-rebuild-target"] = c => Control(() => c.Named("target").EditRebuild3()),
        ["ctl-change-target"] = c => Control(() => c.Named("target").Extension.get_CustomPropertyManager("").Add3("T", Text, "x", ReplaceValue)),
        ["ctl-save-target"] = c => Control(() =>
        {
            int errors = 0, warnings = 0;
            c.Named("target").Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings);
        }),
        ["ctl-new-close"] = c => Control(() =>
        {
            var doc = (ModelDoc2)c.App.NewDocument(c.App.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swDefaultTemplatePart), 0, 0, 0);
            OwnDocuments.ClaimUntitled(c.App.GetProcessID(), doc.GetTitle());
            c.App.QuitDoc(doc.GetTitle());
            c.Fixtures.Activate(c.App, "target");
        }),
        ["ctl-activate"] = c => Control(() =>
        {
            Probe.Activate(c.App, c.Doc);
            c.Fixtures.Activate(c.App, "target");
        }),

        ["prop-add"] = c => Property(c.Doc, "", m => m.Add3("Tamper", Text, "x", ReplaceValue)),
        ["prop-change"] = c => Property(c.Doc, "", m => m.Set2("P_doc", "two")),
        ["prop-delete"] = c => Property(c.Doc, "", m => m.Delete2("P_doc")),
        ["cfgprop-add"] = c => Property(c.Doc, "Default", m => m.Add3("Tamper", Text, "x", ReplaceValue)),
        ["cfgprop-change"] = c => Property(c.Doc, "Default", m => m.Set2("P_cfg", "b")),
        ["cfgprop-delete"] = c => Property(c.Doc, "Default", m => m.Delete2("P_cfg")),

        ["feat-rename"] = c => new(() => Tree(c.Doc), () => Rename(c.Doc)),
        ["dim-rename"] = c => new(
            () => string.Join(",", ((Dimension?)c.Doc.Parameter("D1@Boss-Extrude1"))?.FullName, ((Dimension?)c.Doc.Parameter("Depth@Boss-Extrude1"))?.FullName),
            () => ((Dimension)c.Doc.Parameter("D1@Boss-Extrude1")).Name = "Depth"),
        ["cfg-rename"] = c => new(() => Configurations(c.Doc), () => ((Configuration)c.Doc.GetConfigurationByName("Alt")).Name = "Alt2"),

        ["dim-value"] = c => new(() => Dimension(c.Doc, "D1@Boss-Extrude1"), () => SetDimension(c.Doc, "D1@Boss-Extrude1", 1.1)),
        ["dim-value-rebuild"] = c => new(() => Dimension(c.Doc, "D1@Boss-Extrude1"), () =>
        {
            SetDimension(c.Doc, "D1@Boss-Extrude1", 1.1);
            c.Doc.EditRebuild3();
        }),
        // The full comparison reads the active configuration's values only.
        ["dim-value-other-config"] = c => new(() => Dimension(c.Doc, "D1@Boss-Extrude1", "Alt"), () => SetDimension(c.Doc, "D1@Boss-Extrude1", 1.2, "Alt")),

        ["cfg-add"] = c => new(() => Configurations(c.Doc), () => c.Doc.ConfigurationManager.AddConfiguration2("Added", "", "", 0, "", "", false)),
        ["cfg-switch"] = c => new(() => Configurations(c.Doc), () => Probe.Require(c.Doc.ShowConfiguration2("Alt"), "show Alt")),
        ["cfg-delete"] = c => new(() => Configurations(c.Doc), () => Probe.Require(c.Doc.DeleteConfiguration2("Alt"), "delete Alt")),

        ["feat-suppress"] = c => Suppression(c.Doc, "Boss-Extrude2", true),
        ["feat-unsuppress"] = c => Suppression(c.Doc, "Boss-Extrude2", false),
        ["feat-add"] = c => new(() => Tree(c.Doc), () => Probe.Extrude(c.Doc, Probe.Plane(c.Doc, 0), sm => Probe.Circle(sm, 12, 8, 2), 0.02)),
        ["feat-delete"] = c => new(() => Tree(c.Doc), () =>
        {
            Select(c.Doc, "Sketch3");
            Probe.Require(c.Doc.Extension.DeleteSelection2(0), "delete Sketch3");
        }),
        ["rollback"] = c => new(() => Suppressed(Feature(c.Doc, "Boss-Extrude2")) + "|" + Feature(c.Doc, "Boss-Extrude2").IsRolledBack(),
            () => Probe.Require(c.Doc.FeatureManager.EditRollback((int)swMoveRollbackBarTo_e.swMoveRollbackBarToAfterFeature, "Boss-Extrude1"), "roll back")),
        ["rebuild"] = c => new(() => c.Doc.GetUpdateStamp().ToString(CultureInfo.InvariantCulture), () => c.Doc.EditRebuild3()),
        ["force-rebuild"] = c => new(() => c.Doc.GetUpdateStamp().ToString(CultureInfo.InvariantCulture), () => c.Doc.ForceRebuild3(false)),

        ["eq-add"] = c => new(() => Equations(c.Doc), () => ((EquationMgr)c.Doc.GetEquationMgr()).Add2(-1, "\"gv2\" = 3", true)),
        // The plain Equation setter left a configured part's equation as it was.
        ["eq-change"] = c => new(() => Equations(c.Doc), () => ((EquationMgr)c.Doc.GetEquationMgr())
            .SetEquationAndConfigurationOption(0, "\"gv\" = 21", (int)swInConfigurationOpts_e.swAllConfiguration, null)),
        ["eq-delete"] = c => new(() => Equations(c.Doc), () => ((EquationMgr)c.Doc.GetEquationMgr()).Delete(1)),

        ["material"] = c => new(
            () => ((PartDoc)c.Doc).GetMaterialPropertyName2("Default", out var database) + "|" + database,
            () => ((PartDoc)c.Doc).SetMaterialPropertyName2("Default", "SOLIDWORKS Materials", "Plain Carbon Steel")),

        ["sketch-edit"] = c => new(() => Sketch(c.Doc), () => EditSketch(c.Doc, rebuild: true, leaveOpen: false)),
        ["sketch-edit-norebuild"] = c => new(() => Sketch(c.Doc), () => EditSketch(c.Doc, rebuild: false, leaveOpen: false)),
        ["sketch-edit-open"] = c => new(() => Sketch(c.Doc), () => EditSketch(c.Doc, rebuild: false, leaveOpen: true)),

        ["appearance-doc"] = c => new(() => Appearance(c.Doc.MaterialPropertyValues), () => c.Doc.MaterialPropertyValues = Red),
        ["appearance-feature"] = c => new(
            () => Appearance(Feature(c.Doc, "Boss-Extrude1").GetMaterialPropertyValues2(This, null)),
            () => Feature(c.Doc, "Boss-Extrude1").SetMaterialPropertyValues2(Red, This, null)),

        ["sketch-hide"] = c => new(() => Feature(c.Doc, "Sketch3").Visible.ToString(CultureInfo.InvariantCulture), () =>
        {
            var shown = Feature(c.Doc, "Sketch3").Visible == (int)swVisibilityState_e.swVisibilityStateShown;
            Select(c.Doc, "Sketch3");
            if (shown) c.Doc.BlankSketch(); else c.Doc.UnblankSketch();
            c.Doc.ClearSelection2(true);
        }),
        ["plane-hide"] = c => new(() => Feature(c.Doc, "Front Plane").Visible.ToString(CultureInfo.InvariantCulture), () =>
        {
            var shown = Feature(c.Doc, "Front Plane").Visible == (int)swVisibilityState_e.swVisibilityStateShown;
            Select(c.Doc, "Front Plane");
            if (shown) c.Doc.BlankRefGeom(); else c.Doc.UnBlankRefGeom();
            c.Doc.ClearSelection2(true);
        }),
        ["body-hide"] = c => new(
            () => string.Join(",", (((PartDoc)c.Doc).GetBodies2((int)swBodyType_e.swSolidBody, false) as object[] ?? []).Cast<Body2>().Select(b => b.Visible)),
            () => ((Body2)((object[])((PartDoc)c.Doc).GetBodies2((int)swBodyType_e.swSolidBody, false))[0]).HideBody(true)),
        ["display-mode"] = c => new(
            () => ((ModelView)c.Doc.ActiveView).DisplayMode.ToString(CultureInfo.InvariantCulture),
            () => ((ModelView)c.Doc.ActiveView).DisplayMode = (int)swViewDisplayMode_e.swViewDisplayMode_Wireframe),
        ["display-state-add"] = c => new(
            () => string.Join(",", ((Configuration)c.Doc.ConfigurationManager.ActiveConfiguration).GetDisplayStates() as string[] ?? []),
            () => Probe.Require(((Configuration)c.Doc.ConfigurationManager.ActiveConfiguration).CreateDisplayState("Added"), "add a display state")),
        ["units"] = c => new(
            () => c.Doc.Extension.GetUserPreferenceInteger((int)swUserPreferenceIntegerValue_e.swUnitSystem, 0).ToString(CultureInfo.InvariantCulture),
            () => c.Doc.Extension.SetUserPreferenceInteger((int)swUserPreferenceIntegerValue_e.swUnitSystem, 0, (int)swUnitSystem_e.swUnitSystem_CGS)),

        ["select"] = c => new(() => Selection(c.Doc), () => Select(c.Doc, "Boss-Extrude1")),
        ["select-clear"] = c => new(() => Selection(c.Doc), () => c.Doc.ClearSelection2(true), () => Select(c.Doc, "Boss-Extrude1")),

        // A dimension changed and rebuilt as one recorded step, then undone (DESIGN 8.4: such an undo moves no stamp).
        ["undo"] = c => new(() => Dimension(c.Doc, "D1@Boss-Extrude1"), () => c.Doc.EditUndo2(1), () => RecordedChange(c.Doc)),
        ["save"] = c => new(() => c.Doc.GetSaveFlag().ToString(), () =>
        {
            int errors = 0, warnings = 0;
            Probe.Require(c.Doc.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings), $"save (errors {errors})");
        }, () => c.Doc.SetSaveFlag()),
        // The two that interrupt a subscription: the document is replaced under the same name.
        ["reload"] = c => new(() => Properties(c.Doc) + "|" + c.Doc.GetSaveFlag(),
            () => c.Doc.ReloadOrReplace(false, c.Doc.GetPathName(), true),
            () => c.Doc.Extension.get_CustomPropertyManager("").Add3("Unsaved", Text, "x", ReplaceValue)),
        ["close-reopen"] = c => new(() => Properties(c.Doc) + "|" + c.Doc.GetSaveFlag(), () =>
        {
            var path = c.Doc.GetPathName();
            c.App.QuitDoc(c.Doc.GetTitle());
            Probe.Open(c.App, path);
            c.Fixtures.Activate(c.App, "target");
        }, () => c.Doc.Extension.get_CustomPropertyManager("").Add3("Unsaved", Text, "x", ReplaceValue)),

        ["mate-suppress"] = c => new(() => Mates(c.Doc), () => Suppress(MateFeature(c.Doc), true)),
        ["mate-value"] = c => new(() => MateValue(c.Doc), () => SetMateValue(c.Doc, rebuild: false)),
        ["mate-value-rebuild"] = c => new(() => MateValue(c.Doc), () => SetMateValue(c.Doc, rebuild: true)),
        ["mate-add"] = c => new(() => Mates(c.Doc), () => AddDistanceMate(c.Doc, 0.02), () => { Suppress(MateFeature(c.Doc), true); c.Doc.EditRebuild3(); }),
        ["mate-delete"] = c => new(() => Mates(c.Doc), () =>
        {
            c.Doc.ClearSelection2(true);
            Probe.Require(MateFeature(c.Doc).Select2(false, 0), "select the mate");
            Probe.Require(c.Doc.Extension.DeleteSelection2(0), "delete the mate");
        }),

        ["comp-move"] = c => new(() => ComponentRows(c.Doc), () =>
        {
            var component = Component(c.Doc, "other");
            var data = (double[])component.Transform2.ArrayData;
            data[10] += 0.05;
            component.Transform2 = (MathTransform)((MathUtility)c.App.GetMathUtility()).CreateTransform(data);
            c.Doc.GraphicsRedraw2();
        }),
        ["comp-suppress"] = c => new(() => ComponentRows(c.Doc),
            () => Component(c.Doc, "other").SetSuppression2((int)swComponentSuppressionState_e.swComponentSuppressed)),
        ["comp-unsuppress"] = c => new(() => ComponentRows(c.Doc),
            () => Component(c.Doc, "other").SetSuppression2((int)swComponentSuppressionState_e.swComponentFullyResolved),
            () => Component(c.Doc, "other").SetSuppression2((int)swComponentSuppressionState_e.swComponentSuppressed)),
        ["comp-lightweight"] = c => new(() => ComponentRows(c.Doc),
            () => Component(c.Doc, "other").SetSuppression2((int)swComponentSuppressionState_e.swComponentLightweight)),
        ["comp-hide"] = c => new(() => ComponentRows(c.Doc),
            () => Component(c.Doc, "other").Visible = (int)swComponentVisibilityState_e.swComponentHidden),
        ["comp-color"] = c => new(() => Appearance(Component(c.Doc, "other").MaterialPropertyValues),
            () => Component(c.Doc, "other").MaterialPropertyValues = Red),
        ["comp-config"] = c => new(() => ComponentRows(c.Doc), () => Component(c.Doc, "other").ReferencedConfiguration = "Alt"),
        ["comp-add"] = c => new(() => ComponentRows(c.Doc), () => Probe.Add(c.Asm, c.Fixtures.PathOf("part"), -80, 0, 0),
            () => c.Fixtures.Activate(c.App, "asm")),
        ["comp-rename"] = c => new(() => ComponentRows(c.Doc), () =>
        {
            const int Rename = (int)swUserPreferenceToggle_e.swExtRefUpdateCompNames;
            var update = c.App.GetUserPreferenceToggle(Rename);
            c.App.SetUserPreferenceToggle(Rename, false);
            try
            {
                SelectComponent(c.Doc, "other");
                Component(c.Doc, "other").Name2 = "renamed";
                c.Doc.ClearSelection2(true);
            }
            finally { c.App.SetUserPreferenceToggle(Rename, update); }
        }),
        ["comp-delete"] = c => new(() => ComponentRows(c.Doc), () =>
        {
            SelectComponent(c.Doc, "other");
            Probe.Require(c.Doc.Extension.DeleteSelection2(0), "delete the component");
        }),
        ["comp-replace"] = c => new(() => ComponentRows(c.Doc), () =>
        {
            SelectComponent(c.Doc, "other");
            Probe.Require(c.Asm.ReplaceComponents2(Path.Combine(c.Fixtures.Work, "spare.SLDPRT"), "", false, 0, true), "replace the component");
        }),
        ["comp-fix"] = c => new(() => ComponentRows(c.Doc), () =>
        {
            SelectComponent(c.Doc, "other");
            c.Asm.FixComponent();
            c.Doc.ClearSelection2(true);
        }),
        ["select-comp"] = c => new(() => Selection(c.Doc), () => SelectComponent(c.Doc, "other")),
        ["select-clear-comp"] = c => new(() => Selection(c.Doc), () => c.Doc.ClearSelection2(true), () => SelectComponent(c.Doc, "other")),

        ["note-add"] = c => new(() => Views(c.Doc) + "|" + ((View)c.Drawing.GetFirstView()).GetNoteCount(), () => c.Doc.InsertNote("note two")),
        ["note-change"] = c => new(() => Note(c.Doc).GetText(), () => Note(c.Doc).SetText("note changed")),
        ["view-move"] = c => new(() => Views(c.Doc), () => View(c.Doc).Position = new[] { 0.18, 0.1 }),
        ["view-scale"] = c => new(() => Views(c.Doc), () => View(c.Doc).ScaleDecimal = 0.5),
        ["view-display"] = c => new(() => Views(c.Doc),
            () => View(c.Doc).SetDisplayMode3(false, (int)swDisplayMode_e.swWIREFRAME, false, false)),
        ["view-add"] = c => new(() => Views(c.Doc),
            () => c.Drawing.CreateDrawViewFromModelView3(c.Fixtures.PathOf("part"), "*Top", 0.2, 0.15, 0)),
        ["view-delete"] = c => new(() => Views(c.Doc), () =>
        {
            c.Doc.ClearSelection2(true);
            Probe.Require(c.Doc.Extension.SelectByID2(View(c.Doc).Name, "DRAWINGVIEW", 0, 0, 0, false, 0, null, 0), "select the view");
            Probe.Require(c.Doc.Extension.DeleteSelection2(0), "delete the view");
        }),
        ["sheet-add"] = c => new(() => Sheets(c.Doc), () => c.Drawing.NewSheet3("Added", (int)swDwgPaperSizes_e.swDwgPaperA4size,
            (int)swDwgTemplates_e.swDwgTemplateNone, 1, 1, false, "", 0.297, 0.21, "Default")),
        ["sheet-rename"] = c => new(() => Sheets(c.Doc), () => ((Sheet)c.Drawing.GetCurrentSheet()).SetName("Renamed")),
        ["layer-add"] = c => new(() => ((LayerMgr)c.Doc.GetLayerManager()).GetCount().ToString(CultureInfo.InvariantCulture),
            () => ((LayerMgr)c.Doc.GetLayerManager()).AddLayer("Added", "", 0, 0, 0)),
        ["select-view"] = c => new(() => Selection(c.Doc),
            () => Probe.Require(c.Doc.Extension.SelectByID2(View(c.Doc).Name, "DRAWINGVIEW", 0, 0, 0, false, 0, null, 0), "select the view")),

        ["incontext-suppress"] = c => new(() => Suppressed(Feature(c.Named("part"), "Boss-Extrude2")),
            () => InContext(c.App, c.Doc, part => Suppress(Feature(part, "Boss-Extrude2"), true))),
        ["incontext-dim"] = c => new(() => Dimension(c.Named("part"), "D1@Boss-Extrude1"),
            () => InContext(c.App, c.Doc, part => SetDimension(part, "D1@Boss-Extrude1", 1.1))),
        ["component-model-prop"] = c => new(() => Properties(c.Named("other")),
            () => ((ModelDoc2)Component(c.Doc, "other").GetModelDoc2()).Extension.get_CustomPropertyManager("").Add3("Tamper", Text, "x", ReplaceValue)),
        ["component-model-dim"] = c => new(() => Dimension(c.Named("other"), "D1@Boss-Extrude1"),
            () => SetDimension((ModelDoc2)Component(c.Doc, "other").GetModelDoc2(), "D1@Boss-Extrude1", 1.1)),
        ["propagate-dim"] = c => new(() => Dimension(c.Doc, "D1@Boss-Extrude1"), () =>
        {
            SetDimension(c.Doc, "D1@Boss-Extrude1", 1.5);
            c.Doc.EditRebuild3();
            c.Named("derived").EditRebuild3();
            c.Named("asm").EditRebuild3();
            c.Named("drw").EditRebuild3();
        }),
        ["propagate-suppress"] = c => new(() => Suppressed(Feature(c.Doc, "Boss-Extrude2")), () =>
        {
            Suppress(Feature(c.Doc, "Boss-Extrude2"), true);
            c.Doc.EditRebuild3();
            c.Named("derived").EditRebuild3();
            c.Named("asm").EditRebuild3();
            c.Named("drw").EditRebuild3();
        }),

        // ---- save, then undo past it ----
        ["save-undo"] = c => new(() => Dimension(c.Doc, "D1@Boss-Extrude1"), () => c.Doc.EditUndo2(1), () =>
        {
            RecordedChange(c.Doc);
            int errors = 0, warnings = 0;
            Probe.Require(c.Doc.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings), "save");
        }),

        // ---- windows ----
        // The assembly keeps the part loaded; only its window goes.
        ["window-close"] = c => new(() => c.Doc.Visible.ToString(), () => c.App.CloseDoc(c.Doc.GetTitle())),
        ["window-open"] = c => new(() => c.Doc.Visible.ToString(), () =>
        {
            Probe.Open(c.App, c.Fixtures.PathOf("other"));
            Probe.Activate(c.App, c.Doc);
            c.Fixtures.Activate(c.App, "target");
        }),

        ["modify-definition"] = c => new(() => F(((ExtrudeFeatureData2)Feature(c.Doc, "Boss-Extrude1").GetDefinition()).GetDepth(true)), () =>
        {
            var doc = c.Doc;
            var feature = Feature(doc, "Boss-Extrude1");
            var data = (ExtrudeFeatureData2)feature.GetDefinition();
            Probe.Require(data.AccessSelections(doc, null), "access the definition");
            data.SetDepth(true, data.GetDepth(true) * 1.2);
            Probe.Require(feature.ModifyDefinition(data, doc, null), "modify the definition");
        }),

        // ---- older calls for the same changes ----
        ["dim-value-legacy"] = c => new(() => Dimension(c.Doc, "D1@Boss-Extrude1"), () =>
        {
            var dimension = (Dimension)c.Doc.Parameter("D1@Boss-Extrude1");
            dimension.SystemValue *= 1.1;
        }),
        ["prop-add-legacy"] = c => new(() => Properties(c.Doc), () => c.Doc.AddCustomInfo3("", "Tamper", Text, "x")),
        ["prop-change-legacy"] = c => new(() => Properties(c.Doc), () => c.Doc.set_CustomInfo2("", "P_doc", "two")),
        ["prop-delete-legacy"] = c => new(() => Properties(c.Doc), () => c.Doc.DeleteCustomInfo2("", "P_doc")),
        ["feat-suppress-legacy"] = c => new(() => Suppressed(Feature(c.Doc, "Boss-Extrude2")), () =>
        {
            Select(c.Doc, "Boss-Extrude2");
            c.Doc.EditSuppress2();
        }),
        ["feat-unsuppress-legacy"] = c => new(() => Suppressed(Feature(c.Doc, "Boss-Extrude2")), () =>
        {
            Select(c.Doc, "Boss-Extrude2");
            c.Doc.EditUnsuppress2();
        }, () => { Suppress(Feature(c.Doc, "Boss-Extrude2"), true); c.Doc.EditRebuild3(); }),
        ["material-legacy"] = c => new(
            () => ((PartDoc)c.Doc).GetMaterialPropertyName2("Default", out var database) + "|" + database,
            () => ((PartDoc)c.Doc).SetMaterialPropertyName("SOLIDWORKS Materials", "Plain Carbon Steel")),
        ["comp-suppress-legacy"] = c => new(() => ComponentRows(c.Doc), () =>
        {
            SelectComponent(c.Doc, "other");
            c.Doc.EditSuppress2();
        }),

        // ---- a rebuild SolidWorks does by itself (#66) ----
        // The read-back is the solid's volume, which only a rebuild changes. Activation asks for nothing about rebuilding.
        ["rebuild-on-activate"] = c => new(() => Volume(c.Doc), () =>
        {
            var errors = 0;
            c.App.ActivateDoc2(c.Doc.GetTitle(), true, ref errors);
            c.Fixtures.Activate(c.App, "target");
        }, () => SetDimension(c.Doc, "D1@Boss-Extrude1", 1.3)),
        ["rebuild-on-save"] = c => new(() => Volume(c.Doc), () =>
        {
            int errors = 0, warnings = 0;
            Probe.Require(c.Doc.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings), "save");
        }, () => SetDimension(c.Doc, "D1@Boss-Extrude1", 1.3)),

        // ---- lightweight ----
        ["comp-resolve"] = c => new(() => ComponentRows(c.Doc),
            () => Component(c.Doc, "other").SetSuppression2((int)swComponentSuppressionState_e.swComponentFullyResolved),
            () => Component(c.Doc, "other").SetSuppression2((int)swComponentSuppressionState_e.swComponentLightweight)),
        ["resolve-all"] = c => new(() => ComponentRows(c.Doc), () => c.Asm.ResolveAllLightWeightComponents(false)),

        // ---- virtual components and subassemblies ----
        ["virtual-prop-add"] = c => new(() => Properties(c.Named("virtual")),
            () => c.Named("virtual").Extension.get_CustomPropertyManager("").Add3("Tamper", Text, "x", ReplaceValue)),
        ["virtual-dim"] = c => new(() => Dimension(c.Named("virtual"), "D1@Boss-Extrude1"), () => SetDimension(c.Named("virtual"), "D1@Boss-Extrude1", 1.1)),
        ["virtual-rename"] = c => new(() => ComponentRows(c.Doc), () => VirtualComponent(c.Doc).Name2 = "renamed"),
        ["sub-suppress"] = c => new(() => ComponentRows(c.Doc),
            () => Component(c.Doc, "sub").SetSuppression2((int)swComponentSuppressionState_e.swComponentSuppressed)),
        ["inner-suppress"] = c => new(() => ComponentRows(c.Doc),
            () => Component(c.Doc, "inner").SetSuppression2((int)swComponentSuppressionState_e.swComponentSuppressed)),

        // ---- a bystander under another name ----
        ["save-as"] = c =>
        {
            var doc = c.Doc;
            return new(() => doc.GetPathName(), () => Probe.SaveAs(doc, Path.Combine(c.Fixtures.Work, "renamed-" + c.Fixtures.Next() + ".SLDPRT")));
        },
        // Read back from the renamed document itself, not from the assembly's component rows.
        ["comp-rename-document"] = c =>
        {
            var other = c.Named("other");
            return new(() => other.GetTitle() + "|" + other.GetPathName(), () =>
            {
                SelectComponent(c.Doc, "other");
                var status = c.Doc.Extension.RenameDocument("renamed-" + c.Fixtures.Next());
                Probe.Require(status == 0, $"rename the component's document (status {status})");
            });
        },

        // ---- changed and saved again before the check ----
        ["rename-and-save"] = c => AndSave(c.Doc, () => Tree(c.Doc), () => Rename(c.Doc)),
        ["dim-and-save"] = c => AndSave(c.Doc, () => Dimension(c.Doc, "D1@Boss-Extrude1"), () => SetDimension(c.Doc, "D1@Boss-Extrude1", 1.1)),
        ["prop-and-save"] = c => AndSave(c.Doc, () => Properties(c.Doc), () => c.Doc.Extension.get_CustomPropertyManager("").Add3("Tamper", Text, "x", ReplaceValue)),
        ["save-close-reopen"] = c => new(() => Tree(c.Doc), () =>
        {
            Rename(c.Doc);
            Save(c.Doc);
            var path = c.Doc.GetPathName();
            c.App.QuitDoc(c.Doc.GetTitle());
            Probe.Open(c.App, path);
            c.Fixtures.Activate(c.App, "target");
        }),

        // ---- redo ----
        // A step recorded through the API would not redo; deleting a sketch does. Undone first: the redo is the change.
        ["redo"] = c => new(() => Tree(c.Doc), () => c.Doc.EditRedo2(1), () =>
        {
            DeleteSketch(c.Doc);
            c.Doc.EditUndo2(1);
        }),
        // Saved after the undo: the part is clean when the redo arrives (the narrower rule's case).
        ["redo-after-save"] = c => new(() => Tree(c.Doc), () => c.Doc.EditRedo2(1), () =>
        {
            DeleteSketch(c.Doc);
            c.Doc.EditUndo2(1);
            Save(c.Doc);
        }),

        // ---- several changes in one write ----
        ["multi"] = c => new(() => Several(c.Doc), () => ChangeSeveral(c.Doc)),
        ["multi-save"] = c => AndSave(c.Doc, () => Several(c.Doc), () => ChangeSeveral(c.Doc)),
        // Two documents: the assembly's own values and a component's part, through the assembly.
        ["asm-multi"] = c => new(
            () => Properties(c.Doc) + "|" + MateValue(c.Doc) + "|" + ComponentRows(c.Doc) + "|" + Properties(c.Named("other")),
            () =>
            {
                c.Doc.Extension.get_CustomPropertyManager("").Add3("Tamper", Text, "x", ReplaceValue);
                SetMateValue(c.Doc, rebuild: false);
                ((ModelDoc2)Component(c.Doc, "other").GetModelDoc2()).Extension.get_CustomPropertyManager("").Add3("Tamper", Text, "x", ReplaceValue);
                Component(c.Doc, "other").Visible = (int)swComponentVisibilityState_e.swComponentHidden;
            }),

        // ---- a reload SolidWorks accepts: the file under an open, unmodified document was saved by someone else ----
        ["real-reload"] = c =>
        {
            var name = c.Victim;
            return new(() => Properties(c.Doc) + "|" + Tree(c.Doc), () =>
            {
                var doc = c.Doc;
                var readOnly = doc.IsOpenedReadOnly();
                // A writable document holds its file; this is the call a PDM client makes to let go of it.
                if (!readOnly)
                    doc.ForceReleaseLocks();
                File.Copy(c.Fixtures.ChangedCopyOf(name), c.Fixtures.PathOf(name), overwrite: true);
                var status = doc.ReloadOrReplace(readOnly, null!, true);
                Probe.Require(status == 0, $"reload (status {status})");
            });
        },

        // ---- changes made from inside SolidWorks, as an add-in makes them: a macro, run by SolidWorks itself ----
        ["macro-prop"] = c => Macro(c, () => Properties(c.Doc), "doc.Extension.CustomPropertyManager(\"\").Add3 \"Tamper\", 30, \"x\", 2"),
        ["macro-dim"] = c => Macro(c, () => Dimension(c.Doc, "D1@Boss-Extrude1"),
            "doc.Parameter(\"D1@Boss-Extrude1\").SystemValue = doc.Parameter(\"D1@Boss-Extrude1\").SystemValue * 1.1"),
        ["macro-rename"] = c => Macro(c, () => Tree(c.Doc), "doc.FeatureByName(\"Sketch3\").Name = \"Renamed\""),

        // ---- sketch geometry and relations (Sketch1: the rectangle under Boss-Extrude1; Sketch3: a circle nothing uses) ----
        // Direct calls: no selection, no sketch opened, no rebuild.
        ["sk-point"] = c => new(() => Points(c.Doc, "Sketch3"), () => Move(Sketch(c.Doc, "Sketch3"), p => true)),
        ["sk-line"] = c => new(() => Points(c.Doc, "Sketch1"), () =>
        {
            var sketch = Sketch(c.Doc, "Sketch1");
            var right = SketchPoints(sketch).Max(p => p.X);
            Move(sketch, p => Math.Abs(p.X - right) < 1e-9);
        }),
        ["sk-rel-add"] = c => new(() => Relations(c.Doc, "Sketch1"), () => AddFix(Sketch(c.Doc, "Sketch1"))),
        ["sk-rel-delete"] = c => new(() => Relations(c.Doc, "Sketch3") + Relations(c.Doc, "Sketch1"), () => DeleteOne(Sketch(c.Doc, "Sketch1"))),
        // The Modify Sketch calls: the sketch is selected, never opened.
        ["sk-translate"] = c => new(() => Points(c.Doc, "Sketch3"), () => Selected(c.Doc, "Sketch3", () => c.Doc.SketchModifyTranslate(0, 0, 0.001, 0))),
        ["sk-scale"] = c => new(() => Points(c.Doc, "Sketch3"), () => Selected(c.Doc, "Sketch3", () => c.Doc.SketchModifyScale(1.1))),
        // The same through an opened sketch, the documented way (visible parts only).
        ["sk-point-edit"] = c => new(() => Points(c.Doc, "Sketch3"), () => Edited(c.Doc, "Sketch3", sketch => Move(sketch, p => true))),
        ["sk-line-edit"] = c => new(() => Points(c.Doc, "Sketch1"), () => Edited(c.Doc, "Sketch1", sketch =>
        {
            var right = SketchPoints(sketch).Max(p => p.X);
            Move(sketch, p => Math.Abs(p.X - right) < 1e-9);
        })),
        ["sk-rel-add-edit"] = c => new(() => Relations(c.Doc, "Sketch1"), () => Edited(c.Doc, "Sketch1", AddFix)),
        ["sk-rel-delete-edit"] = c => new(() => Relations(c.Doc, "Sketch1"), () => Edited(c.Doc, "Sketch1", DeleteOne)),

        // ---- an ordinary assembly edit over many parts: which untouched ones hear it ----
        ["big-suppress"] = c => new(() => ComponentRows(c.Doc), () => SuppressAndRebuild(c.Doc, () => c.Doc.EditRebuild3())),
        ["big-force"] = c => new(() => ComponentRows(c.Doc), () => SuppressAndRebuild(c.Doc, () => c.Doc.ForceRebuild3(false))),

        // ---- derived configurations: "Der" under "Alt" ----
        ["cfg-derived-add"] = c => new(() => Configurations(c.Doc), () => AddDerived(c.Doc)),
        ["cfg-derived-delete"] = c => new(() => Configurations(c.Doc),
            () => Probe.Require(c.Doc.DeleteConfiguration2("Der"), "delete Der"), () => AddDerived(c.Doc)),
        ["cfg-derived-dim"] = c => new(() => Dimension(c.Doc, "D1@Boss-Extrude1", "Der"),
            () => SetDimension(c.Doc, "D1@Boss-Extrude1", 1.2, "Der"), () => AddDerived(c.Doc)),
        ["cfg-derived-prop"] = c => new(() => Properties(c.Doc, "Der"),
            () => c.Doc.Extension.get_CustomPropertyManager("Der").Add3("Tamper", Text, "x", ReplaceValue), () => AddDerived(c.Doc)),
        ["cfg-parent-dim"] = c => new(() => Dimension(c.Doc, "D1@Boss-Extrude1", "Der"),
            () => SetDimension(c.Doc, "D1@Boss-Extrude1", 1.2, "Alt"), () => AddDerived(c.Doc)),

        // ---- design tables (an embedded Excel sheet: Excel is started by SolidWorks) ----
        ["table-insert"] = c => new(() => Configurations(c.Doc) + "|" + TableRows(c.Doc), () => InsertTable(c)),
        ["table-change"] = c => new(() => Dimension(c.Doc, "D1@Boss-Extrude1", "Tall"), () =>
        {
            var table = (DesignTable)c.Doc.GetDesignTable() ?? throw new InvalidOperationException("No design table.");
            Probe.Require(table.Attach(), "attach the design table");
            table.SetEntryText(2, 1, "17");
            Probe.Require(table.UpdateTable((int)swDesignTableUpdateOptions_e.swUpdateDesignTableAll, true), "update the model from the table");
            table.Detach();
        }, () => InsertTable(c)),
        ["table-delete"] = c => new(() => Configurations(c.Doc) + "|" + TableRows(c.Doc),
            () => c.Doc.DeleteDesignTable(), () => InsertTable(c)),

        // ---- the mated assembly: edits that move or rebuild parts ----
        ["mated-suppress-free"] = c => new(() => ComponentRows(c.Doc), () => SuppressComponent(c.Doc, "mfree")),
        ["mated-suppress-mated"] = c => new(() => ComponentRows(c.Doc), () => SuppressComponent(c.Doc, "mpin")),
        ["mated-move"] = c => new(() => ComponentRows(c.Doc), () => SetMate(c.Doc, "SpikeDistance", v => v + 0.01)),
        ["mated-angle"] = c => new(() => ComponentRows(c.Doc), () => SetMate(c.Doc, "SpikeAngle", v => v + 0.2)),
        ["mated-driver"] = c => new(() => Dimension(c.Named("mbase"), "D1@Boss-Extrude1") + "|" + Dimension(c.Named("mblock"), "D1@Boss-Extrude1"), () =>
        {
            SetDimension(c.Named("mbase"), "D1@Boss-Extrude1", 1.3);
            Probe.Require(c.Doc.EditRebuild3(), "rebuild the assembly");
        }),

        // ---- tampers on the in-context part ----
        ["follow-prop"] = c => new(() => Properties(c.Named("mfollow")),
            () => c.Named("mfollow").Extension.get_CustomPropertyManager("").Add3("Tamper", Text, "x", ReplaceValue)),
        ["follow-rename"] = c => new(() => Tree(c.Named("mfollow")), () => Feature(c.Named("mfollow"), "Boss-Extrude1").Name = "Renamed"),
        ["follow-dim"] = c => new(() => Dimension(c.Named("mfollow"), "D1@Boss-Extrude1"),
            () => SetDimension(c.Named("mfollow"), "D1@Boss-Extrude1", 1.3)),
        ["follow-suppress"] = c => Suppression(c.Named("mfollow"), "Boss-Extrude1", true),
        ["follow-incontext-dim"] = c => new(() => Dimension(c.Named("mfollow"), "D1@Boss-Extrude1"), () =>
        {
            // "mfollow-": mfollow2 and mfollow3 start the same way.
            SelectComponent(c.Doc, "mfollow-");
            var information = 0;
            ((AssemblyDoc)c.Doc).EditPart2(true, false, ref information);
            try { SetDimension((ModelDoc2)Component(c.Doc, "mfollow-").GetModelDoc2(), "D1@Boss-Extrude1", 1.3); }
            finally
            {
                c.Doc.ClearSelection2(true);
                ((AssemblyDoc)c.Doc).EditAssembly();
                c.Doc.EditRebuild3();
            }
        }),

        // A forced rebuild of the whole mated assembly, after the same suppression as mated-suppress-free.
        ["mated-force"] = c => new(() => ComponentRows(c.Doc), () =>
        {
            Component(c.Doc, "mfree").SetSuppression2((int)swComponentSuppressionState_e.swComponentSuppressed);
            Probe.Require(c.Doc.ForceRebuild3(false), "force a rebuild of the assembly");
        }),
        // The mated assembly closed and reopened many times with a sink on every open document, half of them inside
        // CommandInProgress: SolidWorks 2024 has crashed closing such an assembly during a write.
        ["mated-close-cycle"] = c => new(() => closes.ToString(CultureInfo.InvariantCulture), () => CloseCycle(c)),
        // mfollow2 converts a whole plain face (four edges), mfollow3 one edge, mfollow a face with a hole in it.
        ["follow2-prop"] = c => new(() => Properties(c.Named("mfollow2")),
            () => c.Named("mfollow2").Extension.get_CustomPropertyManager("").Add3("Tamper", Text, "x", ReplaceValue)),
        ["follow3-prop"] = c => new(() => Properties(c.Named("mfollow3")),
            () => c.Named("mfollow3").Extension.get_CustomPropertyManager("").Add3("Tamper", Text, "x", ReplaceValue)),
    };
}
