using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Spikes;
using SwAgent.Spikes.Spike11;

namespace SwAgent.Spikes.Spike13;

internal sealed partial class Experiments
{
    private sealed record PartNames(string Path, string Cut, string Sketch, string Pattern);

    private sealed record FeatureRead(string Name, string Type, bool? Suppressed, bool SuppressedSimple, bool RolledBack,
        string Content);

    // A boss, a cut from a dimensioned sketch, a fillet, and a linear pattern of a second boss.
    private PartNames BuildFeatures(ISldWorks app, string folder)
    {
        string path = Path.Combine(folder, "features.SLDPRT");
        var doc = p.NewPart(app);
        Probe.Extrude(doc, Probe.Plane(doc, 0), sm => Probe.Rect(sm, 0, 0, 40, 30), 10 * Probe.Mm);

        const int dimensionPrompt = (int)swUserPreferenceToggle_e.swInputDimValOnCreate;
        bool prompt = app.GetUserPreferenceToggle(dimensionPrompt);
        app.SetUserPreferenceToggle(dimensionPrompt, false);
        Feature cut;
        string cutSketch = "";
        try
        {
            doc.ClearSelection2(true);
            Probe.Require(Probe.Plane(doc, 0).Select2(false, 0), "select the cut plane");
            var sketches = doc.SketchManager;
            sketches.InsertSketch(true);
            var lines = sketches.CreateCornerRectangle(-0.012, -0.006, 0, -0.002, 0.006, 0) as object[]
                ?? throw new InvalidOperationException("No rectangle.");
            doc.ClearSelection2(true);
            Probe.Require(((SketchSegment)lines[0]).Select4(false, null), "select a line");
            Probe.Require(doc.AddDimension2(-0.007, 0.012, 0) is not null, "dimension the line");
            sketches.InsertSketch(true);
            var sketch = (Feature)doc.FeatureByPositionReverse(0);
            cutSketch = sketch.Name;
            cut = Cut(doc, sketch, reverse: false) ?? Cut(doc, sketch, reverse: true)
                ?? throw new InvalidOperationException("The cut was not made.");
        }
        finally { app.SetUserPreferenceToggle(dimensionPrompt, prompt); }

        var edge = VerticalEdge(doc, 0.02, 0.015);
        doc.ClearSelection2(true);
        Probe.Require(((Entity)edge).Select4(false, null), "select the fillet edge");
        _ = doc.FeatureManager.FeatureFillet3(195, 0.002, 0.01, 0, 0, 0, 0, null, null, null, null, null, null, null)
            ?? throw new InvalidOperationException("The fillet was not made.");

        var seed = Probe.Extrude(doc, Probe.Plane(doc, 0), sm => Probe.Circle(sm, 8, 0, 2), 14 * Probe.Mm);
        var direction = VerticalEdge(doc, -0.02, 0.015);
        doc.ClearSelection2(true);
        var manager = (SelectionMgr)doc.SelectionManager;
        var data = (SelectData)manager.CreateSelectData();
        data.Mark = 1;
        Probe.Require(((Entity)direction).Select4(false, data) && seed.Select2(true, 4), "select the pattern inputs");
        var pattern = doc.FeatureManager.FeatureLinearPattern5(2, 0.005, 1, 0.01, false, false, "NULL", "NULL", false, false,
            false, false, false, false, false, false, false, false, 0, 0, false, false)
            ?? throw new InvalidOperationException("The pattern was not made.");
        doc.EditRebuild3();
        Probe.SaveAs(doc, path);
        return new(path, cut.Name, cutSketch, pattern.Name);
    }

    private static Feature? Cut(ModelDoc2 doc, Feature sketch, bool reverse)
    {
        doc.ClearSelection2(true);
        Probe.Require(sketch.Select2(false, 0), "select the cut sketch");
        return doc.FeatureManager.FeatureCut4(true, false, reverse, (int)swEndConditions_e.swEndCondBlind, 0, 0.004, 0,
            false, false, false, false, 0, 0, false, false, false, false, false, true, true, true, true, false,
            (int)swStartConditions_e.swStartSketchPlane, 0, false, false);
    }

    // The box edge along Z at (x, y).
    private static Edge VerticalEdge(ModelDoc2 doc, double x, double y)
    {
        foreach (var body in (((PartDoc)doc).GetBodies2((int)swBodyType_e.swSolidBody, true) as object[] ?? []).OfType<Body2>())
            foreach (var edge in (body.GetEdges() as object[] ?? []).OfType<Edge>())
                if (edge.GetStartVertex() is Vertex from && edge.GetEndVertex() is Vertex to &&
                    from.GetPoint() is double[] a && to.GetPoint() is double[] b &&
                    Math.Abs(a[0] - x) < 1e-6 && Math.Abs(b[0] - x) < 1e-6 &&
                    Math.Abs(a[1] - y) < 1e-6 && Math.Abs(b[1] - y) < 1e-6)
                    return edge;
        throw new InvalidOperationException("No such edge.");
    }

    // Each feature's state and dimensions. A failed read is text in the row.
    private static List<FeatureRead> ReadFeatures(ModelDoc2 doc)
    {
        var rows = new List<FeatureRead>();
        Walk(doc.FirstFeature() as Feature, nested: false);
        return rows;

        void Walk(Feature? feature, bool nested)
        {
            for (; feature is not null;
                 feature = (nested ? feature.GetNextSubFeature() : feature.GetNextFeature()) as Feature)
            {
                var states = feature.IsSuppressed2((int)swInConfigurationOpts_e.swThisConfiguration, null);
                string type = feature.GetTypeName2();
                var current = feature;
                rows.Add(new(feature.Name, type, states is bool[] { Length: 1 } flags ? flags[0] : null, feature.IsSuppressed(),
                    feature.IsRolledBack(), Reads.Json(new
                    {
                        dimensions = Reads.Try(() => Reads.Dimensions(current)),
                    })));
                Walk(feature.GetFirstSubFeature() as Feature, nested: true);
            }
        }
    }

    private static void SetSuppressed(ModelDoc2 doc, string name, bool suppress)
    {
        Probe.Require(ModelEdits.Suppress(doc, name, suppress), $"change the suppression of {name}");
        doc.EditRebuild3();
    }

    private static bool Failed(List<FeatureRead> rows) => rows.Any(row => row.Content.Contains("error:", StringComparison.Ordinal));

    private static bool Reports(List<FeatureRead> rows, string name) => rows.Exists(row => row.Name == name && row.Suppressed == true);

    // 2a: how suppressed features report themselves. Whether their sketches compare is asked of the product's own reader, through
    // a real checkpoint, by end_to_end.py.
    private async Task SuppressedFeatures()
    {
        string folder = Folder("2a");
        var result = await p.Run("2a.run", app =>
        {
            var names = BuildFeatures(app, folder);
            var doc = Docs.Find(app, names.Path) ?? throw new InvalidOperationException("The part is not open.");
            var baseline = ReadFeatures(doc);
            SetSuppressed(doc, names.Cut, true);
            var cut = ReadFeatures(doc);
            SetSuppressed(doc, names.Pattern, true);
            var both = ReadFeatures(doc);
            SetSuppressed(doc, names.Pattern, false);
            SetSuppressed(doc, names.Cut, false);
            return (Names: names, Baseline: baseline, Cut: cut, Both: both, After: ReadFeatures(doc));
        });
        var evidence = new { result.Names, baseline = result.Baseline, cut = result.Cut, both = result.Both, after = result.After };
        verdicts.Add("2a", "Does IsSuppressed2 report the cut, and then the cut and the pattern?",
            Reports(result.Cut, result.Names.Cut) && Reports(result.Both, result.Names.Cut) &&
            Reports(result.Both, result.Names.Pattern), evidence);
        verdicts.Add("2a", "Does the suppressed cut's sketch report suppressed too?",
            Reports(result.Both, result.Names.Sketch), evidence);
        verdicts.Add("2a", "Are dimensions readable while features are suppressed, with every expected row present?",
            !Failed(result.Cut) && !Failed(result.Both) && new[] { result.Names.Cut, result.Names.Sketch, result.Names.Pattern }
                .All(name => result.Both.Exists(row => row.Name == name)), evidence);
        verdicts.Add("2a", "After unsuppressing, is everything read here equal to before?",
            result.After.SequenceEqual(result.Baseline), evidence);
    }

    // 2b: how features below the rollback bar report themselves.
    private async Task RolledBack()
    {
        string folder = Folder("2b");
        var read = await p.Run("2b.run", app =>
        {
            var names = BuildFeatures(app, folder);
            var doc = Docs.Find(app, names.Path) ?? throw new InvalidOperationException("The part is not open.");
            Probe.Require(doc.FeatureManager.EditRollback((int)swMoveRollbackBarTo_e.swMoveRollbackBarToBeforeFeature, names.Cut),
                "move the rollback bar");
            var rows = ReadFeatures(doc);
            bool? last = doc.FeatureByPositionReverse(0) is Feature feature ? feature.IsRolledBack() : null;
            doc.FeatureManager.EditRollback((int)swMoveRollbackBarTo_e.swMoveRollbackBarToEnd, "");
            return (Rows: rows, Last: last);
        });
        bool moved = read.Rows.Exists(row => row.RolledBack);
        verdicts.Add("2b", "Does IsRolledBack flag the features below the bar?", moved, read.Rows);
        verdicts.Add("2b", "Is the last feature, FeatureByPositionReverse(0), reported as rolled back?",
            read.Last is { } value ? value ? "yes" : "no" : "unknown", read.Rows);
        verdicts.Add("2b", "Does IsSuppressed2 report every rolled-back feature as suppressed?",
            !moved ? "unknown" : read.Rows.TrueForAll(row => !row.RolledBack || row.Suppressed == true) ? "yes" : "no", read.Rows);
        verdicts.Add("2b", "Is no row suppressed without being rolled back?",
            !moved ? "unknown" : read.Rows.TrueForAll(row => row.Suppressed != true || row.RolledBack) ? "yes" : "no", read.Rows);
    }
}
