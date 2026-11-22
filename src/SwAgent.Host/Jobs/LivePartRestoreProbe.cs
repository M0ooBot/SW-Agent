#if HOLD_OFF_PROBE
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Exercises close, materialize, reopen and replay on a disposable standalone part.</summary>
internal sealed class LivePartRestoreProbe(ISldWorks app, string source, CancellationToken cancel)
{
    private const double Baseline = 0.020;
    private const double Saved = 0.025;
    private const double Unsaved = 0.022;
    private const double VolumeRelativeTolerance = 1e-6;
    private const string DimensionName = "D1@Boss-Extrude1";

    internal static JsonObject Run(ISldWorks app, string source, CancellationToken cancel,
        LiveStepGateProbe? export = null) =>
        new LivePartRestoreProbe(app, source, cancel).Run(export);

    private JsonObject Run(LiveStepGateProbe? export)
    {
        RequireEmpty();
        var generation = FixtureGeneration.Read(app);
        var original = FileFingerprint.Read(source);
        var parent = Path.GetDirectoryName(source)!;
        var folder = Path.Combine(parent, "live-restore-" + Guid.NewGuid().ToString("N"));
        if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0 || Path.Exists(folder))
            throw new IOException("The restore trial requires a new directory under the prepared fixture.");
        Directory.CreateDirectory(folder);
        var folderIdentity = FileObjectIdentity.ReadDirectory(folder);

        var live20 = Path.Combine(folder, "baseline-20.SLDPRT");
        var disk25 = Path.Combine(folder, "disk-before-restore-25.SLDPRT");
        var live22 = Path.Combine(folder, "live-before-restore-22.SLDPRT");
        var target = Path.Combine(folder, "target.SLDPRT");
        var evidence = new JsonObject
        {
            ["fixture"] = "generated-standalone-control",
            ["folder"] = folder,
            ["baselineCopy"] = live20,
            ["preRestoreDiskBackup"] = disk25,
            ["preRestoreLiveBackup"] = live22,
            ["targetPath"] = target,
            ["roundTripPassed"] = false,
        };
        var stage = "prepare-control";
        try
        {
            var baseline = CopyVerified(source, original, live20);
            var sample20 = Inspect(live20, baseline, readOnly: true, model => Read(model, live20));
            Record("baseline20", sample20, Baseline, dirty: false);
            var target20 = CopyVerified(live20, baseline, target);
            Inspect(target, target20, readOnly: false, model =>
            {
                _ = Read(model, target);
                Edit(target, model, Saved);
                SaveCopy(target, model, disk25);
                return true;
            });
            var saved = FileFingerprint.Read(disk25);
            var sample25 = Inspect(disk25, saved, readOnly: true, model => Read(model, disk25));
            Record("disk25", sample25, Saved, dirty: false);
            evidence["preRestoreDiskSha256"] = saved.Sha256;

            stage = "prepare-divergent-pair";
            var target25 = Replace(target20, disk25, saved, "setup");
            PartSample beforeRestore = Inspect(target, target25, readOnly: false, model =>
            {
                using var diskGeometry = export is null ? null : LiveStepGeometry.Capture((PartDoc)model);
                Edit(target, model, Unsaved);
                if (export is not null)
                    SelectExportFixtureFeature(model);
                var before = Read(model, target);
                Record("preRestoreLive22", before, Unsaved, dirty: true);
                if (export is not null)
                {
                    stage = "capture-and-export-live";
                    if (diskGeometry!.Matches((PartDoc)model))
                        throw new IOException("The independent persisted solid and the live solid compare equal.");
                    evidence["diskSolidDistinguished"] = true;
                    var staleFolder = Directory.CreateDirectory(Path.Combine(folder, "reject-stale")).FullName;
                    evidence["stalePlan"] = export.Run(target, staleFolder, () => Edit(target, model, 0.023));
                    if (FileFingerprint.Read(target) != target25)
                        throw new IOException("The refused stale plan changed the saved source.");
                    Edit(target, model, Unsaved);
                    SelectExportFixtureFeature(model);
                    before = Read(model, target);
                    Record("preRestoreLive22", before, Unsaved, dirty: true);
                    ExportLive(model, before, sample25, target25, folder, export, evidence);
                    return before;
                }
                SaveCopy(target, model, live22);
                var after = Read(model, target);
                Record("afterPreRestoreCapture", after, Unsaved, dirty: true);
                if (before != after || FileFingerprint.Read(target) != target25)
                    throw new IOException("Saving the 22 mm backup changed the source state or the 25 mm disk file.");
                return before;
            });
            if (export is not null)
            {
                RequireEmpty();
                if (FileFingerprint.Read(target) != target25 || FileFingerprint.Read(source) != original)
                    throw new IOException("Final disk fingerprints changed after fixture cleanup.");
                evidence["openDocuments"] = app.GetDocumentCount();
                evidence.Remove("roundTripPassed");
                evidence["exportPassed"] = true;
                return evidence;
            }
            var sample22 = Inspect(live22, FileFingerprint.Read(live22), readOnly: true, model => Read(model, live22));
            Record("reopenedLiveBackup22", sample22, Unsaved, dirty: false);
            RequireGeometryMatch(beforeRestore, sample22);
            if (!VolumeSeparates(sample20, sample22) || !VolumeSeparates(sample22, sample25))
                throw new IOException("The three independently measured fixture volumes are not distinct and ordered.");

            stage = "restore-live-baseline";
            var restored = Replace(target25, live20, baseline, "restore");
            var afterRestore = Inspect(target, restored, readOnly: false, model => Read(model, target));
            Record("restoredLive20", afterRestore, Baseline, dirty: false);
            RequireGeometryMatch(sample20, afterRestore);
            if (FileFingerprint.Read(target) != restored)
                throw new IOException("Reopening the restored fixture changed its disk file.");
            evidence["restoredDiskSha256"] = restored.Sha256;

            stage = "undo-restore-by-replaying-one-dimension";
            var undo = Replace(restored, disk25, saved, "undo");
            Inspect(target, undo, readOnly: false, model =>
            {
                var reopened = Read(model, target);
                Record("undoReopenedDisk25", reopened, Saved, dirty: false);
                RequireGeometryMatch(sample25, reopened);
                Edit(target, model, Unsaved);
                var replayed = Read(model, target);
                Record("undoLive22", replayed, Unsaved, dirty: true);
                RequireGeometryMatch(beforeRestore, replayed);
                if (FileFingerprint.Read(target) != undo)
                    throw new IOException("Replaying the unsaved edit changed the restored 25 mm disk file.");
                return true;
            });
            var final = FileFingerprint.Read(target);
            if (final != undo || FileFingerprint.Read(source) != original || FixtureGeneration.Read(app) != generation)
                throw new IOException("Final disk or process identity verification failed.");
            evidence["undoDiskSha256"] = final.Sha256;
            evidence["roundTripPassed"] = true;
        }
        catch (Exception ex) when (IsTrialFailure(ex) || ex is AggregateException)
        {
            evidence["failedStage"] = stage;
            evidence["failure"] = ex.Message;
        }
        var openCount = app.GetDocumentCount();
        evidence["openDocuments"] = openCount;
        if (openCount != 0)
        {
            evidence["roundTripPassed"] = false;
            evidence["cleanupFailure"] = $"The disposable inventory still contains {openCount} document(s).";
            evidence["failedStage"] ??= "verify-terminal-inventory";
            evidence["failure"] ??= evidence["cleanupFailure"]?.DeepClone();
        }
        return evidence;

        void Record(string name, PartSample sample, double depth, bool dirty)
        {
            evidence[name] = JsonSerializer.SerializeToNode(sample);
            if (Math.Abs(sample.DepthMetres - depth) > 1e-8 || sample.SaveFlag != dirty)
                throw new IOException($"The sample {name} did not have the expected depth and save flag.");
        }

        FileFingerprint Replace(FileFingerprint expected, string archive, FileFingerprint archiveState, string name)
        {
            cancel.ThrowIfCancellationRequested();
            RequireEmpty();
            if (FixtureGeneration.Read(app) != generation ||
                FileObjectIdentity.ReadDirectory(folder) != folderIdentity ||
                FileFingerprint.Read(target) != expected)
                throw new IOException("The disposable replacement target changed before publication.");
            var stagedPath = Path.Combine(folder, name + "-staged.SLDPRT");
            var displacedPath = Path.Combine(folder, name + "-displaced.SLDPRT");
            var staged = CopyVerified(archive, archiveState, stagedPath);
            evidence[name + "DisplacedPath"] = displacedPath;
            RequireEmpty();
            if (FileObjectIdentity.ReadDirectory(folder) != folderIdentity ||
                FileFingerprint.Read(target) != expected || Path.Exists(displacedPath))
                throw new IOException("The private paths changed before replacement.");
            File.Replace(stagedPath, target, displacedPath);
            var published = FileFingerprint.Read(target);
            if (published.Identity != staged.Identity || published.Sha256 != archiveState.Sha256 ||
                FileFingerprint.Read(displacedPath) != expected)
                throw new IOException("Replacement did not retain the expected previous object and publish the verified bytes.");
            return published;
        }
    }

    private static void SelectExportFixtureFeature(ModelDoc2 model)
    {
        var feature = (model as PartDoc)?.FeatureByName("Boss-Extrude1") as Feature;
        try
        {
            if (feature?.Select2(false, 17) != true)
                throw new IOException("The probe could not mark a selection on the live source.");
        }
        finally { ComObjects.Release(feature); }
    }

    private void ExportLive(ModelDoc2 model, PartSample live, PartSample disk, FileFingerprint file,
        string folder, LiveStepGateProbe export, JsonObject evidence)
    {
        var path = live.Path;
        if (!VolumeSeparates(live, disk))
            throw new IOException("The private fixture's live and persisted geometry did not diverge.");
        using var ui = new UiDocumentScope();
        var session = ClosedStepAct.CaptureSession(app, ui, cancel);
        var selection = session.Models.Values.Single().Selection.Picks;
        if (selection is not [{ Mark: 17 }])
            throw new IOException("The live fixture selection was not identified.");
        var report = export.Run(path, folder);
        var destination = report["destination"]?.GetValue<string>() ?? throw new IOException("The export report has no destination.");
        ClosedStepAct.RequireSession(app, ui, session, cancel);
        if (Read(model, path) != live || FileFingerprint.Read(path) != file)
            throw new IOException("The live fixture or its original disk bytes changed.");
        evidence["publication"] = report;
        evidence["stepPath"] = destination;
        evidence["stepFingerprint"] = JsonSerializer.SerializeToNode(FileFingerprint.Read(destination));
        evidence["sourceDiskFingerprint"] = JsonSerializer.SerializeToNode(file);
        evidence["sourceSelection"] = JsonSerializer.SerializeToNode(selection);
        evidence["sourcePreserved"] = true;
        evidence["solidCoincident"] = report["verification"]?["privateSolidMatchedLive"]?.GetValue<bool>();
    }

    private T Inspect<T>(string path, FileFingerprint fingerprint, bool readOnly, Func<ModelDoc2, T> inspect)
    {
        cancel.ThrowIfCancellationRequested();
        RequireEmpty();
        var generation = FixtureGeneration.Read(app);
        if (FileFingerprint.Read(path) != fingerprint)
            throw new IOException("The private part changed before it could be reopened.");
        using var authority = new PreparedFixtureAuthority(generation,
            new Dictionary<string, FileObjectIdentity>(StringComparer.OrdinalIgnoreCase)
            {
                [path] = fingerprint.Identity,
            });
        var model = UndoProbeJob.OpenNative(app, path, readOnly, out var errors, out var warnings);
        var openFailure = $"OpenDoc6 failed for {path} (errors {errors}, warnings {warnings}).";
        if (model is null)
            throw new IOException(openFailure);
        try
        {
            // An already-open object may belong to someone who opened it after the empty-inventory check.
            if ((warnings & (int)swFileLoadWarning_e.swFileLoadWarning_AlreadyOpen) != 0)
                throw new IOException(openFailure);
            RequireCurrent(path, model);
            authority.RecordOpen(generation, path, model);
            T result;
            try
            {
                result = authority.Act(generation, path, model, () =>
                {
                    if (errors != 0 || warnings != 0)
                        throw new IOException(openFailure);
                    if (app.GetDocumentCount() != 1)
                        throw new IOException("The disposable inventory changed before acting on the part.");
                    RequireCurrent(path, model);
                    if (FileFingerprint.Read(path) != fingerprint || model.IsOpenedReadOnly() != readOnly)
                        throw new IOException("Reopening did not preserve the expected disk contents and file access.");
                    return inspect(model);
                });
            }
            catch (Exception primary)
            {
                try { Close(); }
                catch (Exception cleanup) when (IsTrialFailure(cleanup))
                {
                    throw new AggregateException("The fixture operation and its cleanup both failed.", primary, cleanup);
                }
                throw;
            }
            Close();
            return result;
        }
        finally { ComObjects.Release(model); }

        void Close()
        {
            authority.Act(FixtureGeneration.Read(app), path, model, () =>
            {
                RequireCurrent(path, model);
                app.QuitDoc(path);
                return true;
            });
            RequireEmpty();
        }
    }

    private void RequireCurrent(string path, ModelDoc2 model)
    {
        var current = app.GetOpenDocumentByName(path);
        try
        {
            if (current is not ModelDoc2 actual ||
                !string.Equals(actual.GetPathName(), path, StringComparison.OrdinalIgnoreCase) ||
                !UndoProbeJob.SameDocument(model, actual))
                throw new IOException("The current document is no longer the probe-owned part.");
        }
        finally { ComObjects.Release(current); }
    }

    private static bool IsTrialFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidOperationException or COMException;

    private void RequireEmpty()
    {
        if (app.GetDocumentCount() != 0)
            throw new InvalidOperationException("The restore control requires an empty disposable instance between fixture opens.");
    }

    private static FileFingerprint CopyVerified(string source, FileFingerprint expected, string destination)
    {
        if (FileFingerprint.Read(source) != expected)
            throw new IOException("The private backup source changed before copying.");
        ClosedPartSnapshot.Copy(source, destination);
        var copied = FileFingerprint.Read(destination);
        if (copied.Length != expected.Length || copied.Sha256 != expected.Sha256 ||
            copied.Identity == expected.Identity || FileFingerprint.Read(source) != expected)
            throw new IOException("The independent fixture copy could not be verified.");
        return copied;
    }

    private void Edit(string sourcePath, ModelDoc2 model, double depth)
    {
        var dimension = FindDimension(model);
        try
        {
            RequireCurrent(sourcePath, model);
            var status = dimension.SetSystemValue3(depth, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null);
            if (status != 0)
                throw new IOException($"The fixture edit failed with dimension status {status}.");
            RequireCurrent(sourcePath, model);
            if (!model.EditRebuild3())
                throw new IOException("The edited fixture did not rebuild.");
        }
        finally { ComObjects.Release(dimension); }
    }

    private void SaveCopy(string sourcePath, ModelDoc2 model, string path)
    {
        if (Path.Exists(path))
            throw new IOException("The trial only saves backup copies to vacant paths.");
        var extension = model.Extension;
        try
        {
            int errors = 0, warnings = 0;
            RequireCurrent(sourcePath, model);
            var saved = extension.SaveAs3(path, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                (int)(swSaveAsOptions_e.swSaveAsOptions_Copy | swSaveAsOptions_e.swSaveAsOptions_Silent |
                    swSaveAsOptions_e.swSaveAsOptions_AvoidRebuildOnSave), null, null, ref errors, ref warnings);
            if (!saved || errors != 0 || warnings != 0 || !File.Exists(path))
                throw new IOException($"The trial copy {path} returned saved={saved}, errors={errors}, warnings={warnings}.");
        }
        finally { ComObjects.Release(extension); }
    }

    private static Dimension FindDimension(ModelDoc2 model) => model.Parameter(DimensionName) as Dimension ??
        throw new IOException("The restore fixture extrusion dimension is unavailable.");

    private static PartSample Read(ModelDoc2 model, string path)
    {
        if (model is not PartDoc || !model.Visible ||
            !string.Equals(model.GetPathName(), path, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The live trial did not reopen the expected visible part.");
        var configuration = KitReader.ActiveConfigurationOf(model, DocType.Part);
        var dimension = FindDimension(model);
        try
        {
            var extension = model.Extension;
            try
            {
                var dependencies = ComObjects.AsStrings(extension.GetDependencies(false, false, false, true, false));
                if (configuration != "Default" || dependencies.Length != 0 ||
                    extension.ListExternalFileReferencesCount() != 0 ||
                    dimension.GetSystemValue3((int)swInConfigurationOpts_e.swThisConfiguration, null)
                        is not double[] { Length: 1 } depth || !double.IsFinite(depth[0]) ||
                    extension.GetMassProperties2(1, out var massStatus, false) is not double[] { Length: > 3 } mass ||
                    massStatus != (int)swMassPropertiesStatus_e.swMassPropertiesStatus_OK ||
                    !double.IsFinite(mass[3]) || mass[3] <= 0)
                    throw new IOException("The trial requires a measurable standalone part in Default.");
                return new(model.GetPathName(), configuration, dependencies.Length, depth[0], mass[3],
                    model.GetUpdateStamp(), model.GetSaveFlag());
            }
            finally { ComObjects.Release(extension); }
        }
        finally { ComObjects.Release(dimension); }
    }

    private static void RequireGeometryMatch(PartSample expected, PartSample actual)
    {
        if (Math.Abs(expected.DepthMetres - actual.DepthMetres) > 1e-8 ||
            Math.Abs(expected.VolumeM3 - actual.VolumeM3) > expected.VolumeM3 * VolumeRelativeTolerance)
            throw new IOException("The independently measured depth or solid volume did not reproduce the expected fixture.");
    }

    private static bool VolumeSeparates(PartSample smaller, PartSample larger) =>
        larger.VolumeM3 - smaller.VolumeM3 > larger.VolumeM3 * VolumeRelativeTolerance;

    private sealed record PartSample(string Path, string Configuration, int ReferenceCount, double DepthMetres,
        double VolumeM3, int UpdateStamp, bool SaveFlag);
}
#endif
