#if DEBUG
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Verification;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

internal static class VerifiedReadProbeJob
{
    internal static VerifiedReadOutcome Run(VerifiedReadExecutor executor, ISldWorks app, JsonElement payload, CancellationToken cancel)
    {
        var names = payload.GetProperty("targets").EnumerateArray().Select(item =>
            item.GetString() ?? throw new ArgumentException("The probe targets must be paths.")).ToArray();
        var hold = payload.TryGetProperty("holdMs", out var delay) ? Math.Clamp(delay.GetInt32(), 0, TestJobs.MaxHoldMs) : 0;
        var editPath = payload.TryGetProperty("editFixture", out var value) ? value.GetString() : null;
        var save = payload.TryGetProperty("saveFixture", out var write) && write.GetBoolean();
        if (editPath is not null)
            UndoProbeJob.RequirePreparedPath(app, editPath);

        return executor.Execute(names, context =>
        {
            var result = new JsonArray();
            foreach (var (identity, model) in context.Targets)
            {
                var state = ReadModelState.Capture(model, full: true, cancel);
                var dimension = state.Content!.Dimensions.FirstOrDefault(row =>
                    row.Name.StartsWith("D1@Boss-Extrude1@", StringComparison.Ordinal));
                result.Add(new JsonObject
                {
                    ["identity"] = identity,
                    ["configuration"] = state.Configuration,
                    ["features"] = state.Content.Features.Length,
                    ["dimensions"] = state.Content.Dimensions.Length,
                    ["depthMetres"] = dimension.Name is null ? null : dimension.Value,
                });
            }

            if (editPath is not null)
                EditFixture(app, editPath, save);
            if (hold > 0 && cancel.WaitHandle.WaitOne(hold))
                cancel.ThrowIfCancellationRequested();
            return result;
        });
    }

    private static void EditFixture(ISldWorks app, string path, bool save)
    {
        UndoProbeJob.RequirePreparedPath(app, path);
        var doc = app.GetOpenDocumentByName(path);
        try
        {
            if (doc is not ModelDoc2 model || model is not PartDoc part ||
                !string.Equals(model.GetPathName(), path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The prepared edit fixture is not open.");
            var feature = part.FeatureByName("Boss-Extrude1") as Feature ??
                part.FeatureByName("PhaseDReadEditOne") as Feature ??
                throw new InvalidOperationException("The prepared extrusion feature could not be identified.");
            try
            {
                UndoProbeJob.ActOnPrepared(app, path, model, () =>
                {
                    feature.Name = feature.Name == "Boss-Extrude1" ? "PhaseDReadEditOne" : "PhaseDReadEditTwo";
                    return true;
                });
                if (save)
                {
                    UndoProbeJob.ActOnPrepared(app, path, model, () =>
                    {
                        int errors = 0, warnings = 0;
                        if (!model.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings) || errors != 0)
                            throw new InvalidOperationException($"SolidWorks could not save the disposable fixture ({errors}, {warnings}).");
                        return true;
                    });
                }
            }
            finally { ComObjects.Release(feature); }
        }
        finally { ComObjects.Release(doc); }
    }
}
#endif
