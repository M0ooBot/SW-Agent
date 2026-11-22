#if DEBUG
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
#if HOLD_OFF_PROBE && LIVE_PART_WRITE_CANDIDATE
using SwAgent.Core.Paths;
using SwAgent.Host.Connection;
#endif
#if HOLD_OFF_PROBE
using SwAgent.Host.Documents;
#endif
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>The Phase D hand-undo probe. Each call runs on the attached worker's STA.</summary>
internal static class UndoProbeJob
{
    private const string OriginalFeature = "Boss-Extrude1";
    private const string RenamedFeature = "PhaseDUndoRename";
    private const string SpikeRoot = @"C:\SwAgentSpikes";
    private static string? _folder;
    private static PreparedFixtureAuthority? _authority;
#if HOLD_OFF_PROBE
    private sealed record RecordedCaptureCleanup(string Token, string Path, JsonObject Sample, FileFingerprint File,
        bool VerifyPrivateRebuild, bool RequiresVerifiedCopy, RecordedCaptureRebuildProbe.VerifiedCopy? VerifiedCopy);
    private static RecordedCaptureCleanup? _recordedCleanup;
    private static string? _attendedStepOutput;
    private static RecordedCaptureRebuildProbe.VerifiedCopy? _restorableCapture;
#endif
#if HOLD_OFF_PROBE && LIVE_PART_WRITE_CANDIDATE
    private static (FixtureGeneration Generation, string Path, FileObjectIdentity Directory)? _liveWriteEvidence;
#endif

    internal static JsonObject Run(ISldWorks app, DataRoot data, JsonElement payload, RunMessage run, Action<IpcMessage> send,
        CancellationToken releaseInput, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var args = new Payload(payload, "undoProbe");
        var action = args.RequiredString("action");
#if HOLD_OFF_PROBE && LIVE_PART_WRITE_CANDIDATE
        if (action == "sampleRetainedLiveWritePair")
        {
            var change = args.RequiredString("changeId");
            var outcome = args.OptionalChoice("outcome", "partial", "partial", "ok", "restored");
            args.RejectUnknown();
            return SampleRetainedLiveWritePair(app, data, change, outcome, cancel);
        }
        if (action == "sampleInterruptedLiveEdit")
        {
            var change = args.RequiredString("changeId");
            var stamp = args.RequiredInt("baselineStamp", 0, int.MaxValue);
            args.RejectUnknown();
            var (interruptedPath, _) = RequireUnchangedInterruptedEdit(app, data, change, stamp);
            return ObserveLiveWritePair(app, interruptedPath,
                FileObjectIdentity.ReadDirectory(Path.GetDirectoryName(interruptedPath)!), cancel);
        }
        if (action == "holdOffModal")
        {
            var change = args.RequiredString("changeId");
            var witness = args.RequiredInt("witnessPid", 1, int.MaxValue);
            var autoClose = args.OptionalBool("autoClose", false);
            var keyboard = args.OptionalBool("keyboard", false);
            args.RejectUnknown();
            if (keyboard && autoClose)
                throw new ArgumentException("The keyboard trial requires manual modal dismissal.");
            var fixturePath = RetainedLiveWritePath(app, data, change, "restored");
            return HoldOffModalProbe.Run(app, fixturePath, () => LivePartState.WithLive(app, fixturePath, Read),
                witness, autoClose, keyboard, run, send, releaseInput, cancel);
        }
        if (action == "inspectHoldOffIdle")
        {
            var change = args.RequiredString("changeId");
            args.RejectUnknown();
            var fixturePath = RetainedLiveWritePath(app, data, change, "restored");
            return HoldOffModalProbe.InspectIdlePanel(app, fixturePath, () => LivePartState.WithLive(app, fixturePath, Read));
        }
#endif
        if (action == "prepare")
        {
            var fixtureRun = args.RequiredString("fixtureRun");
            var pid = args.RequiredInt("pid", 1, int.MaxValue);
            args.RejectUnknown();
            if (pid != app.GetProcessID())
                throw new InvalidOperationException($"The pinned SolidWorks PID is not {pid}.");
            return Prepare(app, fixtureRun, FixtureGeneration.Read(app));
        }

#if HOLD_OFF_PROBE
        if (action == "sampleStandalonePair")
        {
            var folder = Guid.ParseExact(args.RequiredString("folder"), "N");
            args.RejectUnknown();
            return PairedStandaloneProbe.Inspect(app, folder, cancel);
        }

        if (action is "openNativeParentUndo" or "openPublicLoadedChild" or "observeNativeParentSaved" or "observeNativeParentUndo" or "closeNativeParentUndo")
        {
            var change = args.OptionalString("changeId") ?? string.Empty;
            args.RejectUnknown();
            return LiveAssemblyRestoreProbe.NativeParentUndoControl(app, data, action, change, cancel);
        }

        if (action is "openPublicBatch" or "samplePublicBatch" or "closePublicBatch" or "armPublicBatchMate" or
            "armPublicBatchFailureAfterRelease" or "armPublicBatchFailureAfterReplacement" or
            "changePublicBatchChildAppearance" or "resetPublicBatchChildAppearance")
        {
            var change = args.OptionalString("changeId") ?? string.Empty;
            args.RejectUnknown();
            return LiveAssemblyRestoreProbe.PublicBatchFixtureAction(app, data, action, change, cancel);
        }

        if (action == "retryAssemblyComponentRestore")
        {
            var pid = args.RequiredInt("pid", 1, int.MaxValue);
            var token = Guid.ParseExact(args.RequiredString("retryToken"), "D");
            args.RejectUnknown();
            var generation = FixtureGeneration.Read(app);
            if (generation.Pid != pid)
                throw new IOException("The pinned SolidWorks process does not match the interrupted test.");
            return LiveAssemblyRestoreProbe.RetryMulti(app, generation, token, cancel);
        }

        if (action == "restoreAssemblyComponent")
        {
            var pid = args.RequiredInt("pid", 1, int.MaxValue);
            var mode = args.OptionalChoice("mode", "clean", "clean", "dirty", "reopen", "divergent", "divergent-rebuilt",
                "multi-success", "multi-release-failure", "multi-replace-failure", "multi-compensation-interrupted", "multi-refuse-parent-close",
                "public-batch-prepare", "public-native-parent-prepare", "public-native-mated-parent-prepare");
            args.RejectUnknown();
            var generation = FixtureGeneration.Read(app);
            if (generation.Pid != pid)
                throw new InvalidOperationException($"The pinned SolidWorks PID is not {pid}.");
            return LiveAssemblyRestoreProbe.Run(app, generation, mode, cancel);
        }
#endif
        var fixture = args.OptionalChoice("fixture", "", "dimension", "rename");
#if HOLD_OFF_PROBE
        var cleanupToken = action == "reopenRecordedCapture" ? args.RequiredString("cleanupToken") : null;
#endif
        args.RejectUnknown();
        if (_folder is null || fixture.Length == 0)
            throw new InvalidOperationException("Prepare the undo probe on this instance first and name its fixture.");
        var path = Path.Combine(_folder, fixture + ".SLDPRT");
#if HOLD_OFF_PROBE && LIVE_PART_WRITE_CANDIDATE
        if (action == "sampleLiveWritePair" && fixture == "dimension")
            return SampleLiveWritePair(app, path, cancel);
#endif
#if HOLD_OFF_PROBE
        if (action == "reopenRecordedCapture" && fixture == "dimension")
            return ReopenRecordedCapture(app, path, cleanupToken!);
#endif
        RequirePreparedPath(app, path);
        return action switch
        {
            "open" => ReadOpened(app, path, readOnly: false, close: false),
            "openAdditional" => InspectPrepared(app, path, open: true),
            "closeFixture" => InspectPrepared(app, path, open: false),
            "sample" => ReadActive(app, path, close: false),
#if HOLD_OFF_PROBE
            "holdOff" or "holdOffStall" or "holdOffExpiry" when fixture == "dimension" =>
                HoldOffProbe.Run(app, path, () => ReadActive(app, path, close: false), action,
                    run, send, releaseInput, cancel),
            "captureLive" or "captureLiveWithoutRebuild" when fixture == "dimension" =>
                LiveCopyProbe.Run(app, path, () => ReadActive(app, path, close: false),
                    avoidRebuild: action == "captureLiveWithoutRebuild", cancel),
            "prepareRecordedDivergent" when fixture == "dimension" =>
                PrepareRecordedDivergent(app, path, cancel),
            "captureRecordedUndo" or "captureRecordedUndoWithoutRebuild" when fixture == "dimension" =>
                CaptureRecordedUndo(app, path,
                    avoidRebuild: action == "captureRecordedUndoWithoutRebuild", cancel),
            "rebuildRecordedUndoCapture" or "rebuildHandUndoCapture" when fixture == "dimension" =>
                CaptureRecordedUndo(app, path, avoidRebuild: true, cancel, verifyPrivateRebuild: true,
                    recorded: action == "rebuildRecordedUndoCapture"),
            "restoreRoundTripControl" when fixture == "dimension" =>
                LivePartRestoreProbe.Run(app, path, cancel),
            "prepareOpenStep" when fixture == "dimension" => PrepareOpenStep(app, path, cancel),
            "armOpenStepRecovery" or "armStaleOpenStepApproval" when fixture == "dimension" && _recordedCleanup is { } cleanup &&
                _attendedStepOutput is { } output && string.Equals(path, cleanup.Path, StringComparison.OrdinalIgnoreCase) =>
                OpenStepRecoveryProbe.Arm(app, path, output, cleanup.File, staleApproval: action == "armStaleOpenStepApproval"),
            "samplePlanarFaces" when fixture == "dimension" => PlanarFaceProbe.Sample(app, path, cancel),
            "restoreRebuiltCaptureControl" when fixture == "dimension" =>
                RestoreRebuiltCapture(app, cancel),
#endif
            "reopen" => Reopen(app, path),
            "close" => ReadActive(app, path, close: true),
            _ => throw new InvalidOperationException($"Unknown undo probe action {action}."),
        };
    }

    private static PreparedFixtureAuthority Authority => _authority ??
        throw new InvalidOperationException("Prepare the complete fixture set before using it.");

#if HOLD_OFF_PROBE && LIVE_PART_WRITE_CANDIDATE
    private static JsonObject SampleLiveWritePair(ISldWorks app, string path, CancellationToken cancel)
    {
        var generation = FixtureGeneration.Read(app);
        var parent = Path.GetDirectoryName(path)!;
        var directory = (generation, path, FileObjectIdentity.ReadDirectory(parent));
        if (_liveWriteEvidence != directory)
        {
            RequirePreparedPath(app, path);
            _liveWriteEvidence = directory;
        }

        return ObserveLiveWritePair(app, path, directory.Item3, cancel);
    }

    private static JsonObject SampleRetainedLiveWritePair(ISldWorks app, DataRoot data, string id, string outcome,
        CancellationToken cancel)
    {
        var path = RetainedLiveWritePath(app, data, id, outcome);
        return ObserveLiveWritePair(app, path, FileObjectIdentity.ReadDirectory(Path.GetDirectoryName(path)!), cancel);
    }

    private static string RetainedLiveWritePath(ISldWorks app, DataRoot data, string id, string outcome) =>
        RetainedLiveWritePath(app, data, id, outcome, out _);

    private static string RetainedLiveWritePath(ISldWorks app, DataRoot data, string id, string outcome,
        out LivePartWriteRequest request, string? requiredTool = null)
    {
        if (id.Length != 28 || !id.StartsWith("c_", StringComparison.Ordinal) || !id.AsSpan(2).ToString().All(char.IsAsciiLetterOrDigit))
            throw new ArgumentException("A valid durable live part change ID is required.");
        var record = Path.Combine(data.ChangesDir, id + ".json");
        using var json = JsonDocument.Parse(File.ReadAllBytes(record));
        var root = json.RootElement;
        var expectedTool = requiredTool ?? (outcome == "ok" ? SnippetRequest.Tool : "sw_undo_change");
        if (root.GetProperty("id").GetString() != id || root.GetProperty("tool").GetString() != expectedTool ||
            root.GetProperty("outcome").GetString() != outcome)
            throw new IOException($"The evidence action requires a live-part change with outcome '{outcome}' in this profile.");
        if (requiredTool == SnippetRequest.Tool && outcome == "partial" &&
            (!root.TryGetProperty("reportError", out var interruption) || interruption.GetString() is not ("cancelled" or "timeout")))
            throw new IOException("The partial edit must be recorded as stopped or past its deadline.");
        request = LivePartWriteRequest.Parse(root.GetProperty("approval"));
        var generation = FixtureGeneration.Read(app);
        var path = request.Plan.Scope.Edit.Target;
        var parent = Path.GetDirectoryName(path)!;
        var fixture = Path.GetFileName(parent);
        const string prefix = "phaseD-undo-";
        if (request.ChangeId != id || request.Plan.Scope.Instance != new InstanceRef(generation.Pid, generation.Started) ||
            !string.Equals(Path.GetDirectoryName(parent), Path.Combine(SpikeRoot, "fixtures"), StringComparison.OrdinalIgnoreCase) ||
            !fixture.StartsWith(prefix, StringComparison.Ordinal) || !Guid.TryParseExact(fixture[prefix.Length..], "N", out _) ||
            !string.Equals(Path.GetFileName(path), "dimension.SLDPRT", StringComparison.OrdinalIgnoreCase))
            throw new IOException("The interrupted change does not bind the exact disposable fixture and process generation.");
        _ = WritePreflight.ResolveDeclaredPath(path, "The disposable evidence fixture");
        return path;
    }

    private static (string Path, WriteFileState Disk) RequireUnchangedInterruptedEdit(ISldWorks app, DataRoot data,
        string changeId, int baselineStamp)
    {
        var path = RetainedLiveWritePath(app, data, changeId, "partial", out var request, SnippetRequest.Tool);
        var plan = request.Plan;
        if (plan.Scope.PriorChangeId is not null || plan.Scope.Edit.SaveToCurrentPath || plan.Dirty ||
            LivePartWritePreflight.ReadFile(path) != plan.Disk)
            throw new IOException("Only an interrupted edit with the original clean disposable disk state can be sampled.");
        using var scope = new UiDocumentScope();
        if (scope.Inventory(app) is not [var only] || scope.Active(app) != only || !PathIdentity.Comparer.Equals(only.Path, path))
            throw new IOException("The exact interrupted fixture must be the sole active model.");
        LivePartState.WithLive(app, path, model =>
        {
            var state = Read(model);
            if (scope.Identify(model) != only || state["saveFlag"]?.GetValue<bool>() != false ||
                state["updateStamp"]?.GetValue<int>() != baselineStamp || state["configuration"]?.GetValue<string>() != "Default" ||
                state["depthMetres"]?.GetValue<double>() is not { } metres || !LivePartDimension.SameValue(metres, plan.LiveMetres))
                throw new IOException("The live disposable fixture differs from its clean baseline.");
            return 0;
        });
        return (path, plan.Disk);
    }

    internal static JsonObject CloseUnchangedInterruptedEdit(ISldWorks app, DataRoot data, JsonElement payload,
        Func<bool> isHolding, CancellationToken cancel)
    {
        var args = new Payload(payload, "undoProbe");
        _ = args.RequiredString("action");
        var change = args.RequiredString("changeId");
        var stamp = args.RequiredInt("baselineStamp", 0, int.MaxValue);
        args.RejectUnknown();
        using var scope = new UiDocumentScope();
        var original = scope.Active(app);
        var (path, disk) = RequireUnchangedInterruptedEdit(app, data, change, stamp);
        cancel.ThrowIfCancellationRequested();
        if (original is null || scope.Active(app) != original || scope.Inventory(app) is not [var only] ||
            only != original || !isHolding())
            throw new IOException("The input hold or the exact disposable model changed before close.");
        app.QuitDoc(path);
        if (scope.Inventory(app).Length != 0 || LivePartWritePreflight.ReadFile(path) != disk)
            throw new IOException("The disposable fixture did not close with its original disk state.");
        return new JsonObject { ["closedFixture"] = true, ["openDocuments"] = 0, ["retainedChange"] = change };
    }

    internal static JsonObject CloseRetainedLiveWritePair(AttachedInstance instance, DataRoot data, JsonElement payload,
        HiddenDoc<ModelDoc2> hidden, Func<bool> isHolding, CancellationToken cancel)
    {
        var args = new Payload(payload, "undoProbe");
        _ = args.RequiredString("action");
        var change = args.RequiredString("changeId");
        args.RejectUnknown();
        var app = (ISldWorks)instance.App;
        var path = RetainedLiveWritePath(app, data, change, "restored", out var restored);
        var approved = restored.Plan.Scope;
        var predecessorOutcome = approved.Edit.SaveToCurrentPath ? "ok" : "restored";
        if (approved.PriorChangeId is not { } predecessor ||
            !StringComparer.OrdinalIgnoreCase.Equals(path,
                RetainedLiveWritePath(app, data, predecessor, predecessorOutcome, out _)))
            throw new IOException("An exact verified restore of the standalone test pair is required for cleanup.");
        LivePartWritePreflight.RequireOwnership(approved, instance, cancel);
        var archive = LivePartBackup.Read(data, approved);
        using var storage = ClosedFileSetRecovery.OpenGroup(data, predecessor);
        var file = LivePartWritePreflight.ReadFile(path);
        if (!archive.Pair || !archive.Dirty || restored.Plan.RestoreDisk != archive.Disk ||
            file.Sha256 != archive.Disk.Sha256 || file.Length != archive.Disk.Length)
            throw new IOException("The original archived disk bytes and expected dirty live fixture are required.");
        using var scope = new UiDocumentScope();
        var active = scope.Active(app);
        using var live = LivePartState.WithLive(app, path, model => LivePartState.Capture(model, archive.Dimension, cancel));
        hidden.With(Path.Combine(storage.Path, LivePartBackup.LiveLeaf), model =>
        {
            using var archived = LivePartState.Capture(model, archive.Dimension, cancel);
            if (!live.Dirty || archived.Dirty || !live.SameModel(archived, (PartDoc)model))
                throw new IOException("The archived native live copy differs from the current fixture.");
            return 0;
        }, cancel, allowedOpenWarnings: 0);
        archive.RequireFiles(storage);
        LivePartWritePreflight.RequireOwnership(approved, instance, cancel);
        LivePartState.WithLive(app, path, model =>
        {
            using var current = LivePartState.Capture(model, archive.Dimension, cancel);
            if (!isHolding() || scope.Active(app) != active || scope.Identify(model) != active ||
                scope.Inventory(app) is not [var only] || only != active ||
                !live.SameLiveState(current, (PartDoc)model) || LivePartWritePreflight.ReadFile(path) != file)
                throw new IOException("The disposable live fixture or its disk state changed before cleanup.");
            return 0;
        });
        app.QuitDoc(path);
        if (scope.Inventory(app).Length != 0 || LivePartWritePreflight.ReadFile(path) != file)
            throw new IOException("The test fixture did not close with its original disk state.");
        return new JsonObject { ["closedFixture"] = true, ["openDocuments"] = 0, ["retainedChange"] = predecessor };
    }

    private static JsonObject ObserveLiveWritePair(ISldWorks app, string path, FileObjectIdentity directory,
        CancellationToken cancel)
    {
        using var folder = OutputDirectory.Pin(Path.GetDirectoryName(path)!, directory);
        using var scope = new UiDocumentScope();
        var active = scope.Active(app);
        if (active is null || !string.Equals(active.Path, path, StringComparison.OrdinalIgnoreCase) ||
            scope.Inventory(app) is not [var only] || only != active)
            throw new IOException("Evidence requires the prepared path in the only visible fixture window.");
        var fingerprint = FileFingerprint.Read(path);
        var copy = Path.Combine(folder.Path, $"live-write-disk-{Guid.NewGuid():N}.SLDPRT");
        var before = LivePartState.WithLive(app, path, Read);
        cancel.ThrowIfCancellationRequested();
        folder.RequireCurrent();
        ClosedPartSnapshot.Copy(path, copy);
        var copied = FileFingerprint.Read(copy);
        var after = LivePartState.WithLive(app, path, Read);
        if (!JsonNode.DeepEquals(before, after) || scope.Active(app) != active ||
            FileFingerprint.Read(path) != fingerprint || copied.Identity == fingerprint.Identity ||
            copied.Length != fingerprint.Length || copied.Sha256 != fingerprint.Sha256)
            throw new IOException("The live or disk evidence changed while copying the saved bytes.");
        return new JsonObject
        {
            ["live"] = after,
            ["savedSha256"] = fingerprint.Sha256,
            ["savedIdentity"] = JsonSerializer.SerializeToNode(fingerprint.Identity, JsonSerializerOptions.Web),
            ["privateDiskCopy"] = copy,
            ["privateDiskCopySha256"] = copied.Sha256,
        };
    }
#endif

#if HOLD_OFF_PROBE
    private static JsonObject PrepareOpenStep(ISldWorks app, string path, CancellationToken cancel)
    {
        if (app.GetDocumentCount() != 0)
            throw new InvalidOperationException("The attended STEP fixture requires the disposable instance to be empty.");
        var original = FileFingerprint.Read(path);
        var trial = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(path)!, $"attended-step-{Guid.NewGuid():N}"));
        var originalCopy = Path.Combine(trial.FullName, "baseline.SLDPRT");
        var output = trial.CreateSubdirectory("output").FullName;
        ClosedPartSnapshot.Copy(path, originalCopy);
        var archived = FileFingerprint.Read(originalCopy);
        if (archived.Identity == original.Identity || archived.Sha256 != original.Sha256 ||
            FileFingerprint.Read(path) != original)
            throw new IOException("The prepared 20 mm baseline could not be backed up.");
        var model = OpenPrepared(app, path, readOnly: false);
        try
        {
            var saved = ActOnPrepared(app, path, model, () =>
            {
                cancel.ThrowIfCancellationRequested();
                var before = Read(model);
                if (before["depthMetres"]?.GetValue<double>() != 0.020 || model.GetSaveFlag() ||
                    FileFingerprint.Read(path) != original)
                    throw new IOException("The prepared source is no longer the clean 20 mm fixture.");
                LiveCopyProbe.RecordDimensionEdit(model);
                int errors = 0, warnings = 0;
                if (!model.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings) ||
                    errors != 0 || warnings != 0 || model.GetSaveFlag())
                    throw new IOException($"The disposable 25 mm control save failed ({errors}/{warnings}).");
                return FileFingerprint.Read(path);
            });
            if (saved.Identity != original.Identity || saved.Sha256 == original.Sha256)
                throw new IOException("The disposable saved file did not retain its original file identity and new bytes.");
            ClosePrepared(app, path, model);
            var disk = ReadOpened(app, path, readOnly: true, close: true);
            if (disk["depthMetres"]?.GetValue<double>() != 0.025 || disk["saveFlag"]?.GetValue<bool>() != false)
                throw new IOException("The persisted fixture did not independently reopen as a clean 25 mm part.");
            var live = OpenPrepared(app, path, readOnly: false);
            try
            {
                return ActOnPrepared(app, path, live, () =>
                {
                    cancel.ThrowIfCancellationRequested();
                    LiveCopyProbe.RecordDimensionEdit(live, 0.022);
                    var feature = (live as PartDoc)?.FeatureByName(OriginalFeature) as Feature;
                    try
                    {
                        if (feature?.Select2(false, 17) != true)
                            throw new IOException("The probe could not mark the prepared source selection.");
                    }
                    finally { ComObjects.Release(feature); }
                    var sample = Read(live);
                    if (sample["depthMetres"]?.GetValue<double>() != 0.022 || !live.GetSaveFlag() ||
                        FileFingerprint.Read(path) != saved)
                        throw new IOException("The disposable part is not dirty 22 mm over its unchanged 25 mm disk state.");
                    var token = Guid.NewGuid().ToString("N");
                    _recordedCleanup = new(token, path, sample, saved, false, false, null);
                    _attendedStepOutput = output;
                    return new JsonObject
                    {
                        ["live"] = sample.DeepClone(),
                        ["disk"] = disk,
                        ["diskSha256"] = saved.Sha256,
                        ["outputFolder"] = output,
                        ["cleanupToken"] = token,
                    };
                });
            }
            catch (OperationCanceledException) when (!live.GetSaveFlag() && FileFingerprint.Read(path) == saved)
            {
                ClosePrepared(app, path, live);
                throw;
            }
            finally { ComObjects.Release(live); }
        }
        finally { ComObjects.Release(model); }
    }

    private static JsonObject PrepareRecordedDivergent(ISldWorks app, string path, CancellationToken cancel)
    {
        var evidence = new JsonObject { ["fixturePath"] = path };
        LiveCopyProbe.PrepareRecordedUndo(app, path, () => ReadStandaloneCaptureSource(app, path), evidence, cancel);
        return evidence;
    }

    private static JsonObject CaptureRecordedUndo(ISldWorks app, string path, bool avoidRebuild, CancellationToken cancel,
        bool verifyPrivateRebuild = false, bool recorded = true)
    {
        var evidence = new JsonObject
        {
            ["fixtureOrigin"] = recorded ? "recorded-api-undo" : "hand-undo",
            ["fixturePath"] = path,
            ["stage"] = "open-fixture",
            ["openedByInvocation"] = false,
        };
        try
        {
            if (recorded)
                ReadOpened(app, path, readOnly: false, close: false);
            _recordedCleanup = null;
            _restorableCapture = null;
            evidence["openedByInvocation"] = recorded;
            JsonObject Sample() => verifyPrivateRebuild ? ReadStandaloneCaptureSource(app, path) : ReadActive(app, path, close: false);
            var capture = recorded
                ? LiveCopyProbe.RunRecordedUndo(app, path, Sample, evidence, avoidRebuild, cancel)
                : LiveCopyProbe.Run(app, path, Sample, avoidRebuild, cancel);
            foreach (var (key, value) in capture)
                evidence[key] = value?.DeepClone();

            evidence["stage"] = "verify-cleanup-state";
            if (capture["after"] is JsonObject after && capture["sameSourceDisk"]?.GetValue<bool>() == true)
            {
                var file = FileFingerprint.Read(path);
                if (file.Sha256 != capture["sourceDiskAfterSha256"]?.GetValue<string>() ||
                    !JsonNode.DeepEquals(ReadActive(app, path, close: false), after))
                    throw new InvalidOperationException("The fixture changed after capture. The open window was preserved.");
                RecordPrivateDiskCopy(path, file, capture["copyPath"]!.GetValue<string>(), evidence);
                RecordedCaptureRebuildProbe.VerifiedCopy? verified = null;
                if (verifyPrivateRebuild)
                {
                    verified = new RecordedCaptureRebuildProbe(app, cancel).Run(evidence, path, file, Sample);
                    if (app.GetDocumentCount() != 1 || FileFingerprint.Read(path) != file ||
                        !JsonNode.DeepEquals(Sample(), after))
                        throw new IOException("The original or inventory changed during private verification. Open windows were preserved.");
                    if (!recorded && verified is null)
                    {
                        evidence["stage"] = "private-rebuild-refused";
                        return evidence;
                    }
                }
                var token = Guid.NewGuid().ToString("N");
                _recordedCleanup = new(token, path, (JsonObject)after.DeepClone(), file, verifyPrivateRebuild, !recorded, verified);
                evidence["cleanupToken"] = token;
            }
            else
            {
                evidence["recordedUndoError"] = "Post-capture ownership or disk state could not be verified. The open window was preserved.";
                return evidence;
            }
            evidence["stage"] = "capture-collected";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
            COMException or System.ComponentModel.Win32Exception)
        {
            evidence["recordedUndoError"] = ex.Message;
        }
        return evidence;
    }

    private static JsonObject ReadStandaloneCaptureSource(ISldWorks app, string path)
    {
        var current = app.GetOpenDocumentByName(path);
        try
        {
            if (current is not ModelDoc2 model || current is not PartDoc || !model.Visible || model.IsOpenedReadOnly())
                throw new InvalidOperationException("The prepared source must be a visible writable part at its path.");
            return ActOnPrepared(app, path, model, () =>
            {
                var extension = model.Extension;
                try
                {
                    var sample = Read(model);
                    if (sample["configuration"]?.GetValue<string>() != "Default" ||
                        sample["featureName"]?.GetValue<string>() != OriginalFeature ||
                        !ComObjects.AsStrings(model.GetConfigurationNames()).SequenceEqual(["Default"]) ||
                        extension.GetDependencies(false, false, false, true, false) is not (null or Array { Length: 0 }) ||
                        extension.ListExternalFileReferencesCount() != 0)
                        throw new IOException("The source is not the known standalone Default dimension fixture.");
                    return sample;
                }
                finally { ComObjects.Release(extension); }
            });
        }
        finally { ComObjects.Release(current); }
    }

    private static void RecordPrivateDiskCopy(string path, FileFingerprint expected, string liveCopyPath, JsonObject evidence)
    {
        var directory = Path.GetDirectoryName(liveCopyPath)!;
        var archive = Path.Combine(directory, "recorded-disk-25-" + Guid.NewGuid().ToString("N") + ".SLDPRT");
        try
        {
            RequirePlainPath(directory, directory: true);
            if (FileFingerprint.Read(path) != expected)
                throw new IOException("The original disk file changed before the private disk copy.");
            ClosedPartSnapshot.Copy(path, archive);
            var actual = FileFingerprint.Read(archive);
            if (actual.Identity == expected.Identity || actual.Length != expected.Length ||
                actual.Sha256 != expected.Sha256 || FileFingerprint.Read(path) != expected)
                throw new IOException("The private copy could not be verified against the saved disk file.");
            evidence["privateDiskCopyPath"] = archive;
            evidence["privateDiskCopySha256"] = actual.Sha256;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            evidence["privateDiskCopyError"] = ex.Message;
        }
    }

    private static JsonObject ReopenRecordedCapture(ISldWorks app, string path, string cleanupToken)
    {
        if (_recordedCleanup is not { } expected || expected.Token != cleanupToken ||
            !string.Equals(expected.Path, path, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("No matching recorded capture owns this cleanup.");
        _recordedCleanup = null;
        var active = app.ActiveDoc;
        try
        {
            if (app.GetDocumentCount() != 1 || active is not ModelDoc2 model)
                throw new InvalidOperationException("The recorded capture window is no longer the only document.");
            ActOnPrepared(app, path, model, () =>
            {
                var observedFile = FileFingerprint.Read(path);
                var observedSample = Read(model);
                if (observedFile != expected.File || !JsonNode.DeepEquals(observedSample, expected.Sample))
                {
                    var changes = expected.Sample.Select(field => field.Key).Union(observedSample.Select(field => field.Key))
                        .Where(key => expected.Sample.ContainsKey(key) != observedSample.ContainsKey(key) ||
                            !JsonNode.DeepEquals(expected.Sample[key], observedSample[key]));
                    var diagnostics = new
                    {
                        ChangedSampleFields = changes.ToArray(),
                        FileIdentityChanged = observedFile.Identity != expected.File.Identity,
                        FileLengthChanged = observedFile.Length != expected.File.Length,
                        FileSha256Changed = observedFile.Sha256 != expected.File.Sha256,
                        ExpectedFile = expected.File,
                        ObservedFile = observedFile,
                        ExpectedSample = expected.Sample,
                        ObservedSample = observedSample,
                    };
                    throw new InvalidOperationException("The recorded capture fixture changed before cleanup. " +
                        $"The open window was preserved. {JsonSerializer.Serialize(diagnostics)}");
                }
                if (expected.VerifiedCopy is { } backup)
                {
                    if (!File.Exists(backup.Path) || FileFingerprint.Read(backup.Path) != backup.Fingerprint)
                        throw new IOException("The verified private artifact is missing or changed. The source window was preserved.");
                }
                else if (expected.RequiresVerifiedCopy)
                {
                    throw new IOException("A verified private artifact is required. The source window was preserved.");
                }
                ClosePrepared(app, path, model);
                return true;
            });
        }
        finally { ComObjects.Release(active); }
        var reopened = ReadOpened(app, path, readOnly: true, close: true);
        if (expected.VerifyPrivateRebuild)
        {
            if (FileFingerprint.Read(path) != expected.File || app.GetDocumentCount() != 0)
                throw new IOException("The original disk fingerprint or disposable inventory changed after the read-only reopen.");
            reopened["diskFingerprintPreserved"] = true;
            if (reopened["depthMetres"]?.GetValue<double>() == 0.025 &&
                reopened["configuration"]?.GetValue<string>() == "Default" &&
                reopened["saveFlag"]?.GetValue<bool>() == false &&
                JsonNode.DeepEquals(reopened["updateStamp"], expected.Sample["updateStamp"]))
                _restorableCapture = expected.VerifiedCopy;
        }
        return reopened;
    }

    private static JsonObject RestoreRebuiltCapture(ISldWorks app, CancellationToken cancel)
    {
        if (_restorableCapture is not { } captured || FileFingerprint.Read(captured.Path) != captured.Fingerprint)
            throw new IOException("A successful capture, private rebuild and cleanup are required before the restore control.");
        var result = LivePartRestoreProbe.Run(app, captured.Path, cancel);
        result["rebuiltBaselinePath"] = captured.Path;
        result["rebuiltBaselineSha256"] = captured.Fingerprint.Sha256;
        if (FileFingerprint.Read(captured.Path) != captured.Fingerprint)
            throw new IOException("The verified capture changed during the restore control.");
        return result;
    }

    internal static string PreparedPath(ISldWorks app, string fixture)
    {
        var path = Path.Combine(_folder ?? throw new InvalidOperationException("Prepare the disposable fixtures first."), fixture);
        RequirePreparedPath(app, path);
        return path;
    }
#endif

    internal static void RequirePreparedPath(ISldWorks app, string path) =>
        Authority.RequirePath(FixtureGeneration.Read(app), path, FileObjectIdentity.Read);

    internal static T ActOnPrepared<T>(ISldWorks app, string path, ModelDoc2 model, Func<T> action) =>
        Authority.Act(FixtureGeneration.Read(app), path, model, action);

    private static ModelDoc2 OpenPrepared(ISldWorks app, string path, bool readOnly)
    {
        var existing = app.GetOpenDocumentByName(path);
        try
        {
            if (existing is not null)
                throw new InvalidOperationException("The prepared fixture must be closed before opening it.");
        }
        finally { ComObjects.Release(existing); }

        RequirePreparedPath(app, path);
        var model = Open(app, path, readOnly);
        try
        {
            Authority.RecordOpen(FixtureGeneration.Read(app), path, model);
            return model;
        }
        catch
        {
            ComObjects.Release(model);
            throw;
        }
    }

    private static void ClosePrepared(ISldWorks app, string path, ModelDoc2 model)
    {
        ActOnPrepared(app, path, model, () =>
        {
            app.QuitDoc(path);
            return true;
        });
        var remaining = app.GetOpenDocumentByName(path);
        try
        {
            if (remaining is ModelDoc2 open &&
                string.Equals(open.GetPathName(), path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"The prepared fixture '{path}' did not close.");
            Authority.ForgetOpen(path);
#if HOLD_OFF_PROBE
        if (string.Equals(_recordedCleanup?.Path, path, StringComparison.OrdinalIgnoreCase))
            _recordedCleanup = null;
#endif
        }
        finally { ComObjects.Release(remaining); }
    }

    private static JsonObject InspectPrepared(ISldWorks app, string path, bool open)
    {
        RequirePreparedPath(app, path);
        var inventory = ComObjects.AsArray(app.GetDocuments());
        try
        {
            foreach (var item in inventory)
            {
                if (item is not ModelDoc2 model)
                    throw new InvalidOperationException("The fixture inventory could not be read.");
                ActOnPrepared(app, model.GetPathName(), model, static () => true);
            }

            if (open)
            {
                var model = OpenPrepared(app, path, readOnly: false);
                try { return Read(model); }
                finally { ComObjects.Release(model); }
            }

            var existing = inventory.OfType<ModelDoc2>().SingleOrDefault(model =>
                string.Equals(model.GetPathName(), path, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
                throw new InvalidOperationException($"The prepared fixture '{path}' is not open.");
            var result = Read(existing);
            ClosePrepared(app, path, existing);
            return result;
        }
        finally
        {
            foreach (var item in inventory)
                ComObjects.Release(item);
        }
    }

    private static JsonObject Prepare(ISldWorks app, string fixtureRun, FixtureGeneration generation)
    {
        if (app.GetDocumentCount() != 0)
            throw new InvalidOperationException("The pinned SolidWorks instance must have no open documents before preparing fixtures.");
        _folder = null;
        _authority?.Dispose();
        _authority = null;
#if HOLD_OFF_PROBE
        _recordedCleanup = null;
        _restorableCapture = null;
#endif
        var fixtures = Path.Combine(SpikeRoot, "fixtures");
        var source = ResolveSpikePart(fixtures, fixtureRun);
        var folder = Path.Combine(fixtures, "phaseD-undo-" + Guid.NewGuid().ToString("N"));
        if (Directory.Exists(folder))
            throw new IOException("The disposable fixture folder already exists.");
        Directory.CreateDirectory(folder);
        var sourceBefore = DiskStat(source);
        var sourceIdentity = FileObjectIdentity.Read(source);
        var created = new Dictionary<string, FileObjectIdentity>(StringComparer.OrdinalIgnoreCase);
        var model = Open(app, source, readOnly: true);
        try
        {
            var baseline = Read(model);
            if (model.GetSaveFlag() || baseline["depthMetres"] is null)
                throw new InvalidOperationException("The source must be clean and have D1@Boss-Extrude1.");
            var extension = model.Extension;
            try
            {
                foreach (var label in new[] { "dimension", "rename" })
                {
                    var path = Path.Combine(folder, label + ".SLDPRT");
                    RequirePlainPath(folder, directory: true);
                    if (File.Exists(path))
                        throw new IOException($"Undo fixture unexpectedly exists: {path}.");
                    int errors = 0, warnings = 0;
                    var saved = extension.SaveAs3(path, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                        (int)(swSaveAsOptions_e.swSaveAsOptions_Copy | swSaveAsOptions_e.swSaveAsOptions_Silent),
                        null, null, ref errors, ref warnings);
                    if (!saved || errors != 0 || warnings != 0 || !File.Exists(path))
                        throw new IOException($"SaveAs Copy failed for {path} (errors {errors}, warnings {warnings}).");
                    created.Add(path, FileObjectIdentity.Read(path));
                }
            }
            finally
            {
                ComObjects.Release(extension);
            }
            if (!string.Equals(model.GetPathName(), source, StringComparison.OrdinalIgnoreCase) || model.GetSaveFlag())
                throw new InvalidOperationException("SaveAs Copy changed the open source identity or dirty state.");
            if (FixtureGeneration.Read(app) != generation || FileObjectIdentity.Read(source) != sourceIdentity)
                throw new InvalidOperationException("The original fixture changed while preparing copies.");
            CloseOriginal(app, model, source);
        }
        finally
        {
            ComObjects.Release(model);
        }
        if (DiskStat(source) != sourceBefore || FileObjectIdentity.Read(source) != sourceIdentity)
            throw new InvalidOperationException("The source file metadata changed while preparing the copies.");
        if (FixtureGeneration.Read(app) != generation || created.Count != 2 ||
            created.Any(file => FileObjectIdentity.Read(file.Key) != file.Value))
            throw new InvalidOperationException("The complete fixture identities could not be verified.");
        _authority = new PreparedFixtureAuthority(generation, created);
        _folder = folder;
        return new JsonObject
        {
            ["summary"] = "Prepared two disposable SaveAs copies",
            ["folder"] = folder,
            ["pid"] = generation.Pid,
            ["fixtureRun"] = fixtureRun,
            ["sourceLastWriteUtc"] = sourceBefore.LastWriteUtc,
            ["sourceBytes"] = sourceBefore.Bytes,
        };
    }

    private static string ResolveSpikePart(string fixtures, string fixtureRun)
    {
        if (!DateTime.TryParseExact(fixtureRun, "yyyyMMdd-HHmmss'-spike02'", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw new InvalidOperationException("Use a Spike 02 fixture run ID in yyyyMMdd-HHmmss-spike02 format.");

        RequirePlainPath(SpikeRoot, directory: true);
        var marker = Path.Combine(SpikeRoot, ".swagent-spikes-root");
        RequirePlainPath(marker, directory: false);
        if (!File.ReadAllText(marker).StartsWith("SW-Agent spikes root, claimed ", StringComparison.Ordinal))
            throw new InvalidOperationException("The SW-Agent spikes root marker is invalid.");

        RequirePlainPath(fixtures, directory: true);
        var run = Path.Combine(fixtures, fixtureRun);
        RequirePlainPath(run, directory: true);
        var manifest = Path.Combine(run, "fixtures.json");
        RequirePlainPath(manifest, directory: false);
        var source = Path.Combine(run, "part.SLDPRT");
        using var json = JsonDocument.Parse(File.ReadAllText(manifest));
        if (!string.Equals(json.RootElement.GetProperty("folder").GetString(), run, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(json.RootElement.GetProperty("part").GetString(), source, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The fixture manifest does not identify the expected part in the selected spike run.");
        RequirePlainPath(source, directory: false);
        return source;
    }

    private static void RequirePlainPath(string path, bool directory)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0 || ((attributes & FileAttributes.Directory) != 0) != directory)
            throw new IOException($"The spike fixture path has the wrong type or is a reparse point: {path}.");
    }

    private static JsonObject Reopen(ISldWorks app, string path)
    {
        ReadActive(app, path, close: true);
        return ReadOpened(app, path, readOnly: true, close: true);
    }

    private static JsonObject ReadOpened(ISldWorks app, string path, bool readOnly, bool close)
    {
        if (app.GetDocumentCount() != 0)
            throw new InvalidOperationException("The pinned SolidWorks instance already has a document open.");
        var model = OpenPrepared(app, path, readOnly);
        try
        {
            var sample = ActOnPrepared(app, path, model, () => Read(model));
            if (close)
                ClosePrepared(app, path, model);
            return sample;
        }
        finally { ComObjects.Release(model); }
    }

    private static ModelDoc2 Open(ISldWorks app, string path, bool readOnly)
    {
        var model = OpenNative(app, path, readOnly, out var errors, out var warnings);
        if (model is not null && errors == 0 && warnings == 0 &&
            string.Equals(model.GetPathName(), path, StringComparison.OrdinalIgnoreCase))
            return model;
        ComObjects.Release(model);
        throw new IOException($"OpenDoc6 failed for {path} (errors {errors}, warnings {warnings}).");
    }

    internal static ModelDoc2? OpenNative(ISldWorks app, string path, bool readOnly, out int errors, out int warnings)
    {
        var options = swOpenDocOptions_e.swOpenDocOptions_Silent;
        if (readOnly)
            options |= swOpenDocOptions_e.swOpenDocOptions_ReadOnly;
        errors = 0;
        warnings = 0;
        return app.OpenDoc6(path, (int)swDocumentTypes_e.swDocPART, (int)options, "", ref errors, ref warnings);
    }

    private static JsonObject ReadActive(ISldWorks app, string path, bool close)
    {
        var active = app.ActiveDoc;
        try
        {
            if (active is not ModelDoc2 model || !string.Equals(model.GetPathName(), path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Make the disposable part {path} active before sampling.");
            var sample = ActOnPrepared(app, path, model, () => Read(model));
            if (close)
                ClosePrepared(app, path, model);
            return sample;
        }
        finally
        {
            ComObjects.Release(active);
        }
    }

    private static void CloseOriginal(ISldWorks app, ModelDoc2 model, string path)
    {
        if (app.GetDocumentCount() != 1 || !string.Equals(model.GetPathName(), path, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Expected {path} as the only open document before closing.");
        var current = app.GetOpenDocumentByName(path);
        try
        {
            if (current is not ModelDoc2 active || !SameDocument(model, active))
                throw new InvalidOperationException("The original fixture model changed before closing.");
            app.QuitDoc(path);
        }
        finally { ComObjects.Release(current); }
        if (app.GetDocumentCount() != 0)
            throw new InvalidOperationException($"The SolidWorks document did not close cleanly: {path}.");
    }

    internal static bool SameDocument(ModelDoc2 expected, ModelDoc2 actual)
    {
        var left = Marshal.GetIUnknownForObject(expected);
        try
        {
            var right = Marshal.GetIUnknownForObject(actual);
            try { return left == right; }
            finally { Marshal.Release(right); }
        }
        finally { Marshal.Release(left); }
    }

    private static (DateTime LastWriteUtc, long Bytes) DiskStat(string path)
    {
        var file = new FileInfo(path);
        return (file.LastWriteTimeUtc, file.Length);
    }

    private static JsonObject Read(ModelDoc2 model)
    {
        var path = model.GetPathName();
        var part = (PartDoc)model;
        var feature = part.FeatureByName(OriginalFeature) as Feature ?? part.FeatureByName(RenamedFeature) as Feature;
        var file = DiskStat(path);
        try
        {
            string? name = feature?.Name;
            var dimension = name is null ? null : model.Parameter("D1@" + name);
            try
            {
                double? depth = (dimension as Dimension)?.GetSystemValue3((int)swInConfigurationOpts_e.swThisConfiguration, null)
                    is double[] { Length: > 0 } values ? values[0] : null;
                return new JsonObject
                {
                    ["summary"] = "Sampled the undo fixture",
                    ["path"] = path,
                    ["featureName"] = name,
                    ["configuration"] = KitReader.ActiveConfigurationOf(model, DocType.Part),
                    ["depthMetres"] = depth,
                    ["updateStamp"] = model.GetUpdateStamp(),
                    ["saveFlag"] = model.GetSaveFlag(),
                    ["lastWriteUtc"] = file.LastWriteUtc,
                    ["fileBytes"] = file.Bytes,
                };
            }
            finally { ComObjects.Release(dimension); }
        }
        finally { ComObjects.Release(feature); }
    }
}
#endif
