using System.Globalization;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SwAgent.Internal;

/// <summary><see cref="Kit.Read.Health"/>: the state every open document is left in (issue #12).</summary>
internal static partial class KitReader
{
    public static IReadOnlyList<DocHealthInfo> Health()
    {
        var runtime = KitRuntime.Required;
        if (runtime is IScopedKitRuntime and not ISessionKitRuntime)
            throw new InvalidOperationException("Kit.Read.Health reads every open document, so it is not available in a call scoped to verified targets (observeDocument or a full-API job). Run it in a plain sw_query.");
        var cancel = runtime.Cancel;
        var app = runtime.App;
        return KitMeasurements.Measure(nameof(Health), () =>
        {
            cancel.ThrowIfCancellationRequested();
            var rows = new List<DocHealthInfo>();
            foreach (var item in ComObjects.AsArray(app.GetDocuments()))
            {
                try
                {
                    cancel.ThrowIfCancellationRequested();
                    if (item is ModelDoc2 doc)
                        rows.Add(DocumentHealth(doc, cancel));
                }
                finally
                {
                    ComObjects.Release(item);
                }
            }
            return rows;
        });
    }

    /// <summary>One document's health, for a worker job that compares it before and after its own work (SPEC/11 §6.4 item 4, §7.3).</summary>
    internal static DocHealthInfo HealthOf(ModelDoc2 doc, CancellationToken cancel) => DocumentHealth(doc, cancel);

    private static DocHealthInfo DocumentHealth(ModelDoc2 doc, CancellationToken cancel)
    {
        var path = doc.GetPathName() ?? string.Empty;
        var title = doc.GetTitle() ?? string.Empty;
        var type = DocTypes.FromSolidWorks(doc.GetType());
        var visible = doc.Visible;

        // A drawing is not asked: InteractivePrecheck leaves drawings out of the same test, and what a drawing sheet's
        // sketch answers is not established.
        bool? inSketch = null;
        if (type != DocType.Drawing)
        {
            cancel.ThrowIfCancellationRequested();
            var sketch = doc.GetActiveSketch2();
            try
            {
                inSketch = sketch is not null;
            }
            finally
            {
                ComObjects.Release(sketch);
            }
        }

        cancel.ThrowIfCancellationRequested();
        var extension = doc.Extension;
        bool needsRebuild;
        List<RebuildIssueInfo> issues;
        int unlisted;
        try
        {
            needsRebuild = extension.NeedsRebuild2 != (int)swModelRebuildStatus_e.swModelRebuildStatus_FullyRebuilt;
            cancel.ThrowIfCancellationRequested();
            issues = RebuildIssues(extension, out unlisted);
        }
        finally
        {
            ComObjects.Release(extension);
        }

        cancel.ThrowIfCancellationRequested();
        var rolledBack = type == DocType.Drawing ? null : LastFeatureRolledBack(doc);

        var problems = new List<string>();
        if (inSketch == true)
            problems.Add("in sketch edit");
        if (rolledBack == true)
            problems.Add("rolled back: the last feature is below the rollback bar");
        var errors = issues.Count(i => !i.Warning);
        if (errors > 0)
            problems.Add(string.Create(CultureInfo.InvariantCulture, $"{errors} rebuild error{(errors == 1 ? "" : "s")}"));
        if (unlisted > 0)
            problems.Add(string.Create(CultureInfo.InvariantCulture, $"SolidWorks counts {unlisted} rebuild error{(unlisted == 1 ? "" : "s")} or warning{(unlisted == 1 ? "" : "s")} but did not list them"));
        if (needsRebuild)
            problems.Add("needs rebuild");
        return new DocHealthInfo(KitPaths.FromSolidWorks(path), title, type, visible, inSketch, rolledBack, needsRebuild, issues, problems);
    }

    // What's Wrong (IModelDocExtension.GetWhatsWrongCount / GetWhatsWrong, verified on 2024 SP5 and 2026 by the API
    // ledger): the features, their error codes and whether each is only a warning.
    private static List<RebuildIssueInfo> RebuildIssues(ModelDocExtension extension, out int unlisted)
    {
        unlisted = 0;
        var count = extension.GetWhatsWrongCount();
        if (count <= 0)
            return [];
        object? features = null;
        try
        {
            if (!extension.GetWhatsWrong(out features, out var errors, out var warnings)
                || features is not Array { Rank: 1 } models || errors is not Array { Rank: 1 } codes || warnings is not Array { Rank: 1 } flags
                || models.Length != codes.Length || models.Length != flags.Length)
            {
                unlisted = count; // a damaged session, the case this read is for: said as a problem, not thrown
                return [];
            }
            var rows = new List<RebuildIssueInfo>(models.Length);
            for (var i = 0; i < models.Length; i++)
            {
                var feature = models.GetValue(models.GetLowerBound(0) + i) as Feature;
                var code = codes.GetValue(codes.GetLowerBound(0) + i) is int value ? value : 0;
                var warning = flags.GetValue(flags.GetLowerBound(0) + i) is true;
                rows.Add(new RebuildIssueInfo(feature?.Name ?? string.Empty, feature?.GetTypeName2() ?? string.Empty, code, warning));
            }
            return rows;
        }
        finally
        {
            if (features is Array objects)
            {
                foreach (var feature in objects)
                    ComObjects.Release(feature);
            }
            else
            {
                ComObjects.Release(features);
            }
        }
    }

    // IModelDoc2.FeatureByPositionReverse(0) and IFeature.IsRolledBack (verified on 2026 SP0.0 by the API ledger, the
    // pair to trust rather than EditRollback's return): the last feature is rolled back exactly when the rollback bar is
    // above it. Null when the document has no feature.
    private static bool? LastFeatureRolledBack(ModelDoc2 doc)
    {
        var last = doc.FeatureByPositionReverse(0);
        try
        {
            return last is Feature feature ? feature.IsRolledBack() : null;
        }
        finally
        {
            ComObjects.Release(last);
        }
    }
}
