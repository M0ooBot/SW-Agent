#if HOLD_OFF_PROBE
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Documents;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

internal static class LiveCopyProbe
{
    internal static JsonObject RunRecordedUndo(ISldWorks app, string path, Func<JsonObject> sample, JsonObject evidence,
        bool avoidRebuild, CancellationToken cancel)
    {
        PrepareRecordedUndo(app, path, sample, evidence, cancel);
        evidence["stage"] = "capture";
        return Run(app, path, sample, avoidRebuild, cancel);
    }

    internal static void PrepareRecordedUndo(ISldWorks app, string path, Func<JsonObject> sample, JsonObject evidence,
        CancellationToken cancel)
    {
        evidence["stage"] = "preflight";
        RequireSingleDocument(app);
        var baseline = sample();
        if (!IsCleanDepth(baseline, 0.020) || baseline["configuration"]?.GetValue<string>() != "Default" ||
            baseline["featureName"]?.GetValue<string>() != "Boss-Extrude1")
            throw new InvalidOperationException($"Recorded Undo requires a clean 20 mm Default fixture. Observed {baseline}.");

        var original = FileFingerprint.Read(path);
        var backup = Path.Combine(NewPrivateDirectory(path, "recorded-undo"), "baseline-20.SLDPRT");
        evidence["stage"] = "baseline-backup";
        evidence["baselineBackupPath"] = backup;
        ClosedPartSnapshot.Copy(path, backup);
        var archived = FileFingerprint.Read(backup);
        if (original.Identity == archived.Identity || original.Length != archived.Length ||
            original.Sha256 != archived.Sha256 || FileFingerprint.Read(path) != original)
            throw new IOException("The recorded Undo baseline backup could not be verified.");
        evidence["baselineBackupSha256"] = archived.Sha256;

        var active = app.ActiveDoc;
        try
        {
            if (active is not ModelDoc2 model || model.IsOpenedReadOnly())
                throw new InvalidOperationException("The prepared dimension fixture must be active and writable.");
            evidence["stage"] = "record-edit";
            UndoProbeJob.ActOnPrepared(app, path, model, () =>
            {
                cancel.ThrowIfCancellationRequested();
                if (FileFingerprint.Read(path) != original)
                    throw new IOException("The prepared fixture changed after the baseline backup.");
                RecordDimensionEdit(model);
                return true;
            });
            var edited = sample();
            evidence["afterRecordedEdit"] = edited;
            if (!HasDepth(edited, 0.025) || edited["saveFlag"]?.GetValue<bool>() != true)
                throw new InvalidOperationException($"The recording did not leave a dirty 25 mm fixture. Observed {edited}.");
            evidence["stage"] = "save-recorded-edit";
            evidence["fileIdentityBeforeSave"] = original.Identity.ToString();
            UndoProbeJob.ActOnPrepared(app, path, model, () =>
            {
                cancel.ThrowIfCancellationRequested();
                if (FileFingerprint.Read(path) != original)
                    throw new IOException("The prepared fixture changed before the recorded edit could be saved.");
                int errors = 0, warnings = 0;
                var ok = model.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings);
                evidence["recordedEditSaved"] = ok;
                evidence["recordedSaveErrors"] = errors;
                evidence["recordedSaveWarnings"] = warnings;
                return true;
            });
            evidence["stage"] = "verify-recorded-save-identity";
            var savedFile = FileFingerprint.Read(path);
            evidence["fileIdentityAfterSave"] = savedFile.Identity.ToString();
            if (savedFile.Identity != original.Identity)
                throw new IOException("Save3 returned with a different file identity. The probe cannot attribute the replacement.");
            evidence["stage"] = "verify-recorded-save";
            if (evidence["recordedEditSaved"]?.GetValue<bool>() != true ||
                evidence["recordedSaveErrors"]?.GetValue<int>() != 0 ||
                evidence["recordedSaveWarnings"]?.GetValue<int>() != 0)
                throw new IOException("The recorded save failed or emitted warnings.");
            var saved = sample();
            evidence["afterRecordedSave"] = saved;
            if (!IsCleanDepth(saved, 0.025) || savedFile.Sha256 == original.Sha256)
                throw new InvalidOperationException($"The recorded edit did not save a clean 25 mm fixture. Observed {saved}.");

            evidence["stage"] = "undo-recorded-edit";
            UndoProbeJob.ActOnPrepared(app, path, model, () =>
            {
                cancel.ThrowIfCancellationRequested();
                model.EditUndo2(1);
                return true;
            });
            var undone = sample();
            evidence["afterRecordedUndo"] = undone;
            if (!IsCleanDepth(undone, 0.020) || !JsonNode.DeepEquals(saved["updateStamp"], undone["updateStamp"]) ||
                FileFingerprint.Read(path) != savedFile)
                throw new InvalidOperationException($"Recorded Undo did not produce the clean divergent state. Saved {saved}. Undone {undone}.");
        }
        finally { ComObjects.Release(active); }
    }

    internal static void RecordDimensionEdit(ModelDoc2 model, double metres = 0.025)
    {
        var parameter = model.Parameter("D1@Boss-Extrude1");
        try
        {
            if (parameter is not Dimension dimension)
                throw new InvalidOperationException("The prepared fixture extrusion dimension is unavailable.");
            var extension = model.Extension;
            try
            {
                extension.StartRecordingUndoObject();
                bool finished;
                try
                {
                    var status = dimension.SetSystemValue3(metres, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null);
                    if (status != 0)
                        throw new IOException($"Setting the recorded dimension returned status {status}.");
                    model.EditRebuild3();
                    // Spike 02 rebuilds again with recording still open.
                    model.EditRebuild3();
                }
                finally { finished = extension.FinishRecordingUndoObject2("SW-Agent: E2 recorded capture control", false); }
                if (!finished)
                    throw new IOException("SolidWorks did not finish the dimension undo recording.");
            }
            finally { ComObjects.Release(extension); }
        }
        finally { ComObjects.Release(parameter); }
    }

    private static bool IsCleanDepth(JsonObject sample, double expected) =>
        HasDepth(sample, expected) && sample["saveFlag"]?.GetValue<bool>() == false;

    private static bool HasDepth(JsonObject sample, double expected) =>
        sample["depthMetres"]?.GetValue<double>() is double depth && Math.Abs(depth - expected) <= 1e-8;

    private static void RequireSingleDocument(ISldWorks app)
    {
        if (app.GetDocumentCount() != 1)
            throw new InvalidOperationException("The prepared dimension fixture must be the only open document.");
    }

    private static string NewPrivateDirectory(string path, string prefix)
    {
        var folder = Path.GetDirectoryName(path)!;
        var directory = Path.Combine(folder, prefix + "-" + Guid.NewGuid().ToString("N"));
        if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0 || Path.Exists(directory))
            throw new IOException("The output directory must be new and under the prepared fixture.");
        Directory.CreateDirectory(directory);
        return directory;
    }

    internal static JsonObject Run(ISldWorks app, string path, Func<JsonObject> sample, bool avoidRebuild,
        CancellationToken cancel)
    {
        RequireSingleDocument(app);

        var before = sample();
        if (!IsCleanDepth(before, 0.020))
        {
            var observed = new JsonObject
            {
                ["depthMetres"] = before["depthMetres"]?.DeepClone(),
                ["configuration"] = before["configuration"]?.DeepClone(),
                ["saveFlag"] = before["saveFlag"]?.DeepClone(),
                ["updateStamp"] = before["updateStamp"]?.DeepClone(),
            };
            throw new InvalidOperationException(
                $"Live capture requires a clean 20 mm fixture after hand undo. Observed {observed.ToJsonString()}.");
        }
        var diskBefore = FileFingerprint.Read(path);
        var options = swSaveAsOptions_e.swSaveAsOptions_Copy | swSaveAsOptions_e.swSaveAsOptions_Silent;
        if (avoidRebuild)
            options |= swSaveAsOptions_e.swSaveAsOptions_AvoidRebuildOnSave;

        var captureFolder = NewPrivateDirectory(path, "live-copy");
        var destination = Path.Combine(captureFolder, "live-20.SLDPRT");

        (bool Saved, int Errors, int Warnings) save;
        var active = app.ActiveDoc;
        try
        {
            if (active is not ModelDoc2 model)
                throw new InvalidOperationException("The prepared dimension fixture must be active.");
            save = UndoProbeJob.ActOnPrepared(app, path, model, () =>
            {
                cancel.ThrowIfCancellationRequested();
                if ((File.GetAttributes(captureFolder) & FileAttributes.ReparsePoint) != 0 || Path.Exists(destination))
                    throw new IOException("The live-copy destination must be new.");
                var extension = model.Extension;
                try
                {
                    int errors = 0, warnings = 0;
                    var saved = extension.SaveAs3(destination, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                        (int)options, null, null, ref errors, ref warnings);
                    return (saved, errors, warnings);
                }
                finally { ComObjects.Release(extension); }
            });
        }
        finally { ComObjects.Release(active); }

        var result = new JsonObject
        {
            ["copyPath"] = destination,
            ["saveOptions"] = options.ToString(),
            ["saved"] = save.Saved,
            ["saveErrors"] = save.Errors,
            ["saveWarnings"] = save.Warnings,
            ["copyExists"] = File.Exists(destination),
            ["sourceDiskBeforeSha256"] = diskBefore.Sha256,
            ["before"] = before,
            ["sameSourceState"] = false,
            ["sameSourceDisk"] = false,
        };
        try
        {
            var after = sample();
            result["after"] = after;
            result["sameSourceState"] = JsonNode.DeepEquals(before, after);
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException)
        {
            result["sourceSampleError"] = ex.Message;
        }
        try
        {
            var diskAfter = FileFingerprint.Read(path);
            result["sourceDiskAfterSha256"] = diskAfter.Sha256;
            result["sameSourceDisk"] = diskBefore == diskAfter;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            result["sourceFingerprintError"] = ex.Message;
        }
        return result;
    }
}
#endif
