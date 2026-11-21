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
    internal static JsonObject Run(ISldWorks app, string path, Func<JsonObject> sample, bool avoidRebuild,
        CancellationToken cancel)
    {
        if (app.GetDocumentCount() != 1)
            throw new InvalidOperationException("The prepared dimension fixture must be the only open document.");

        var before = sample();
        if (before["depthMetres"]?.GetValue<double>() is not double depth || Math.Abs(depth - 0.020) > 1e-8 ||
            before["saveFlag"]?.GetValue<bool>() != false)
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

        var folder = Path.GetDirectoryName(path)!;
        var captureFolder = Path.Combine(folder, "live-copy-" + Guid.NewGuid().ToString("N"));
        if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0 || Path.Exists(captureFolder))
            throw new IOException("The live-copy directory must be a new directory under the prepared fixture.");
        Directory.CreateDirectory(captureFolder);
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
