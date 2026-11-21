using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Journal;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal static class LivePartWriteAct
{
    internal static JsonObject Run(LivePartWriteRequest request, AttachedInstance instance, DataRoot data, CallerContext caller,
        HiddenDoc<ModelDoc2> hidden, WorkerJournal journal, Action<ChangeBoundary> acknowledge,
        Action<IKitRuntime, ScriptParams> execute, Action<JobFinding> report, Action<string> restoreFailed, CancellationToken cancel)
    {
        var plan = request.Plan;
        var scope = plan.Scope;
        var edit = scope.Edit;
        var path = edit.Target;
        var app = (ISldWorks)instance.App;
        var restoring = scope.PriorChangeId is not null;
        using var baseline = LivePartWritePreflight.Take(plan);
        LivePartWritePreflight.RequireOwnership(scope, instance, cancel);
        using var directory = ClosedStepAct.NewBackupDirectory(data, request.ChangeId);
        using var snapshot = ClosedPartSnapshot.Capture(path, ClosedStepAct.Identity(plan.Disk.Identity), directory.Path, cancel);
        if (LivePartWritePreflight.ReadFile(path) != plan.Disk ||
            snapshot.Baseline.Length != plan.Disk.Length || snapshot.Baseline.Sha256 != plan.Disk.Sha256 ||
            snapshot.BackupState.Length != plan.Disk.Length || snapshot.BackupState.Sha256 != plan.Disk.Sha256)
            throw new IOException("The saved part changed after approval.");
        var currentLivePath = Path.Combine(directory.Path, LivePartBackup.LiveLeaf);
        var liveState = CaptureBackup(baseline, app, path, edit.Dimension, currentLivePath, directory, hidden, cancel);
        var diskState = new WriteFileState(StepOutputInventory.Wire(snapshot.BackupState.Identity),
            snapshot.BackupState.Length, snapshot.BackupState.Sha256);
        var current = new LivePartBackup(request.ChangeId, request.PlanHash, path, edit.Dimension,
            StepOutputInventory.Wire(directory.Identity), diskState, liveState, plan.LiveMetres, plan.Dirty, restoring, snapshot.ModifiedUtc);
        var manifestDigest = current.Commit(directory);
        if (restoring)
            Restore();
        else
            Edit();
        current.RequireReceipt(directory, manifestDigest);
        return new JsonObject
        {
            ["summary"] = restoring ? "Restored and verified the standalone part's live and disk state." :
                "Edited the standalone part in memory and verified its saved file was preserved.",
            ["stage"] = "verified",
            ["changeId"] = request.ChangeId,
            ["planHash"] = request.PlanHash,
            ["target"] = path,
            ["dimension"] = edit.Dimension,
            ["beforeMetres"] = plan.LiveMetres,
            ["afterMetres"] = restoring ? plan.RestoreMetres : edit.Metres,
            ["configuration"] = "Default",
            ["saveFlag"] = !restoring || plan.RestoreDirty,
            ["resultingDiskSha256"] = (plan.RestoreDisk ?? plan.Disk).Sha256,
            ["diskObservation"] = restoring ? "Exact identity, SHA-256 and modification time across writable open. Continuous observation after open." :
                "Continuous observation through edit and final comparison.",
            ["backupDir"] = directory.Path,
            ["diskBackup"] = snapshot.Backup,
            ["liveBackup"] = currentLivePath,
            ["manifest"] = Path.Combine(directory.Path, LivePartBackup.ManifestLeaf),
            ["manifestSha256"] = manifestDigest,
        };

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
                    baseline.RequireCurrent(app, model);
                    using var after = LivePartState.Capture(model, edit.Dimension, cancel);
                    if (!after.Dirty || !LivePartDimension.SameValue(after.Metres, edit.Metres) ||
                        !baseline.Baseline.SameContent(after, disregardDrivingDimension: true) ||
                        !baseline.Baseline.GeometryChanged((PartDoc)model))
                        throw new IOException("The live part did not retain the expected dimension-only change and a changed solid.");
                    RequireOriginal(cancel);
                    current.RequireFiles(directory);
                }
                catch (Exception error) when (IsOperationFailure(error))
                {
                    ClosedStepAct.InspectFailedWrite(path, () => RequireOriginal(CancellationToken.None), report);
                    throw;
                }
                return 0;
            });
        }

        void Restore()
        {
            var prior = LivePartBackup.Read(data, scope);
            if (prior.RestoreDisk != plan.RestoreDisk || prior.Live != plan.RestoreLive ||
                prior.Metres != plan.RestoreMetres || prior.RestoreDirty != plan.RestoreDirty)
                throw new IOException("The restore archive changed since preflight.");
            using var history = ClosedFileSetRecovery.OpenGroup(data, scope.PriorChangeId!);
            prior.RequireFiles(history);
            var archiveDisk = Path.Combine(history.Path, prior.Pair ? LivePartBackup.DiskLeaf : LivePartBackup.LiveLeaf);
            var archiveLive = Path.Combine(history.Path, LivePartBackup.LiveLeaf);
            using var desired = WithArchive(archiveLive, prior.Live, model => LivePartState.Capture(model, edit.Dimension, cancel));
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
                beganClose = true;
                app.QuitDoc(path);
                RequireEmpty();
                RequireOriginal(cancel);
                snapshot.Dispose();
                // Our intentional replacement is checked separately from the observation of the original.
                published = LivePartWritePreflight.ReadFile(staged);
                Publish(staged, published, prior.RestoreDisk, plan.Disk, displaced);
                Reopen(published, desired, prior.RestoreDirty, document => reopenedByRestore = document,
                    () => acknowledge(ChangeBoundary.Verifying), cancel);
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
                        if (reopenedByRestore is not null || app.GetDocumentCount() > 0)
                        {
                            VerifyVisible(published, desired, prior.RestoreDirty, reopenedByRestore, CancellationToken.None);
                            RequireRestoredIdentity(reopenedByRestore, reopenedScope.Active(app));
                            app.QuitDoc(path);
                        }
                        RequireEmpty();
                        recoveredDisk = LivePartWritePreflight.ReadFile(stagedCompensation);
                        Publish(stagedCompensation, recoveredDisk, current.Disk, published, compensationDisplaced);
                    }
                    else
                    {
                        RequireEmpty();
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

            void ProveReplay(string disk, WriteFileState diskFile, LivePartState expected, bool dirty)
            {
                WithArchive(disk, diskFile, model =>
                {
                    using var diskState = LivePartState.Capture(model, edit.Dimension, cancel);
                    if (dirty)
                    {
                        if (LivePartDimension.SameValue(diskState.Metres, expected.Metres))
                            throw new IOException("The pre-restore dirty state cannot be recreated by replaying its known dimension.");
                        LivePartDimension.Set(model, edit.Dimension, expected.Metres);
                        LivePartDimension.Rebuild(model);
                    }
                    using var replay = LivePartState.Capture(model, edit.Dimension, cancel);
                    if (replay.Dirty != dirty || !expected.SameModel(replay, (PartDoc)model))
                        throw new IOException("The route cannot recreate the required live/disk pair, including its save flag, by replaying the known dimension.");
                    return 0;
                });
            }

            T WithArchive<T>(string archive, WriteFileState expected, Func<ModelDoc2, T> inspect) =>
                hidden.With(Stage(archive, expected, $"verify-{Guid.NewGuid():N}.SLDPRT"), inspect, cancel);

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

            void Publish(string stagedPath, WriteFileState stagedFile, WriteFileState desiredDisk, WriteFileState expected, string displacedPath)
            {
                destination.RequireCurrent();
                directory.RequireCurrent();
                RequireEmpty();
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
                RequireEmpty();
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
                    if (reopenedScope.Inventory(app) is not [var only] || only != identity || reopenedScope.Active(app) != identity)
                        throw new IOException("The restored document is not the only open, active part.");
                    using var restored = LivePartState.Capture(model, edit.Dimension, token);
                    if (restored.Dirty != dirty || !expectedLive.SameModel(restored, (PartDoc)model))
                        throw new IOException("The reopened live part differs from the required live model.");
                    return 0;
                });
                if (LivePartWritePreflight.ReadFile(path) != expectedDisk)
                    throw new IOException("The restored disk identity or bytes differ from the approved publication.");
            }

            void RequireEmpty()
            {
                if (app.GetDocumentCount() != 0)
                    throw new IOException("The approved live document did not close or another document opened.");
            }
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
            LiveStepSource.SaveNativeCopy(live, privateCapture);
            before.RequireUnchanged(app, live, cancel);
            return 0;
        });
        var capturedFile = LivePartWritePreflight.ReadFile(privateCapture);
        hidden.With(privateCapture, model =>
        {
            using var captured = LivePartState.Capture(model, dimension, cancel);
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

    private static bool IsOperationFailure(Exception error) =>
        error is IOException or InvalidOperationException or UnauthorizedAccessException or COMException or
            OperationCanceledException or AggregateException or System.ComponentModel.Win32Exception;
}
