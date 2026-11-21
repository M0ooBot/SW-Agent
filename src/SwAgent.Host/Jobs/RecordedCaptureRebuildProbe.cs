#if HOLD_OFF_PROBE
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>A candidate for the standalone 20/25 mm fixture, built only with the opt-in probe.</summary>
internal sealed class RecordedCaptureRebuildProbe(ISldWorks app, CancellationToken cancel)
{
    private const double LiveVolume = 0.00011483517687777564;
    private const double DiskVolume = 0.00013989579662823846;
    private static readonly double[] LiveCentre = [-0.0027019486317721654, -0.00040278196994042085, 0.0107937006765996312];
    private static readonly double[] DiskCentre = [-0.00241450645072853, -0.00037432332821828586, 0.0128907459922965267];
    private readonly FixtureGeneration _generation = FixtureGeneration.Read(app);

    internal sealed record VerifiedCopy(string Path, FileFingerprint Fingerprint);

    internal VerifiedCopy? Run(JsonObject evidence, string source, FileFingerprint sourceFile, Func<JsonObject> sample)
    {
        var result = new JsonObject { ["passed"] = false, ["stage"] = "qualify-capture" };
        evidence["privateRebuild"] = result;
        try
        {
            if (evidence["saved"]?.GetValue<bool>() != true ||
                evidence["saveErrors"]?.GetValue<int>() != 0 ||
                evidence["saveWarnings"]?.GetValue<int>() != (int)swFileSaveWarning_e.swFileSaveWarning_NeedsRebuild ||
                evidence["copyExists"]?.GetValue<bool>() != true ||
                evidence["sameSourceState"]?.GetValue<bool>() != true ||
                evidence["sameSourceDisk"]?.GetValue<bool>() != true ||
                evidence["privateDiskCopyPath"]?.GetValue<string>() is not string diskPath)
                throw new IOException("The standalone candidate requires a preserving capture with only NeedsRebuild and a verified disk backup.");

            RequireSource(1, "beforePrivateWork");
            var raw = evidence["copyPath"]!.GetValue<string>();
            var rawFile = FileFingerprint.Read(raw);
            var diskFile = FileFingerprint.Read(diskPath);
            var folder = Path.GetDirectoryName(raw)!;
            var folderIdentity = FileObjectIdentity.ReadDirectory(folder);
            var working = Path.Combine(folder, "private-rebuild" + Path.GetExtension(raw));
            result["workingPath"] = working;
            result["rawSha256"] = rawFile.Sha256;
            if (diskFile.Sha256 != sourceFile.Sha256 || diskFile.Length != sourceFile.Length ||
                diskFile.Identity == sourceFile.Identity || rawFile.Identity == sourceFile.Identity ||
                rawFile.Identity == diskFile.Identity)
                throw new IOException("The private files are inconsistent with the recorded disk backup.");

            result["stage"] = "verify-disk-archive";
            _ = Inspect(diskPath, diskFile, true, result, "diskArchiveOpen", RequireSource,
                model => RecordGeometry("diskArchive", model, 0.025, DiskVolume, DiskCentre, clean: true));

            result["stage"] = "clone-and-rebuild";
            if (Path.Exists(working) || FileObjectIdentity.ReadDirectory(folder) != folderIdentity)
                throw new IOException("The rebuild destination must be new and inside the probe-owned directory.");
            ClosedPartSnapshot.Copy(raw, working);
            var cloned = FileFingerprint.Read(working);
            if (cloned.Sha256 != rawFile.Sha256 || cloned.Length != rawFile.Length ||
                cloned.Identity == rawFile.Identity || cloned.Identity == sourceFile.Identity)
                throw new IOException("The rebuild input is not an independent clone of the warning-bearing capture.");
            result["workingBeforeSha256"] = cloned.Sha256;
            var rebuilt = Inspect(working, cloned, false, result, "workingOpen", RequireSource, model =>
            {
                var before = RecordState("openedCapture", model, 0.020);
                if (before.RebuildStatus is not ((int)swModelRebuildStatus_e.swModelRebuildStatus_FullyRebuilt)
                    and not ((int)swModelRebuildStatus_e.swModelRebuildStatus_NonFrozenFeatureNeedsRebuild))
                    throw new IOException("The capture has an unknown or frozen rebuild state.");
                RequireSource(2, "beforePrivateForceRebuild");
                RequireWorking();
                cancel.ThrowIfCancellationRequested();
                var success = model.ForceRebuild3(true);
                result["forceRebuildSucceeded"] = success;
                var after = RecordGeometry("afterRebuild", model, 0.020, LiveVolume, LiveCentre, clean: false);
                if (!success || !before.Features.SequenceEqual(after.State.Features))
                    throw new IOException("The private part failed its rebuild or changed its feature tree.");

                result["stage"] = "persist-private-copy";
                RequireSource(2, "beforePrivateSave");
                RequireWorking();
                cancel.ThrowIfCancellationRequested();
                int errors = 0, warnings = 0;
                var saved = model.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings);
                result["privateSave"] = JsonSerializer.SerializeToNode(new { saved, errors, warnings });
                if (!saved || errors != 0 || warnings != 0 || model.GetSaveFlag())
                    throw new IOException("Saving the rebuilt private copy did not return a clean result.");
                return after;

                void RequireWorking()
                {
                    RequireOpen(working, model);
                    if (FileFingerprint.Read(working) != cloned || FileObjectIdentity.ReadDirectory(folder) != folderIdentity)
                        throw new IOException("The private rebuild input changed before the action.");
                }
            }, allowedWarnings: swFileLoadWarning_e.swFileLoadWarning_NeedsRegen);

            result["stage"] = "reopen-rebuilt-copy";
            var persisted = FileFingerprint.Read(working);
            result["persistedSha256"] = persisted.Sha256;
            if (persisted.Identity != cloned.Identity || persisted.Sha256 == cloned.Sha256 ||
                FileObjectIdentity.ReadDirectory(folder) != folderIdentity)
                throw new IOException("The private save did not persist updated bytes with the expected file and directory identity.");
            var reopened = Inspect(working, persisted, true, result, "reopen", RequireSource,
                model => RecordGeometry("reopened", model, 0.020, LiveVolume, LiveCentre, clean: true));
            if (!rebuilt.State.Features.SequenceEqual(reopened.State.Features) ||
                rebuilt.Centre.Zip(reopened.Centre).Any(pair => Math.Abs(pair.First - pair.Second) > 1e-8) ||
                FileFingerprint.Read(working) != persisted || FileFingerprint.Read(raw) != rawFile ||
                FileFingerprint.Read(diskPath) != diskFile)
                throw new IOException("An independent reopen did not reproduce the rebuilt geometry and feature tree, or a private archive changed.");

            result["stage"] = "verify-source";
            RequireSource(1, "afterPrivateWork");
            result["passed"] = true;
            result["stage"] = "private-rebuild-verified";
            return new(working, persisted);

            void RequireSource(int expectedCount, string checkpoint)
            {
                var after = sample();
                var sameDisk = FileFingerprint.Read(source) == sourceFile;
                result["sourceAfterPrivateWork"] = after.DeepClone();
                result["sourceDiskUnchanged"] = sameDisk;
                var active = app.ActiveDoc;
                try
                {
                    var activePath = (active as ModelDoc2)?.GetPathName();
                    var inventory = app.GetDocumentCount();
                    var matches = JsonNode.DeepEquals(evidence["before"], after);
                    var observation = new JsonObject
                    {
                        ["activePath"] = activePath,
                        ["openDocuments"] = inventory,
                        ["sourceMatchesCapture"] = matches,
                        ["diskFingerprintUnchanged"] = sameDisk,
                    };
                    if (!matches)
                        observation["source"] = after;
                    result[checkpoint] = observation;
                    if (inventory != expectedCount || FixtureGeneration.Read(app) != _generation ||
                        !matches || !sameDisk ||
                        !string.Equals(activePath, source, StringComparison.OrdinalIgnoreCase))
                        throw new IOException($"The source state, activation, disk file or inventory changed at {checkpoint}.");
                }
                finally { ComObjects.Release(active); }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
            COMException or System.ComponentModel.Win32Exception or AggregateException)
        {
            result["failure"] = ex.Message;
            return null;
        }

        PartState RecordState(string name, ModelDoc2 model, double depth)
        {
            var state = ReadState(model);
            var problems = state.Features.Where(feature => feature.ErrorCode != 0 || feature.Warning).ToArray();
            result[name] = JsonSerializer.SerializeToNode(new
            {
                state.Path,
                state.Configuration,
                state.Configurations,
                state.DepthMetres,
                state.DependencyEntryCount,
                state.ExternalReferenceCount,
                state.RebuildStatus,
                state.DiagnosticCount,
                state.UpdateStamp,
                state.SaveFlag,
                FeatureCount = state.Features.Length,
                FeatureTreeSha256 = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(state.Features))),
                FeatureErrorAndWarningCount = problems.Length,
                FeatureErrorsAndWarnings = problems.Take(12),
            });
            if (state.Configuration != "Default" || !state.Configurations.SequenceEqual(["Default"]) ||
                state.DependencyEntryCount != 0 || state.ExternalReferenceCount != 0 ||
                !double.IsFinite(state.DepthMetres) || Math.Abs(state.DepthMetres - depth) > 1e-8 ||
                !state.Features.Any(feature => feature.Name == "Boss-Extrude1" && !feature.Suppressed) ||
                problems.Length != 0 || state.DiagnosticCount != 0)
                throw new IOException($"The {name} part failed configuration, reference, dimension or feature diagnostics.");
            return state;
        }

        Geometry RecordGeometry(string name, ModelDoc2 model, double depth, double volume, double[] centre, bool clean)
        {
            var before = RecordState(name + "BeforeVolume", model, depth);
            var extension = model.Extension;
            try
            {
                var mass = extension.GetMassProperties2(1, out var status, false);
                result[name + "MassStatus"] = status;
                if (mass is not double[] { Length: > 3 } values ||
                    status != (int)swMassPropertiesStatus_e.swMassPropertiesStatus_OK ||
                    values.Take(4).Any(value => !double.IsFinite(value)) ||
                    Math.Abs(values[3] - volume) > volume * 1e-6 ||
                    values.Take(3).Zip(centre).Any(pair => Math.Abs(pair.First - pair.Second) > 1e-8))
                    throw new IOException($"The {name} part failed the known whole-part geometry check.");
                var after = RecordState(name, model, depth);
                if (before.RebuildStatus != 0 || after.RebuildStatus != 0 || (clean && (before.SaveFlag || after.SaveFlag)))
                    throw new IOException($"The {name} part still needs a rebuild or has unexpected unsaved changes.");
                result[name + "CentreMetres"] = JsonSerializer.SerializeToNode(values[..3]);
                result[name + "VolumeM3"] = values[3];
                return new(after, values[..3]);
            }
            finally { ComObjects.Release(extension); }
        }
    }

    private T Inspect<T>(string path, FileFingerprint fingerprint, bool readOnly, JsonObject result, string sample,
        Action<int, string> requireSource, Func<ModelDoc2, T> inspect, swFileLoadWarning_e allowedWarnings = 0)
    {
        cancel.ThrowIfCancellationRequested();
        if (ClosedPartReferenceGraph.ReadDirect(app, path).Length != 0)
            throw new IOException("The fixture candidate requires a closed standalone part without dependencies.");
        if (app.GetDocumentCount() != 1 || FixtureGeneration.Read(app) != _generation ||
            FileFingerprint.Read(path) != fingerprint)
            throw new IOException("The private part or disposable inventory changed before open.");
        var existing = app.GetOpenDocumentByName(path);
        try
        {
            if (existing is not null)
                throw new IOException("The private part was already open.");
        }
        finally { ComObjects.Release(existing); }
        using var authority = new PreparedFixtureAuthority(_generation,
            new Dictionary<string, FileObjectIdentity>(StringComparer.OrdinalIgnoreCase) { [path] = fingerprint.Identity });
        var model = OpenHidden(path, readOnly, out var errors, out var warnings);
        result[sample] = JsonSerializer.SerializeToNode(new { path, readOnly, errors, warnings });
        if (model is null)
            throw new IOException("OpenDoc6 did not open the private part.");
        try
        {
            if ((warnings & (int)swFileLoadWarning_e.swFileLoadWarning_AlreadyOpen) != 0)
                throw new IOException("OpenDoc6 returned an already-open part.");
            RequireOpen(path, model);
            authority.RecordOpen(FixtureGeneration.Read(app), path, model);
            T value;
            try
            {
                if (errors != 0 || (warnings != 0 && warnings != (int)allowedWarnings) ||
                    model.IsOpenedReadOnly() != readOnly || model.Visible ||
                    app.GetDocumentCount() != 2 || FileFingerprint.Read(path) != fingerprint)
                    throw new IOException($"Private part open returned an unexpected result (errors {errors}, warnings {warnings}).");
                requireSource(2, sample + "SourceAfterOpen");
                value = inspect(model);
                requireSource(2, sample + "SourceAfterInspection");
            }
            catch (Exception primary)
            {
                try { Close(); }
                catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
                throw;
            }
            Close();
            requireSource(1, sample + "SourceAfterClose");
            return value;
        }
        finally { ComObjects.Release(model); }

        void Close()
        {
            authority.Act(FixtureGeneration.Read(app), path, model, () =>
            {
                RequireOpen(path, model);
                app.QuitDoc(path);
                return true;
            });
            if (app.GetDocumentCount() != 1)
                throw new IOException("Closing the private part did not restore the disposable inventory.");
        }
    }

    private ModelDoc2? OpenHidden(string path, bool readOnly, out int errors, out int warnings)
    {
        var host = new SldWorksHiddenDocHost(app, _generation.Pid, _generation.Started);
        var type = (int)swDocumentTypes_e.swDocPART;
        var previous = host.GetDocumentVisible(type);
        try
        {
            host.SetDocumentVisible(false, type);
            return UndoProbeJob.OpenNative(app, path, readOnly, out errors, out warnings);
        }
        finally { host.SetDocumentVisible(previous, type); }
    }

    private void RequireOpen(string path, ModelDoc2 model)
    {
        var current = app.GetOpenDocumentByName(path);
        try
        {
            if (current is not ModelDoc2 actual || actual is not PartDoc || !UndoProbeJob.SameDocument(model, actual) ||
                !string.Equals(actual.GetPathName(), path, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The current private path does not identify the owned part.");
        }
        finally { ComObjects.Release(current); }
    }

    private static PartState ReadState(ModelDoc2 model)
    {
        var extension = model.Extension;
        var dimension = model.Parameter("D1@Boss-Extrude1");
        try
        {
            if (dimension is not Dimension extrusion ||
                extrusion.GetSystemValue3((int)swInConfigurationOpts_e.swThisConfiguration, null)
                    is not double[] { Length: 1 } depth)
                throw new IOException("The private fixture does not expose the expected extrusion dimension.");
            return new(model.GetPathName(), KitReader.ActiveConfigurationOf(model, DocType.Part),
                ComObjects.AsStrings(model.GetConfigurationNames()), depth[0],
                ComObjects.AsStrings(extension.GetDependencies(false, false, false, true, false)).Length,
                extension.ListExternalFileReferencesCount(), extension.NeedsRebuild2, extension.GetWhatsWrongCount(),
                ReadFeatures(model), model.GetUpdateStamp(), model.GetSaveFlag());
        }
        finally
        {
            ComObjects.Release(dimension);
            ComObjects.Release(extension);
        }
    }

    private static FeatureState[] ReadFeatures(ModelDoc2 model)
    {
        var rows = new List<FeatureState>();
        Walk(model.FirstFeature() as Feature, 0);
        return [.. rows];

        void Walk(Feature? feature, int depth)
        {
            while (feature is not null)
            {
                Feature? next;
                try
                {
                    if (rows.Count >= 256 || depth >= 16)
                        throw new IOException("The private fixture feature walk exceeded its expected bounds.");
                    var code = feature.GetErrorCode2(out var warning);
                    rows.Add(new(feature.Name, feature.GetTypeName2(), depth, feature.IsSuppressed(), code, warning));
                    Walk(feature.GetFirstSubFeature() as Feature, depth + 1);
                    next = (depth == 0 ? feature.GetNextFeature() : feature.GetNextSubFeature()) as Feature;
                }
                finally { ComObjects.Release(feature); }
                feature = next;
            }
        }
    }

    private sealed record FeatureState(string Name, string Type, int Depth, bool Suppressed, int ErrorCode, bool Warning);
    private sealed record PartState(string Path, string? Configuration, string[] Configurations, double DepthMetres,
        int DependencyEntryCount, int ExternalReferenceCount, int RebuildStatus, int DiagnosticCount,
        FeatureState[] Features, int UpdateStamp, bool SaveFlag);
    private sealed record Geometry(PartState State, double[] Centre);
}
#endif
