using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Journal;
using SwAgent.Host.Verification;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal static class LivePartWriteAct
{
    internal static JsonObject Run(LivePartWriteRequest request, AttachedInstance instance, DataRoot data, CallerContext caller,
        HiddenDoc<ModelDoc2> hidden, HiddenDoc<ModelDoc2> writableHidden, WorkerJournal journal, Action<ChangeBoundary> acknowledge,
        Action<IKitRuntime, ScriptParams> execute, Action<JobFinding> report, Action<string> restoreFailed,
        Func<bool> isHolding, CancellationToken cancel)
    {
        var plan = request.Plan;
        var scope = plan.Scope;
        var edit = scope.Edit;
        var path = edit.Target;
        var app = (ISldWorks)instance.App;
        var restoring = scope.PriorChangeId is not null;
        var saving = !restoring && edit.SaveToCurrentPath;
        var upgrade = scope.OpenUpgrade is not null;
        var diskVersion = plan.DiskVersion;
        var expectedSavedVersion = restoring ? plan.RestoreSavedVersion : diskVersion?.Latest;
        var resultingDisk = plan.RestoreDisk ?? plan.Disk;
        string? verifiedSaveCopy = null;
        using var baseline = LivePartWritePreflight.Take(plan);
        LivePartWritePreflight.RequireOwnership(scope, instance, cancel);
        using var directory = ClosedStepAct.NewBackupDirectory(data, request.ChangeId);
        using var snapshot = ClosedPartSnapshot.Capture(path, ClosedStepAct.Identity(plan.Disk.Identity), directory.Path, cancel);
        if (LivePartWritePreflight.ReadFile(path) != plan.Disk ||
            snapshot.Baseline.Length != plan.Disk.Length || snapshot.Baseline.Sha256 != plan.Disk.Sha256 ||
            snapshot.BackupState.Length != plan.Disk.Length || snapshot.BackupState.Sha256 != plan.Disk.Sha256)
            throw new IOException("The saved part changed after approval.");
        if (diskVersion is { } oldVersion && WritePreflight.ReadVersion(app, snapshot.Backup, cancel) != oldVersion)
            throw new IOException("The exact archived native file does not have the approved saved version.");
        var currentLivePath = Path.Combine(directory.Path, LivePartBackup.LiveLeaf);
        using var rebuilt = baseline.Baseline.RequiresPrivateRebuild
            ? LivePartRebuildBackup.Capture(baseline, app, path, edit.Dimension, currentLivePath, directory, hidden, writableHidden, cancel)
            : null;
        var liveState = rebuilt is null
            ? CaptureBackup(baseline, app, path, edit.Dimension, currentLivePath, directory, hidden, cancel)
            : rebuilt.Archive;
        var diskState = new WriteFileState(StepOutputInventory.Wire(snapshot.BackupState.Identity),
            snapshot.BackupState.Length, snapshot.BackupState.Sha256);
        if (rebuilt is not null)
            ProveRebuiltBaseline(rebuilt.State);
        using var stableResult = LivePartWritePreflight.StableRelease || upgrade
            ? RehearseStableResult(rebuilt?.State)
            : null;
        var expectedResult = stableResult?.NativeContentSha256();
        var current = new LivePartBackup(request.ChangeId, request.PlanHash, path, edit.Dimension,
            StepOutputInventory.Wire(directory.Identity), diskState, liveState, plan.LiveMetres, plan.Dirty,
            restoring || saving || LivePartWritePreflight.StableRelease && rebuilt is null, snapshot.ModifiedUtc,
            expectedResult, expectedResult is null ? null : restoring ? plan.RestoreDirty : !saving,
            expectedResult is null || saving ? null : resultingDisk.Sha256, DiskSavedVersion: diskVersion?.Saved);
        var manifestDigest = current.Commit(directory);
        if (restoring)
            Restore();
        else if (saving)
            Save();
        else
            Edit();
        current.RequireReceipt(directory, manifestDigest);
        if (stableResult is not null && saving)
        {
            current = current with { ExpectedResultDiskSha256 = resultingDisk.Sha256 };
            manifestDigest = current.Commit(directory);
        }
        var undoAvailable = true;
        if (expectedResult is not null && current.ExpectedResultDirty == true)
        {
            try { LivePartReleaseWitness.Observe(app, path, edit.Dimension, request.ChangeId, expectedResult, resultingDisk, cancel); }
            catch (Exception error) when (IsOperationFailure(error) && error is not OperationCanceledException ||
                error is System.Reflection.TargetInvocationException or InvalidComObjectException)
            {
                undoAvailable = false;
                report(new("restoreObservationUnavailable", path,
                    $"Automatic restore of the dirty window is unavailable. The verified disk and live archives remain available. {error.Message}"));
            }
        }
        baseline.ReportBystanderChanges(report, cancel);
        var receipt = new JsonObject
        {
            ["summary"] = restoring ? "Restored and verified the standalone part's live and disk state." : saving
                ? "Saved the standalone live part to the approved path and verified the independently reopened geometry."
                : "Edited the standalone part in memory and verified its saved file was preserved.",
            ["stage"] = "verified",
            ["changeId"] = request.ChangeId,
            ["planHash"] = request.PlanHash,
            ["target"] = path,
            ["dimension"] = edit.Dimension,
            ["beforeMetres"] = plan.LiveMetres,
            ["afterMetres"] = restoring ? plan.RestoreMetres : edit.Metres,
            ["configuration"] = "Default",
            ["saveFlag"] = restoring ? plan.RestoreDirty : !saving,
            ["resultingDiskSha256"] = resultingDisk.Sha256,
            ["diskObservation"] = restoring ? "Exact identity, SHA-256 and modification time across writable open. Continuous observation after open." :
                saving ? "Selected file pinned against replacement across Save3. Continuous observation before Save3 and again through independent verification after Save3." :
                    "Continuous observation through edit and final comparison.",
            ["backupDir"] = directory.Path,
            ["diskBackup"] = snapshot.Backup,
            ["liveBackup"] = currentLivePath,
            ["manifest"] = Path.Combine(directory.Path, LivePartBackup.ManifestLeaf),
            ["manifestSha256"] = manifestDigest,
            ["liveBackupRebuiltPrivately"] = rebuilt is not null,
            ["automaticUndo"] = undoAvailable,
        };
        if (upgrade)
        {
            receipt["summary"] = restoring ? "Restored the approved native version and verified the reopened part." :
                "Upgraded the native file version in place and independently verified the saved part.";
            receipt.Remove("dimension");
            receipt.Remove("beforeMetres");
            receipt.Remove("afterMetres");
            receipt["openTarget"] = true;
            receipt["beforeSavedVersion"] = diskVersion?.Saved;
            receipt["savedVersion"] = expectedSavedVersion;
            receipt["writerVersion"] = diskVersion?.Latest;
            receipt["packageVersion"] = scope.OpenUpgrade!.PackageVersion;
            receipt["packageManifestSha256"] = scope.OpenUpgrade.ManifestSha256;
            receipt["packageScriptSha256"] = scope.OpenUpgrade.ScriptSha256;
        }
        if (verifiedSaveCopy is not null)
        {
            receipt["savedVerificationCopy"] = verifiedSaveCopy;
            receipt["savedFileIdentity"] = System.Text.Json.JsonSerializer.SerializeToNode(resultingDisk.Identity,
                System.Text.Json.JsonSerializerOptions.Web);
        }
        return receipt;

        void Save()
        {
            // Keep the approved archives even when the current dirty state cannot be replayed.
            try { ProveReplay(snapshot.Backup, current.Disk, baseline.Baseline, current.Dirty); }
            catch (Exception error) when (IsOperationFailure(error))
            {
                report(new("diskBackup", snapshot.Backup, "Original saved bytes retained before the refused save."));
                report(new("liveBackup", currentLivePath, "Approved live state retained before the refused save."));
                throw;
            }
            var targetDirectory = Path.GetDirectoryName(path)!;
            using var destination = OutputDirectory.Pin(targetDirectory, FileObjectIdentity.ReadDirectory(targetDirectory));
            using var target = destination.PinForInPlaceEdit(Path.GetFileName(path), ClosedStepAct.Identity(plan.Disk.Identity));
            LivePartState.WithLive(app, path, model =>
            {
                LivePartWritePreflight.RequireOwnership(scope, instance, cancel);
                baseline.RequireUnchanged(app, model, cancel);
                RequireOriginal(cancel);
                if (!LivePartWritePreflight.StableReleaseSave && !isHolding())
                    throw new IOException("The exact open-part save requires an active input hold.");
                using var exactUi = upgrade ? new UiDocumentScope() : null;
                var upgradeIdentity = exactUi?.Identify(model);
                using var upgradeNotices = upgrade ? new ReadSessionNotices(app, applicationEvents: false) : null;
                var executingOwnSave = false;
                if (upgradeNotices is not null)
                    upgradeNotices.Track(app, model, upgradeIdentity!, allModelItems: true, preparedSave: (kind, savedPath) =>
                        Volatile.Read(ref executingOwnSave) && kind == (int)swFileSaveTypes_e.swFileSave &&
                        PathIdentity.Comparer.Equals(savedPath, path));
                acknowledge(ChangeBoundary.Acting);
                var runtime = new LivePartKitSaveRuntime(app, caller, path, () =>
                {
                    LivePartWritePreflight.RequireOwnership(scope, instance, cancel);
                    baseline.RequireUnchanged(app, model, cancel);
                    RequireOriginal(cancel);
                    if (LivePartWritePreflight.StableReleaseSave && InteractivePrecheck.FindBusy(app, instance.Pid) is { } busy)
                        throw new WritePreflight.BusyException($"SolidWorks cannot save the part right now: {busy}");
                    if (!LivePartWritePreflight.StableReleaseSave && !isHolding())
                        throw new IOException("The open-part input hold ended before save.");
                    if (diskVersion is { } version && WritePreflight.ReadVersion(app, path, cancel) != version)
                        throw new IOException("The open part no longer has the approved older native version.");
                    RequireUpgradeObservation();
                    snapshot.Dispose();
                    if (LivePartWritePreflight.StableReleaseSave)
                    {
                        if (LivePartWritePreflight.ReadFile(path) != plan.Disk)
                            throw new IOException("The pinned saved bytes changed before the native save.");
                        if (upgrade)
                            SaveVersion();
                        else
                            LivePartReleaseWitness.SaveCurrentPath(model, path, SaveExactPart);
                    }
                    else if (upgrade)
                        SaveVersion();
                    else
                        SaveExactPart();

                    void SaveVersion()
                    {
                        Volatile.Write(ref executingOwnSave, true);
                        try { SaveExactPart(); }
                        finally { Volatile.Write(ref executingOwnSave, false); }
                    }

                    void SaveExactPart()
                    {
                        cancel.ThrowIfCancellationRequested();
                        int errors = 0, warnings = 0;
                        if (!model.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings) ||
                            errors != 0 || warnings != 0)
                            throw new IOException($"SOLIDWORKS reported an in-place save failure (errors {errors}, warnings {warnings}).");
                    }
                }, cancel, upgrade);
                execute(runtime, new ScriptParams(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["targets"] = Array.AsReadOnly(new[] { path }),
                }));
                if (!runtime.Saved)
                    throw new IOException("The approved snippet did not save the exact open part.");
                acknowledge(ChangeBoundary.Verifying);
                using var observation = FileWriteObservation.Arm([path], cancel);
                observation.CaptureBaseline(cancel);
                resultingDisk = LivePartWritePreflight.ReadFile(path);
                destination.RequireCurrent();
                if (resultingDisk.Identity != plan.Disk.Identity)
                    throw new IOException("The in-place save changed the approved file identity.");
                if (SameBytes(resultingDisk, plan.Disk))
                    throw new IOException("The in-place save did not produce independently changed bytes.");
                var copy = Path.Combine(directory.Path, $"verify-save-{Guid.NewGuid():N}.SLDPRT");
                directory.RequireCurrent();
                ClosedPartSnapshot.Copy(path, copy);
                if (!SameBytes(resultingDisk, LivePartWritePreflight.ReadFile(copy)))
                    throw new IOException("The saved verification copy differs from the file at the approved path.");
                if (expectedSavedVersion is { } expectedVersion && WritePreflight.ReadVersion(app, copy, cancel).Saved != expectedVersion)
                    throw new IOException("The independent saved copy does not match the approved target native version.");
                hidden.With(copy, persisted =>
                {
                    using var onDisk = Capture(persisted, cancel);
                    if (onDisk.Dirty || !(stableResult ?? baseline.Baseline).SameModel(onDisk, (PartDoc)persisted))
                        throw new IOException("Independently reopening the saved file did not reproduce the approved live part.");
                    return 0;
                }, cancel);
                baseline.RequireCurrent(app, model);
                using var after = Capture(model, cancel);
                if (after.Dirty || !baseline.Baseline.SameModel(after, (PartDoc)model) ||
                    observation.Verify(cancel).Count != 0 || LivePartWritePreflight.ReadFile(path) != resultingDisk)
                    throw new IOException("The saved bytes or visible part changed during independent save verification.");
                if (expectedSavedVersion is { } expectedDiskVersion && WritePreflight.ReadVersion(app, path, cancel).Saved != expectedDiskVersion)
                    throw new IOException("The in-place save did not write the approved native version.");
                RequireUpgradeObservation();
                if (LivePartWritePreflight.StableReleaseSave && !upgrade)
                {
                    LivePartReleaseWitness.RequireSavedResult(model);
                    try { LivePartReleaseWitness.Release(); }
                    catch (Exception error) when (error is COMException or InvalidComObjectException or System.Reflection.TargetInvocationException)
                    {
                        report(new("observationCleanup", path, $"The verified save completed, but its native observer could not detach. {error.Message}"));
                    }
                }
                verifiedSaveCopy = copy;
                return 0;

                void RequireUpgradeObservation()
                {
                    if (upgradeNotices is null)
                        return;
                    if (upgradeNotices.Observation.Overflowed)
                        throw new IOException("Native observation lost coverage during the version save.");
                    var unexpected = upgradeNotices.Notices.Where(notice => notice.Model == upgradeIdentity!.Identity)
                        .Select(notice => $"{notice.Kind}{(notice.SaveKind is { } kind ? $" ({kind})" : "")}");
                    var evidence = string.Join(", ", unexpected);
                    if (evidence.Length != 0)
                        throw new IOException($"Unexpected native notifications during the version save: {evidence}.");
                }
            });
        }

        void Edit()
        {
            LivePartState.WithLive(app, path, model =>
            {
                RequireOriginal(cancel);
                baseline.RequireUnchanged(app, model, cancel);
                var runtime = new LivePartKitRuntime(app, model, edit, caller, journal,
                    () => baseline.RequireUnchanged(app, model, cancel),
                    () => baseline.RequireCurrent(app, model), report, cancel);
                var values = new ScriptParams(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["targets"] = Array.AsReadOnly(new[] { path }),
                    ["dimension"] = edit.Dimension,
                    ["metres"] = edit.Metres,
                });
                acknowledge(ChangeBoundary.Acting);
                try
                {
                    execute(runtime, values);
                    runtime.RequireComplete();
                    acknowledge(ChangeBoundary.Verifying);
                    VerifyProtectedFile(cancel, report);
                    baseline.RequireCurrent(app, model);
                    using var after = Capture(model, cancel);
                    if (!after.Dirty || !LivePartDimension.SameValue(after.Metres, edit.Metres) ||
                        !baseline.Baseline.SameContent(after, disregardDrivingDimension: true) ||
                        (stableResult is not null && !stableResult.SameModel(after, (PartDoc)model)) ||
                        !(rebuilt?.State ?? baseline.Baseline).GeometryChanged((PartDoc)model))
                        throw new IOException("The live part did not retain the expected dimension-only change and a changed solid.");
                    VerifyProtectedFile(cancel, report);
                    current.RequireFiles(directory);
                }
                catch (Exception error) when (IsOperationFailure(error))
                {
                    if (error is not (LiveEditDiskVerification.ChangedException or LiveEditDiskVerification.CoverageException))
                    {
                        using var fence = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        try { VerifyProtectedFile(fence.Token, report); }
                        catch (LiveEditDiskVerification.CoverageException) { /* The observer already named the affected file. */ }
                        catch (Exception diagnostic) when (IsOperationFailure(diagnostic) &&
                            diagnostic is not LiveEditDiskVerification.ChangedException)
                        {
                            report(new("coverageLost", path, diagnostic.Message));
                        }
                    }
                    throw;
                }
                return 0;
            });

            void VerifyProtectedFile(CancellationToken token, Action<JobFinding> reportFinding)
            {
                SourceObservation sample;
                try { sample = snapshot.VerifySource(token); }
                catch (Exception error) when (LiveEditDiskVerification.IsMissing(error))
                {
                    reportFinding(new("protectedFileChanged", path,
                        "The saved target disappeared during an in-memory operation. The initiator is unknown."));
                    throw new LiveEditDiskVerification.ChangedException([path]);
                }
                LiveEditDiskVerification.RequireUnchanged(sample.Current == snapshot.Baseline ? [] : [path],
                    sample.Findings, reportFinding);
            }
        }

        void Restore()
        {
            var prior = LivePartBackup.Read(data, scope);
            if (prior.RestoreDisk != plan.RestoreDisk || prior.Live != plan.RestoreLive ||
                prior.Metres != plan.RestoreMetres || prior.RestoreDirty != plan.RestoreDirty ||
                prior.DiskSavedVersion != plan.RestoreSavedVersion)
                throw new IOException("The restore archive changed since preflight.");
            using var history = ClosedFileSetRecovery.OpenGroup(data, scope.PriorChangeId!);
            prior.RequireFiles(history);
            var archiveDisk = Path.Combine(history.Path, prior.Pair ? LivePartBackup.DiskLeaf : LivePartBackup.LiveLeaf);
            var archiveLive = Path.Combine(history.Path, LivePartBackup.LiveLeaf);
            if (expectedSavedVersion is { } expectedVersion && WritePreflight.ReadVersion(app, archiveDisk, cancel).Saved != expectedVersion)
                throw new IOException("The restore archive does not have the exact approved saved version.");
            using var desired = WithArchive(archiveLive, prior.Live, model => Capture(model, cancel));
            if (!LivePartDimension.SameValue(desired.Metres, prior.Metres))
                throw new IOException("The archived live length does not match the original backup record.");
            ProveReplay(snapshot.Backup, current.Disk, baseline.Baseline, current.Dirty);
            if (prior.Pair)
                ProveReplay(archiveDisk, prior.RestoreDisk, desired, prior.RestoreDirty);
            prior.RequireFiles(history);
            current.RequireFiles(directory);
            RequireOriginal(cancel);

            var targetDirectory = Path.GetDirectoryName(path)!;
            using var destination = OutputDirectory.Pin(targetDirectory, FileObjectIdentity.ReadDirectory(targetDirectory));
            var staged = Stage(archiveDisk, prior.RestoreDisk, "restore-staged.SLDPRT");
            var stagedCompensation = Stage(snapshot.Backup, current.Disk, "compensate-staged.SLDPRT");
            var displaced = Path.Combine(directory.Path, "restore-displaced.SLDPRT");
            var compensationDisplaced = Path.Combine(directory.Path, "compensate-displaced.SLDPRT");
            using var reopenedScope = new UiDocumentScope();
            UiDocument? reopenedByRestore = null;
            var beganClose = false;
            WriteFileState? published = null;
            var observed = LivePartState.WithLive(app, path, model =>
            {
                LivePartWritePreflight.RequireOwnership(scope, instance, cancel);
                baseline.RequireUnchanged(app, model, cancel);
                return model.GetTitle();
            });
            try
            {
                acknowledge(ChangeBoundary.Acting);
                RequireOriginal(cancel);
                LivePartState.WithLive(app, path, model => { baseline.RequireUnchanged(app, model, cancel); return 0; });
                if (LivePartWritePreflight.StableRelease)
                    LivePartReleaseWitness.Release(scope.PriorChangeId);
                beganClose = true;
                app.QuitDoc(path);
                RequireReleasedInventory();
                RequireOriginal(cancel);
                snapshot.Dispose();
                // Our intentional replacement is checked separately from the observation of the original.
                published = LivePartWritePreflight.ReadFile(staged);
                Publish(staged, published, prior.RestoreDisk, plan.Disk, displaced);
                Reopen(published, desired, prior.RestoreDirty, document => reopenedByRestore = document,
                    () => acknowledge(ChangeBoundary.Verifying), cancel);
                if (expectedSavedVersion is { } version && WritePreflight.ReadVersion(app, path, cancel).Saved != version)
                    throw new IOException("The reopened part does not have the approved restored version.");
                resultingDisk = published;
            }
            catch (Exception error) when (beganClose && IsOperationFailure(error))
            {
                restoreFailed(error.Message);
                report(new("restoreFailure", path, error.Message));
                try
                {
                    var diskState = LivePartWritePreflight.ReadFile(path);
                    var recoveredDisk = plan.Disk;
                    if (published is not null && diskState == published)
                    {
                        // Never discard an open window whose state we cannot attribute to the restore.
                        if (reopenedByRestore is not null || baseline.TargetIsStillOpen(app))
                        {
                            VerifyVisible(published, desired, prior.RestoreDirty, reopenedByRestore, CancellationToken.None);
                            RequireRestoredIdentity(reopenedByRestore, reopenedScope.Active(app));
                            app.QuitDoc(path);
                        }
                        RequireReleasedInventory();
                        recoveredDisk = LivePartWritePreflight.ReadFile(stagedCompensation);
                        Publish(stagedCompensation, recoveredDisk, current.Disk, published, compensationDisplaced);
                    }
                    else
                    {
                        RequireReleasedInventory();
                        if (diskState != plan.Disk)
                            throw new IOException("The saved file cannot be attributed safely after the restore interruption.");
                    }
                    Reopen(recoveredDisk, baseline.Baseline, current.Dirty, remember: null, verifying: null, CancellationToken.None);
                    report(new("restoreCompensated", path, "Recovered the verified disk and live state from immediately before restore."));
                }
                catch (Exception compensation) when (IsOperationFailure(compensation))
                {
                    report(new("restoreIncomplete", path,
                        $"Could not recover the prior window '{observed}': {compensation.Message}"));
                }
                throw;
            }

            void Publish(string stagedPath, WriteFileState stagedFile, WriteFileState desiredDisk, WriteFileState expected, string displacedPath)
            {
                destination.RequireCurrent();
                directory.RequireCurrent();
                RequireReleasedInventory();
                LivePartWritePreflight.RequireReleased(scope, instance);
                WritePreflight.RequireFileAvailable(path);
                if (LivePartWritePreflight.ReadFile(stagedPath) != stagedFile || !SameBytes(stagedFile, desiredDisk) ||
                    LivePartWritePreflight.ReadFile(path) != expected || Path.Exists(displacedPath))
                    throw new IOException("A restore path changed before publication.");
                File.Replace(stagedPath, path, displacedPath);
                if (LivePartWritePreflight.ReadFile(path) != stagedFile || LivePartWritePreflight.ReadFile(displacedPath) != expected)
                    throw new IOException("Restore publication changed an unexpected file identity or content.");
            }

            void Reopen(WriteFileState expectedDisk, LivePartState expectedLive, bool dirty, Action<UiDocument>? remember,
                Action? verifying, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                RequireReleasedInventory();
                var modified = File.GetLastWriteTimeUtc(path);
                RequirePublishedFile();
                int errors = 0, warnings = 0;
                var doc = app.OpenDoc6(path, (int)swDocumentTypes_e.swDocPART, (int)swOpenDocOptions_e.swOpenDocOptions_Silent,
                    "Default", ref errors, ref warnings);
                try
                {
                    if (doc is not ModelDoc2 opened || errors != 0 || warnings != 0)
                        throw new IOException($"The restored part could not be reopened (errors {errors}, warnings {warnings}).");
                    var identity = reopenedScope.Identify(opened);
                    RequireRestoredIdentity(identity, reopenedScope.Active(app));
                    remember?.Invoke(identity);
                    // The old oplock cannot establish whether the writable OpenDoc6 wrote.
                    // Bracket that open with exact readbacks, then watch continuously through replay.
                    RequirePublishedFile();
                    using var observer = FileWriteObservation.Arm([path], token);
                    observer.CaptureBaseline(token);
                    RequirePublishedFile();
                    if (dirty)
                    {
                        LivePartState.WithLive(app, path, model =>
                        {
                            RequireRestoredIdentity(identity, reopenedScope.Identify(model));
                            LivePartDimension.Set(model, edit.Dimension, expectedLive.Metres);
                            LivePartDimension.Rebuild(model);
                            return 0;
                        });
                    }
                    verifying?.Invoke();
                    VerifyVisible(expectedDisk, expectedLive, dirty, identity, token);
                    var findings = observer.Verify(token);
                    if (findings.Count > 0)
                        throw new IOException("File observation after writable open failed: " +
                            string.Join(" ", findings.Select(finding => $"{finding.Kind}: {finding.Evidence}")));
                    RequirePublishedFile();
                }
                finally { ComObjects.Release(doc); }

                void RequirePublishedFile()
                {
                    if (LivePartWritePreflight.ReadFile(path) != expectedDisk || File.GetLastWriteTimeUtc(path) != modified)
                        throw new IOException("The published file identity, bytes or modification time changed across writable open.");
                }
            }

            void VerifyVisible(WriteFileState expectedDisk, LivePartState expectedLive, bool dirty, UiDocument? expectedIdentity,
                CancellationToken token)
            {
                LivePartState.WithLive(app, path, model =>
                {
                    var identity = reopenedScope.Identify(model);
                    RequireRestoredIdentity(expectedIdentity, identity);
                    baseline.RequireReopenedInventory(app, model);
                    if (reopenedScope.Active(app) != identity)
                        throw new IOException("The restored document is no longer active.");
                    using var restored = Capture(model, token);
                    if (restored.Dirty != dirty || !expectedLive.SameModel(restored, (PartDoc)model))
                        throw new IOException("The reopened live part differs from the required live model.");
                    return 0;
                });
                if (LivePartWritePreflight.ReadFile(path) != expectedDisk)
                    throw new IOException("The restored disk identity or bytes differ from the approved publication.");
            }

            void RequireReleasedInventory() => baseline.RequireReleasedInventory(app);
        }

        void ProveRebuiltBaseline(LivePartState captured)
        {
            WithArchive(snapshot.Backup, diskState, model =>
            {
                var part = (PartDoc)model;
                using var saved = Capture(model, cancel);
                if (saved.Dirty || !saved.SameContent(captured, disregardDrivingDimension: true) ||
                    !saved.SameStructure(captured))
                    throw new IOException("The pending-rebuild source must differ from its saved baseline only in the approved driving length.");

                RequireReplayableDirtyDimension(saved.Metres, captured.Metres);
                LivePartDimension.Set(model, edit.Dimension, captured.Metres);
                LivePartDimension.Rebuild(model);
                using var replay = Capture(model, cancel);
                if (!replay.Dirty || !captured.SameModel(replay, part) || !saved.GeometryChanged(part))
                    throw new IOException("The saved model did not reproduce the independently captured live solid by changing the approved driving length.");
                return 0;
            });
        }

        LivePartState RehearseStableResult(LivePartState? rebuiltState)
        {
            if (saving)
            {
                return WithArchive(currentLivePath, liveState, model =>
                {
                    var expected = Capture(model, cancel);
                    if (!expected.Dirty && baseline.Baseline.SameModel(expected, (PartDoc)model))
                        return expected;
                    expected.Dispose();
                    throw new IOException("The private live archive could not establish the expected saved model.");
                });
            }
            if (restoring)
            {
                var archive = LivePartBackup.Read(data, scope);
                using var storage = ClosedFileSetRecovery.OpenGroup(data, scope.PriorChangeId!);
                return WithArchive(Path.Combine(storage.Path, LivePartBackup.LiveLeaf), archive.Live, model =>
                {
                    var archived = Capture(model, cancel);
                    if (!archived.Dirty && LivePartDimension.SameValue(archived.Metres, archive.Metres))
                        return archived;
                    archived.Dispose();
                    throw new IOException("The archived live copy could not establish the expected restore result.");
                });
            }
            var editBaseline = rebuiltState ?? baseline.Baseline;
            return WithArchive(rebuiltState is null ? snapshot.Backup : currentLivePath,
                rebuiltState is null ? diskState : liveState, model =>
            {
                using var saved = Capture(model, cancel);
                var part = (PartDoc)model;
                if (saved.Dirty || !editBaseline.SameModel(saved, part))
                    throw new IOException("The clean live part does not match an independently reopened copy of its saved file.");
                LivePartDimension.Set(model, edit.Dimension, edit.Metres);
                LivePartDimension.Rebuild(model);
                var preview = Capture(model, cancel);
                try
                {
                    if (preview.Dirty && LivePartDimension.SameValue(preview.Metres, edit.Metres) &&
                        saved.SameContent(preview, disregardDrivingDimension: true) && saved.SameStructure(preview) &&
                        saved.GeometryChanged(part))
                        return preview;
                    throw new IOException("The private rehearsal changed more than the approved driving dimension or did not change the solid.");
                }
                catch
                {
                    preview.Dispose();
                    throw;
                }
            });
        }

        void ProveReplay(string disk, WriteFileState diskFile, LivePartState expected, bool dirty)
        {
            WithArchive(disk, diskFile, model =>
            {
                using var diskState = Capture(model, cancel);
                if (dirty)
                {
                    RequireReplayableDirtyDimension(diskState.Metres, expected.Metres);
                    LivePartDimension.Set(model, edit.Dimension, expected.Metres);
                    LivePartDimension.Rebuild(model);
                }
                using var replay = Capture(model, cancel);
                if (replay.Dirty != dirty || !expected.SameModel(replay, (PartDoc)model))
                    throw new IOException("The route cannot recreate the required live/disk pair, including its save flag, by replaying the known dimension.");
                return 0;
            });
        }

        T WithArchive<T>(string archive, WriteFileState expected, Func<ModelDoc2, T> inspect) =>
            hidden.With(Stage(archive, expected, $"verify-{Guid.NewGuid():N}.SLDPRT"), inspect, cancel);

        LivePartState Capture(ModelDoc2 model, CancellationToken token) =>
            LivePartState.Capture(model, edit.Dimension, token, compareStrict: LivePartWritePreflight.StableRelease || edit.Dimension.Length == 0);

        string Stage(string source, WriteFileState expected, string leaf)
        {
            directory.RequireCurrent();
            if (LivePartWritePreflight.ReadFile(source) != expected)
                throw new IOException("The staged restore source changed before copying.");
            var stagedPath = Path.Combine(directory.Path, leaf);
            ClosedPartSnapshot.Copy(source, stagedPath);
            if (!SameBytes(LivePartWritePreflight.ReadFile(stagedPath), expected))
                throw new IOException("The staged restore copy could not be verified.");
            return stagedPath;
        }

        void RequireOriginal(CancellationToken token)
        {
            if (!snapshot.VerifySource(token).IsUnchanged(snapshot.Baseline))
                throw new IOException("The saved part changed while the operation was observing it.");
        }
    }

    private static WriteFileState CaptureBackup(LivePartWritePreflight before, ISldWorks app, string path, string dimension,
        string copy, OutputDirectory directory, HiddenDoc<ModelDoc2> hidden, CancellationToken cancel)
    {
        var privateCapture = Path.Combine(directory.Path, $"capture-{Guid.NewGuid():N}.SLDPRT");
        LivePartState.WithLive(app, path, live =>
        {
            before.RequireUnchanged(app, live, cancel);
            directory.RequireCurrent();
            if (LivePartWritePreflight.StableRelease && before.Baseline.Dirty)
                LivePartReleaseWitness.SavePrivateCopy(live, privateCapture);
            else
                LiveStepSource.SaveNativeCopy(live, privateCapture);
            before.RequireUnchanged(app, live, cancel);
            return 0;
        });
        var capturedFile = LivePartWritePreflight.ReadFile(privateCapture);
        hidden.With(privateCapture, model =>
        {
            using var captured = LivePartState.Capture(model, dimension, cancel, compareStrict: LivePartWritePreflight.StableRelease || dimension.Length == 0);
            if (captured.Dirty || !before.Baseline.SameModel(captured, (PartDoc)model))
                throw new IOException("The reopened native live backup differs from the approved part.");
            return 0;
        }, cancel);
        LivePartState.WithLive(app, path, live => { before.RequireUnchanged(app, live, cancel); return 0; });
        directory.RequireCurrent();
        if (LivePartWritePreflight.ReadFile(privateCapture) != capturedFile)
            throw new IOException("The private capture changed during independent verification.");
        File.Move(privateCapture, copy);
        if (LivePartWritePreflight.ReadFile(copy) != capturedFile)
            throw new IOException("The archived live copy differs from the verified private capture.");
        return capturedFile;
    }

    private static bool SameBytes(WriteFileState left, WriteFileState right) =>
        left.Length == right.Length && left.Sha256 == right.Sha256;

    internal static void RequireRestoredIdentity(UiDocument? expected, UiDocument? actual)
    {
        if (expected is null || expected != actual)
            throw new IOException("The current window is no longer the exact document opened by this restore.");
    }

    internal static void RequireReplayableDirtyDimension(double diskMetres, double liveMetres)
    {
        if (LivePartDimension.SameValue(diskMetres, liveMetres))
            throw new IOException("The dirty state cannot be recreated by replaying the unchanged driving length.");
    }

    private static bool IsOperationFailure(Exception error) =>
        error is IOException or InvalidOperationException or UnauthorizedAccessException or COMException or
            OperationCanceledException or AggregateException or System.ComponentModel.Win32Exception;
}
