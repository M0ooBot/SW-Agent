using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Spikes;
using SwAgent.Spikes.Spike11;

namespace SwAgent.Spikes.Spike13;

internal sealed partial class Experiments
{
    private sealed record PartNames(string Path, string Cut, string Pattern);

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
        return new(path, cut.Name, pattern.Name);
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

    // Each feature's state, dimensions and, for a sketch, its points, segments and relations. A failed read is text in the row.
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
                        sketch = type == "ProfileFeature" ? Reads.Try(() => SketchRead(current)) : null,
                    })));
                Walk(feature.GetFirstSubFeature() as Feature, nested: true);
            }
        }
    }

    private static object SketchRead(Feature feature)
    {
        var sketch = (Sketch)feature.GetSpecificFeature2();
        static double R(double value) => Math.Round(value, 10);
        return new
        {
            points = (sketch.GetSketchPoints2() as object[] ?? []).OfType<SketchPoint>()
                .Select(point => new { x = R(point.X), y = R(point.Y), z = R(point.Z) }).ToList(),
            segments = (sketch.GetSketchSegments() as object[] ?? []).OfType<SketchSegment>()
                .Select(segment => new { type = segment.GetType(), construction = segment.ConstructionGeometry, length = R(segment.GetLength()) })
                .ToList(),
            relations = (sketch.RelationManager.GetRelations((int)swSketchRelationFilterType_e.swAll) as object[] ?? [])
                .OfType<SketchRelation>()
                .Select(relation => new { type = relation.GetRelationType(), relation.Suppressed, entities = relation.GetEntitiesCount() })
                .ToList(),
        };
    }

    private static void SetSuppressed(ModelDoc2 doc, string name, bool suppress)
    {
        Probe.Require(ModelEdits.Suppress(doc, name, suppress), $"change the suppression of {name}");
        doc.EditRebuild3();
    }

    // What a reopened private copy of the part reads.
    private static List<FeatureRead> ReadCopy(ISldWorks app, ModelDoc2 doc, string path)
    {
        Probe.SaveAs(doc, path, swSaveAsOptions_e.swSaveAsOptions_Copy | swSaveAsOptions_e.swSaveAsOptions_Silent);
        var copy = OpenHidden(app, path);
        try { return ReadFeatures(copy); }
        finally { app.QuitDoc(copy.GetTitle()); }
    }

    private static bool Failed(List<FeatureRead> rows) => rows.Any(row => row.Content.Contains("error:", StringComparison.Ordinal));

    // 2a: what can be read of a suppressed feature, in the part, in its private copy, and after unsuppressing.
    private async Task SuppressedFeatures()
    {
        string folder = Folder("2a");
        var result = await p.Run("2a.run", app =>
        {
            var names = BuildFeatures(app, folder);
            var doc = Docs.Find(app, names.Path) ?? throw new InvalidOperationException("The part is not open.");
            var baseline = ReadFeatures(doc);
            var steps = new List<(string Step, List<FeatureRead> Part, List<FeatureRead> Copy)>();
            SetSuppressed(doc, names.Cut, true);
            steps.Add(("cut suppressed", ReadFeatures(doc), ReadCopy(app, doc, Path.Combine(folder, "copy-cut.SLDPRT"))));
            SetSuppressed(doc, names.Pattern, true);
            steps.Add(("cut and pattern suppressed", ReadFeatures(doc), ReadCopy(app, doc, Path.Combine(folder, "copy-both.SLDPRT"))));
            SetSuppressed(doc, names.Pattern, false);
            SetSuppressed(doc, names.Cut, false);
            return (Baseline: baseline, Steps: steps, After: ReadFeatures(doc));
        });
        var evidence = new
        {
            baseline = result.Baseline,
            steps = result.Steps.Select(s => new { step = s.Step, part = s.Part, copy = s.Copy }),
            after = result.After,
        };
        verdicts.Add("2a", "Does IsSuppressed2 report the suppressed features?",
            result.Steps.TrueForAll(s => s.Part.Exists(row => row.Suppressed == true)), evidence);
        verdicts.Add("2a", "Are dimensions and sketches readable while features are suppressed?",
            result.Steps.TrueForAll(s => !Failed(s.Part) && !Failed(s.Copy)), evidence);
        verdicts.Add("2a", "Do suppressed features read the same dimensions and sketches as before suppression?",
            result.Steps.TrueForAll(s => s.Part.TrueForAll(row =>
                result.Baseline.Exists(was => was.Name == row.Name && was.Content == row.Content))), evidence);
        verdicts.Add("2a", "Does the reopened private copy read exactly what the part reads?",
            result.Steps.TrueForAll(s => s.Part.SequenceEqual(s.Copy)), evidence);
        verdicts.Add("2a", "After unsuppressing, is everything read equal to before?",
            result.After.SequenceEqual(result.Baseline), evidence);
    }

    // 2b: how features below the rollback bar report themselves.
    private async Task RolledBack()
    {
        string folder = Folder("2b");
        var rows = await p.Run("2b.run", app =>
        {
            var names = BuildFeatures(app, folder);
            var doc = Docs.Find(app, names.Path) ?? throw new InvalidOperationException("The part is not open.");
            Probe.Require(doc.FeatureManager.EditRollback((int)swMoveRollbackBarTo_e.swMoveRollbackBarToBeforeFeature, names.Cut),
                "move the rollback bar");
            var read = ReadFeatures(doc);
            doc.FeatureManager.EditRollback((int)swMoveRollbackBarTo_e.swMoveRollbackBarToEnd, "");
            return read;
        });
        verdicts.Add("2b", "Does IsRolledBack flag the features below the bar?", rows.Exists(row => row.RolledBack), rows);
        verdicts.Add("2b", "Does IsSuppressed2 report every rolled-back feature as suppressed?",
            !rows.Exists(row => row.RolledBack) ? "unknown" :
                rows.TrueForAll(row => !row.RolledBack || row.Suppressed == true) ? "yes" : "no", rows);
    }
}
