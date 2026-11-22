using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Journal;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal sealed partial class LoadedChildWrite
{
    internal static JsonObject Run(LivePartWriteRequest request, AttachedInstance instance, DataRoot data, CallerContext caller,
        HiddenDoc<ModelDoc2> hidden, WorkerJournal journal, Action<ChangeBoundary> acknowledge,
        Action<IKitRuntime, ScriptParams> execute, Action<JobFinding> report, Action<string> checkpoint,
        Func<bool> holding, CancellationToken cancel)
    {
        var plan = request.Plan;
        var scope = plan.Scope;
        var edit = scope.Edit;
        var path = edit.Target;
        var guard = plan.LoadedParent!;
        var app = (ISldWorks)instance.App;
        using var pending = Take(plan);
        using var recovery = scope.LoadedReleaseHash is null ? null : LoadedChildReleaseRecovery.Open(data, scope);
        var assembly = new LiveAssemblyWriteScope(guard.Path, path, guard.SiblingPath, instance);
        return assembly.WithOwnedAssembly((parent, child, sibling) =>
        {
            using var root = ClosedStepAct.NewBackupDirectory(data, request.ChangeId);
            var savedCopy = Path.Combine(root.Path, LivePartBackup.DiskLeaf);
            var liveCopy = Path.Combine(root.Path, LivePartBackup.LiveLeaf);
            var parentCopy = Path.Combine(root.Path, "parent-saved" + Path.GetExtension(guard.Path));
            var parentLiveCopy = Path.Combine(root.Path, "parent-live" + Path.GetExtension(guard.Path));
            var siblingCopy = Path.Combine(root.Path, "sibling-saved" + Path.GetExtension(guard.SiblingPath));
            var siblingLiveCopy = Path.Combine(root.Path, "sibling-live" + Path.GetExtension(guard.SiblingPath));
            LoadedAssemblyNativeBackup? liveParent = null;
            var recoveringReleasedChild = recovery is not null;
            LoadedAssemblyPrivateRestoreProof.ProofReceipt? currentClosure = null, prospectiveClosure = null, savedParentClosure = null;
            var expectedStamp = guard.Stamp;
            var expectedDirty = !guard.SaveFlagClear;
            int? solvedStamp = null;
            using var parentFolder = PinParent(guard.Path);
            using var targetFolder = PinParent(path);
            using var siblingFolder = PinParent(guard.SiblingPath);
            using var parentPin = parentFolder.PinForInPlaceEdit(Path.GetFileName(guard.Path), ClosedStepAct.Identity(guard.Disk.Identity));
            using var targetPin = targetFolder.PinForInPlaceEdit(Path.GetFileName(path), ClosedStepAct.Identity(plan.Disk.Identity));
            using var siblingPin = siblingFolder.PinForInPlaceEdit(Path.GetFileName(guard.SiblingPath), ClosedStepAct.Identity(guard.SiblingDisk.Identity));
            var paths = new[] { path, guard.Path, guard.SiblingPath };
            using var beforeAct = FileWriteObservation.Arm(paths, cancel);
            beforeAct.CaptureBaseline(cancel);
            RequireCurrent(true);
            pending.RequireChild(child, cancel);
            RequireRecoverySource();
            var saved = CopySaved(path, savedCopy, plan.Disk);
            var savedParent = CopySaved(guard.Path, parentCopy, guard.Disk);
            var savedSibling = CopySaved(guard.SiblingPath, siblingCopy, guard.SiblingDisk);
            LiveStepSource.SaveNativeCopy(sibling, siblingLiveCopy);
            var siblingLive = LivePartWritePreflight.ReadFile(siblingLiveCopy);
            using var parentArchive = root.OpenForBackup(Path.GetFileName(parentCopy));
            using var siblingArchive = root.OpenForBackup(Path.GetFileName(siblingCopy));
            using var siblingLiveArchive = root.OpenForBackup(Path.GetFileName(siblingLiveCopy));
            using (var independentSibling = Inspect(siblingCopy, savedSibling))
            using (var independentSiblingLive = Inspect(siblingLiveCopy, siblingLive))
            {
                using var liveSibling = Capture(sibling, cancel);
                if (independentSibling.Dirty || independentSiblingLive.Dirty ||
                    !independentSibling.SameModel(liveSibling, (PartDoc)sibling) ||
                    !independentSiblingLive.SameModel(liveSibling, (PartDoc)sibling))
                    throw new IOException("The untouched loaded sibling does not match its independent live and saved native copies.");
            }
            if (plan.Dirty)
                LivePartReleaseWitness.SavePrivateCopy(child, liveCopy);
            else
                LiveStepSource.SaveNativeCopy(child, liveCopy);
            var live = LivePartWritePreflight.ReadFile(liveCopy);
            using var liveState = Inspect(liveCopy, live);
            if (liveState.Dirty || !liveState.SameModel(pending.ChildBaseline, (PartDoc)child))
                throw new IOException("The independent native archive did not reproduce the loaded child's approved live solid.");
            using var clean = Inspect(savedCopy, saved);
            if (clean.Dirty || !plan.Dirty && !clean.SameModel(pending.ChildBaseline, (PartDoc)child))
                throw new IOException("The saved child and the clean live baseline have not been established independently.");
            if (plan.Dirty)
            {
                using var replay = Inspect(savedCopy, saved, plan.LiveMetres);
                if (!replay.SameNativeContent(liveState) || !replay.SameModel(liveState, (PartDoc)child))
                    throw new IOException("The currently dirty child cannot be reconstructed from its independent saved and live pair.");
            }
            if (plan.Dirty || recovery is not null)
            {
                var rawWarnings = recovery is null ? 0 :
                    (int)SolidWorks.Interop.swconst.swFileSaveWarning_e.swFileSaveWarning_NeedsRebuild;
                LiveStepSource.SaveNativeCopy(parent, parentLiveCopy, rawWarnings);
                liveParent = new(parentLiveCopy, LivePartWritePreflight.ReadFile(parentLiveCopy));
                currentClosure = LoadedAssemblyPrivateRestoreProof.VerifyPrivateRestore(instance, parent, root, guard, path,
                    parentLiveCopy, liveCopy, siblingLiveCopy, plan.LiveMetres, pending.ChildBaseline,
                    rehearseSolve: false, journal, report, checkpoint, cancel,
                    splitFollowerDepth: recovery?.Proof.PreviousMetres);
            }
            else
                liveParent = LoadedAssemblyNativeBackup.Capture(app, parent, parentLiveCopy, assembly, guard.ContentSha256,
                    path, guard.SiblingPath, plan.LiveMetres, guard.SiblingMetres, hidden, root, cancel);
            using var parentLiveArchive = root.OpenForBackup(Path.GetFileName(parentLiveCopy));
            if (guard.SaveFlagClear)
            {
                try
                {
                    savedParentClosure = LoadedAssemblyPrivateRestoreProof.VerifyPrivateRestore(instance, parent, root, guard, path,
                        parentCopy, savedCopy, siblingCopy, plan.LiveMetres, pending.ChildBaseline,
                        rehearseSolve: false, journal, report, checkpoint, cancel);
                }
                catch (IOException error)
                {
                    throw new IOException($"The clean referencing parent '{guard.Path}' differs from its independently reopened saved closure. {error.Message}", error);
                }
            }
            var archive = scope.PriorChangeId is null ? null : LivePartBackup.Read(data, scope);
            using var priorDir = archive is null ? null : ClosedFileSetRecovery.OpenGroup(data, scope.PriorChangeId!);
            using var retainedPin = priorDir?.OpenForBackup(LivePartBackup.LiveLeaf);
            var desiredMetres = archive?.Metres ?? edit.Metres;
            var desiredDirty = archive?.RestoreDirty ?? true;
            if (archive is not null && (archive.Live != plan.RestoreLive || archive.RestoreDisk != plan.RestoreDisk ||
                !SameBytes(archive.RestoreDisk, saved) || archive.Metres != plan.RestoreMetres || desiredDirty != plan.RestoreDirty))
                throw new IOException("The retained loaded child archive differs from its approved live and saved pair.");
            var futureChild = desiredDirty ? Path.Combine(root.Path, "prospective-child" + Path.GetExtension(path)) : null;
            using var expected = Inspect(savedCopy, saved, desiredDirty ? desiredMetres : null, retainAs: futureChild);
            if (!LivePartDimension.SameValue(expected.Metres, desiredMetres) ||
                !clean.SameContent(expected, disregardDrivingDimension: true) || !clean.SameStructure(expected))
                throw new IOException("The independent rehearsal did not limit the change to the approved driving dimension.");
            if (archive is not null)
            {
                using var priorLive = Inspect(Path.Combine(priorDir!.Path, LivePartBackup.LiveLeaf), archive.Live, verifyAgainst: expected);
                if (!LivePartDimension.SameValue(expected.Metres, desiredMetres) || priorLive.Dirty)
                    throw new IOException("The prior live state cannot be reconstructed from the unchanged saved file.");
            }
            prospectiveClosure = LoadedAssemblyPrivateRestoreProof.VerifyPrivateRestore(instance, parent, root, guard, path,
                parentLiveCopy, futureChild ?? savedCopy, siblingLiveCopy, desiredMetres, expected,
                rehearseSolve: true, journal, report, checkpoint, cancel);
            var predictedDelta = prospectiveClosure.SolveStampDelta ??
                throw new IOException("The independent prospective parent did not establish a solve stamp delta.");
            var predictedStamp = checked(guard.Stamp + predictedDelta);
            var manifest = new LivePartBackup(request.ChangeId, request.PlanHash, path, edit.Dimension,
                StepOutputInventory.Wire(root.Identity), saved, live, plan.LiveMetres, plan.Dirty, Pair: true,
                File.GetLastWriteTimeUtc(path), expected.NativeContentSha256(), desiredDirty, plan.Disk.Sha256);
            var digest = manifest.Commit(root);
            using var savedPin = root.OpenForBackup(LivePartBackup.DiskLeaf);
            using var livePin = root.OpenForBackup(LivePartBackup.LiveLeaf);
            RequireArchivePins();
            RequireCurrent(true);
            pending.RequireChild(child, cancel);
            RequireRecoverySource();
            AtomicFile.Write(Path.Combine(root.Path, LoadedChildReleaseRecovery.IntentLeaf), JsonSerializer.SerializeToUtf8Bytes(new
            {
                request.ChangeId,
                request.PlanHash,
                CurrentPrivateClosure = currentClosure,
                ProspectivePrivateClosure = prospectiveClosure,
                SavedParentClosure = savedParentClosure,
                ParentSaveFlagBefore = !guard.SaveFlagClear,
                ParentStampBefore = guard.Stamp,
                PredictedParentStamp = predictedStamp,
                Target = new { Path = path, SavedCopy = savedCopy, SavedFile = saved, LiveCopy = liveCopy, LiveFile = live },
                Parent = new { Path = guard.Path, SavedCopy = parentCopy, SavedFile = savedParent, LiveCopy = parentLiveCopy, LiveFile = liveParent.File },
                Sibling = new { Path = guard.SiblingPath, SavedCopy = siblingCopy, SavedFile = savedSibling, LiveCopy = siblingLiveCopy, LiveFile = siblingLive },
            }), flushToDisk: true);
            if (beforeAct.Verify(cancel).Count != 0)
                throw new IOException("A protected file changed during loaded-child backup.");
            beforeAct.Dispose();
            acknowledge(ChangeBoundary.Acting);
            var stage = "act-entry";
            try
            {
                RequireArchivePins();
                RequireCurrent(true);
                pending.RequireChild(child, cancel);
                RequireRecoverySource();
                if (desiredDirty)
                {
                    if (recovery is not null)
                    {
                        stage = "reacquiring the exact released child for fresh recovery";
                        using var retainedFiles = FileWriteObservation.Arm([guard.Path, guard.SiblingPath], cancel);
                        retainedFiles.CaptureBaseline(cancel);
                        LoadedAssemblyFileExchange.Reload(child, path);
                        recoveringReleasedChild = false;
                        RequireCurrent(false);
                        using var reopened = Capture(child, cancel);
                        if (reopened.Dirty || !clean.SameModel(reopened, (PartDoc)child) ||
                            retainedFiles.Verify(cancel).Count != 0)
                            throw new IOException("The released model did not reacquire the exact saved state before fresh replay.");
                    }
                    stage = "replaying the approved loaded dimension";
                    using var noSave = FileWriteObservation.Arm(paths, cancel);
                    noSave.CaptureBaseline(cancel);
                    Apply(desiredMetres, archive is null);
                    checkpoint("child-batch");
                    Solve();
                    if (noSave.Verify(cancel).Count != 0)
                        throw new IOException("A protected file changed during the loaded edit and solve.");
                }
                else
                {
                    stage = "releasing and reopening the exact loaded child";
                    using var untouched = FileWriteObservation.Arm([guard.Path, guard.SiblingPath], cancel);
                    untouched.CaptureBaseline(cancel);
                    LivePartReleaseWitness.Release(scope.PriorChangeId);
                    var extension = child.Extension;
                    try
                    {
                        RequireCurrent(true);
                        using var current = Capture(child, cancel);
                        if (!pending.ChildBaseline.SameLiveState(current, (PartDoc)child) ||
                            extension.ReloadOrReplace(true, path, true, true) != 0)
                            throw new IOException("The exact backed-up dirty child did not release against the saved file.");
                    }
                    finally { ComObjects.Release(extension); }
                    RequireCurrent(false, released: true);
                    try { LoadedChildReleaseRecovery.Seal(request, root, digest, parent, child, clean, cancel); }
                    catch (IOException unrecognized)
                    {
                        report(new("loadedChildReleaseCheckpointUnavailable", path, unrecognized.Message));
                    }
                    checkpoint("child-release");
                    LoadedAssemblyFileExchange.Reload(child, path);
                    RequireCurrent(false);
                    stage = "solving the retained parent";
                    using var noSave = FileWriteObservation.Arm(paths, cancel);
                    noSave.CaptureBaseline(cancel);
                    Solve();
                    if (noSave.Verify(cancel).Count != 0)
                        throw new IOException("A protected file changed during the loaded restore solve.");
                    if (untouched.Verify(cancel).Count != 0)
                        throw new IOException("The protected parent or sibling file was touched while the child reloaded.");
                }
                stage = "verifying the loaded child and retained parent";
                acknowledge(ChangeBoundary.Verifying);
                using var actual = Capture(child, cancel);
                RequireCurrent(false);
                if (actual.Dirty != desiredDirty || !expected.SameModel(actual, (PartDoc)child))
                    throw new ParentBoundaryConflict("The loaded child does not match the independently rehearsed solid and save flag.");
                var mate = ReadMate(parent, path, actual.Metres, guard.SiblingPath, guard.SiblingMetres);
                if (mate != guard.MateSha256)
                    throw new ParentBoundaryConflict($"The protected parent '{guard.Path}' has a different mate binding after solve.");
                manifest.RequireReceipt(root, digest);
                RequireArchivePins();
                recovery?.RequireSealedArchives();
                manifest = manifest with { ExpectedLoadedParent = guard with { Stamp = expectedStamp, SaveFlagClear = false } };
                digest = manifest.Commit(root);
                if (desiredDirty && recovery is null)
                    LivePartReleaseWitness.ObserveLoaded(app, path, edit.Dimension, request.ChangeId,
                        actual.NativeContentSha256(), plan.Disk, cancel);
                return Receipt("verified", automaticUndo: recovery is null, null);
            }
            catch (Exception error) when (error is IOException or COMException or InvalidComObjectException or
                InvalidOperationException or System.Reflection.TargetInvocationException or OperationCanceledException)
            {
                report(new("loadedChildVerificationIncomplete", path, error.Message));
                var receipt = Receipt("partial", automaticUndo: false, error.Message);
                receipt["failedDuring"] = stage;
                receipt["parentBoundaryConflict"] = error is ParentBoundaryConflict;
                try
                {
                    var file = LivePartWritePreflight.ReadFile(path);
                    receipt["observedDiskSha256"] = file.Sha256;
                    receipt["observedOriginalDiskIdentity"] = file.Identity == plan.Disk.Identity;
                    receipt["observedParentDiskSha256"] = LivePartWritePreflight.ReadFile(guard.Path).Sha256;
                    receipt["observedSiblingDiskSha256"] = LivePartWritePreflight.ReadFile(guard.SiblingPath).Sha256;
                    receipt["observedParentSaveFlag"] = parent.GetSaveFlag();
                    receipt["observedParentStamp"] = parent.GetUpdateStamp();
                    var released = child.IsOpenedReadOnly();
                    pending.RequireCurrent(app, parent, child, sibling, false, released, CancellationToken.None, parent.GetSaveFlag());
                    using var observed = Capture(child, CancellationToken.None);
                    receipt["observedLiveMetres"] = observed.Metres;
                    receipt["observedSaveFlag"] = observed.Dirty;
                    receipt["observedReadOnly"] = released;
                }
                catch (Exception unavailable) when (unavailable is IOException or COMException or InvalidComObjectException or
                    InvalidOperationException or System.Reflection.TargetInvocationException)
                {
                    receipt["observationProblem"] = unavailable.Message;
                }
                return receipt;
            }

            JsonObject Receipt(string stage, bool automaticUndo, string? reason) => new()
            {
                ["summary"] = reason is null ? "Verified the loaded child and solved mate with all saved files preserved." :
                    "The loaded-child change could not be verified. Its independent archives remain available.",
                ["stage"] = stage,
                ["changeId"] = request.ChangeId,
                ["planHash"] = request.PlanHash,
                ["target"] = path,
                ["parent"] = guard.Path,
                ["sibling"] = guard.SiblingPath,
                ["dimension"] = edit.Dimension,
                ["beforeMetres"] = plan.LiveMetres,
                ["afterMetres"] = reason is null ? desiredMetres : null,
                ["saveFlag"] = reason is null ? desiredDirty : null,
                ["parentSaveFlag"] = reason is null ? true : null,
                ["parentSaveFlagBefore"] = !guard.SaveFlagClear,
                ["parentStampBefore"] = guard.Stamp,
                ["parentStampAfter"] = reason is null ? solvedStamp : null,
                ["parentSolveStampDelta"] = predictedDelta,
                ["parentSolveProof"] = prospectiveClosure.Path,
                ["dirtiedReferencing"] = reason is null && guard.SaveFlagClear ? new JsonArray(JsonValue.Create(guard.Path)) : null,
                ["resultingDiskSha256"] = reason is null ? plan.Disk.Sha256 : null,
                ["parentDiskSha256"] = reason is null ? guard.Disk.Sha256 : null,
                ["siblingDiskSha256"] = reason is null ? guard.SiblingDisk.Sha256 : null,
                ["diskObservation"] = reason is not null ? null : desiredDirty
                    ? "Continuous observations of child, sibling and parent saved files through edit and solve."
                    : "Continuous parent and sibling file observations across reload and solve. Exact child fingerprint across reload with continuous observation through solve.",
                ["backupDir"] = root.Path,
                ["diskBackup"] = savedCopy,
                ["liveBackup"] = liveCopy,
                ["parentSavedBackup"] = parentCopy,
                ["parentLiveBackup"] = parentLiveCopy,
                ["siblingSavedBackup"] = siblingCopy,
                ["siblingLiveBackup"] = siblingLiveCopy,
                ["manifestSha256"] = digest,
                ["recoveredReleasedChild"] = recovery is not null && reason is null,
                ["stoppedClosureProof"] = recovery is null ? null : currentClosure?.Path,
                ["stoppedParentCopyWarning"] = recovery is null ? null :
                    (int)SolidWorks.Interop.swconst.swFileSaveWarning_e.swFileSaveWarning_NeedsRebuild,
                ["solvedClosureProof"] = recovery is null ? null : prospectiveClosure?.Path,
                ["automaticUndo"] = automaticUndo,
                ["problem"] = reason,
            };

            LivePartState Inspect(string source, WriteFileState state, double? replayMetres = null,
                LivePartState? verifyAgainst = null, string? retainAs = null)
            {
                if (LivePartWritePreflight.ReadFile(source) != state)
                    throw new IOException("A native archive changed before independent inspection.");
                var privateFile = Path.Combine(root.Path, $"inspection-{Guid.NewGuid():N}{Path.GetExtension(path)}");
                ClosedPartSnapshot.Copy(source, privateFile);
                if (!SameBytes(LivePartWritePreflight.ReadFile(privateFile), state) || LivePartWritePreflight.ReadFile(source) != state)
                    throw new IOException("A native inspection copy did not match its approved archive.");
                return hidden.With(privateFile, model =>
                {
                    if (replayMetres is { } value)
                    {
                        LivePartDimension.Set(model, edit.Dimension, value);
                        LivePartDimension.Rebuild(model);
                        if (retainAs is not null)
                            LiveStepSource.SaveNativeCopy(model, retainAs);
                    }
                    var measured = Capture(model, cancel);
                    if (verifyAgainst is null || verifyAgainst.SameModel(measured, (PartDoc)model))
                        return measured;
                    measured.Dispose();
                    throw new IOException("The independently reopened archive has a different native solid or content.");
                }, cancel, allowedOpenWarnings: 0);
            }

            void RequireArchivePins()
            {
                if (currentClosure is not null && LivePartWritePreflight.ReadFile(currentClosure.Path) != currentClosure.File ||
                    LivePartWritePreflight.ReadFile(prospectiveClosure.Path) != prospectiveClosure.File ||
                    savedParentClosure is not null && LivePartWritePreflight.ReadFile(savedParentClosure.Path) != savedParentClosure.File)
                    throw new IOException("An independently verified private assembly proof record changed.");
                if (!Matches(savedPin.State, saved) || !Matches(livePin.State, live) ||
                    !Matches(parentArchive.State, savedParent) || !Matches(siblingArchive.State, savedSibling) ||
                    liveParent is null || !Matches(parentLiveArchive.State, liveParent.File) ||
                    !Matches(siblingLiveArchive.State, siblingLive) ||
                    archive is not null && !Matches(retainedPin!.State, archive.Live))
                    throw new IOException("An exact recovery archive changed after its independent verification.");
            }

            void RequireCurrent(bool originalStamp, bool? released = null)
            {
                cancel.ThrowIfCancellationRequested();
                parentFolder.RequireCurrent();
                targetFolder.RequireCurrent();
                siblingFolder.RequireCurrent();
                if (!holding())
                    throw new IOException("The input hold ended before the complete loaded-child boundary.");
                pending.RequireCurrent(app, parent, child, sibling, originalStamp, released ?? recoveringReleasedChild, cancel,
                    parentDirty: expectedDirty, parentStamp: expectedStamp);
            }

            void RequireRecoverySource()
            {
                if (recovery is not null && recoveringReleasedChild)
                {
                    using var state = Capture(child, cancel);
                    recovery.RequireOriginal(parent, child, state, cancel);
                }
            }

            void Solve()
            {
                RequireCurrent(false);
                if (parent.GetSaveFlag() != expectedDirty || parent.GetUpdateStamp() != expectedStamp)
                    throw new ParentBoundaryConflict($"The protected parent '{guard.Path}' changed immediately before its solve.");
                if (!parent.EditRebuild3() || !parent.ForceRebuild3(true))
                    throw new ParentBoundaryConflict($"The protected parent '{guard.Path}' did not solve its existing mate.");
                var observedStamp = parent.GetUpdateStamp();
                if (observedStamp != predictedStamp)
                    throw new ParentBoundaryConflict($"The protected parent '{guard.Path}' solved at update stamp {observedStamp}, expected {predictedStamp}.");
                if (!parent.GetSaveFlag())
                    throw new ParentBoundaryConflict($"The protected parent '{guard.Path}' did not retain the expected dirty state after its solve.");
                expectedStamp = predictedStamp;
                expectedDirty = true;
                RequireCurrent(false);
                RequireParentRebuilt(parent, guard.Path);
                RequireCurrent(false);
                solvedStamp = expectedStamp;
            }

            void Apply(double value, bool scripted)
            {
                var runtime = new LivePartKitRuntime(app, child, edit with { Metres = value }, caller, journal,
                    () => pending.RequireChild(child, cancel), () => RequireCurrent(false), report, cancel);
                if (scripted)
                    execute(runtime, new ScriptParams(new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["targets"] = Array.AsReadOnly(new[] { path }),
                        ["dimension"] = edit.Dimension,
                        ["metres"] = value,
                    }));
                else
                    runtime.EditOpenPart(SwPath.From(path, caller), editor =>
                    {
                        using var batch = runtime.BeginBatch(editor);
                        runtime.SetDrivingDimension(editor, edit.Dimension, value);
                    });
                runtime.RequireComplete();
            }
        }, cancel, allowReleased: recovery is not null);
    }

    private static OutputDirectory PinParent(string path)
    {
        var parent = Path.GetDirectoryName(path)!;
        return OutputDirectory.Pin(parent, FileObjectIdentity.ReadDirectory(parent));
    }

    private static bool SameBytes(WriteFileState left, WriteFileState right) =>
        left.Length == right.Length && left.Sha256 == right.Sha256;

    private static bool Matches(OutputFileState actual, WriteFileState expected) =>
        StepOutputInventory.Wire(actual.Identity) == expected.Identity &&
        actual.Length == expected.Length && actual.Sha256 == expected.Sha256;

    private static WriteFileState CopySaved(string source, string destination, WriteFileState expected)
    {
        ClosedPartSnapshot.Copy(source, destination);
        var actual = LivePartWritePreflight.ReadFile(destination);
        if (actual.Identity == expected.Identity || !SameBytes(actual, expected))
            throw new IOException($"The independent disk archive did not preserve the approved saved bytes for '{source}'.");
        return actual;
    }
}
