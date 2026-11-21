using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Restores two loaded components in place and preserves the exact owning assembly.</summary>
internal static class LoadedAssemblyRestoreAct
{
    internal static JsonObject Run(WriteRestoreRequest request, AttachedInstance instance, DataRoot data,
        string[] archives, HiddenDoc<ModelDoc2> hidden, Action<ChangeBoundary> acknowledge,
        Action<string> compensating, Action<string> checkpoint,
        LoadedAssemblyRestoreEvidence.PendingAssembly approval, CancellationToken cancel,
        Action? requireCleanParentProbeArchives = null)
    {
        var approved = request.Plan.LoadedAssembly ?? throw new IOException("The loaded parent approval is unavailable.");
        bool cleanParentProbe = requireCleanParentProbeArchives is not null;
#if !HOLD_OFF_PROBE
        if (cleanParentProbe)
            throw new IOException("The disposable clean-parent rehearsal is unavailable.");
#endif
        requireCleanParentProbeArchives?.Invoke();
        var batch = request.Plan.NativeBatch!;
        using var backup = ClosedStepAct.NewBackupDirectory(data, request.ChangeId);
        var scope = new LiveAssemblyWriteScope(approved.Path, batch.Files[0].Scope.Destination, batch.Files[1].Scope.Destination, instance);
        var app = (ISldWorks)instance.App;
        var first = new RestoreMember(0, batch.Files[0], approved.First);
        var second = new RestoreMember(1, batch.Files[1], approved.Second);
        var members = new[] { first, second };
        var savedParent = Path.Combine(backup.Path, "parent-saved" + Path.GetExtension(approved.Path));
        var parentLivePath = Path.Combine(backup.Path, "parent-live" + Path.GetExtension(approved.Path));
        LoadedAssemblyNativeBackup? parentLive = null;
        using (first)
        using (second)
        {
            var trace = new JsonArray();
            var stage = "backup";
            var input = LoadedAssemblyRestoreEvidence.Capture(instance, approved.Path, first.File, second.File,
                archives[0], archives[1], backup, hidden, approved.Token, cancel, request.Plan.LoadedPrior, cleanParentProbe);
            if (input != approved)
                throw new IOException("The loaded assembly or one of its two verified child states changed since approval.");
            using var captureWrites = FileWriteObservation.Arm([approved.Path, first.Path, second.Path], cancel);
            captureWrites.CaptureBaseline(cancel);
            var savedParentState = Stage(approved.Path, approved.Disk, savedParent);
            Visit((parent, left, right) =>
            {
                RequireParent(parent, strictStamp: true, cancel);
                Prepare(first, left, archives[0]);
                Prepare(second, right, archives[1]);
                if (!cleanParentProbe)
                    parentLive = LoadedAssemblyNativeBackup.Capture(app, parent, parentLivePath, scope,
                        approved.LiveContentSha256, first.Path, second.Path, first.Approval.LiveMetres,
                        second.Approval.LiveMetres, hidden, backup, cancel);
                RequireParent(parent, strictStamp: true, cancel);
                RequireMember(left, first, desired: false, readOnly: first.Approval.Released, cancel);
                RequireMember(right, second, desired: false, readOnly: second.Approval.Released, cancel);
            }, cancel);
            if (captureWrites.Verify(cancel).Count != 0)
                throw new IOException("A saved component or parent changed during live backup.");
            captureWrites.Dispose();

            backup.RequireCurrent();
            var intent = new JsonObject
            {
                ["changeId"] = request.ChangeId,
                ["planHash"] = request.PlanHash,
                ["parent"] = approved.Path,
                ["parentSavedCopy"] = savedParent,
                ["parentSavedState"] = JsonSerializer.SerializeToNode(savedParentState),
                ["parentLiveCopy"] = parentLive?.Path,
                ["parentLiveState"] = JsonSerializer.SerializeToNode(parentLive?.File),
                ["items"] = JsonSerializer.SerializeToNode(members.Select(item => new
                {
                    item.Path, item.OriginalCopy, item.OriginalState, item.LiveCopy, item.LiveState, item.DesiredCopy, item.DesiredState,
                })),
            };
            AtomicFile.Write(Path.Combine(backup.Path, "in-place-intent.json"),
                JsonSerializer.SerializeToUtf8Bytes(intent), flushToDisk: true);
            cancel.ThrowIfCancellationRequested();
            acknowledge(ChangeBoundary.Acting);
            try
            {
                Visit((parent, left, right) =>
                {
                    RequireParent(parent, strictStamp: true, cancel);
                    RequireBackups();
                    foreach (var item in members)
                    {
                        cancel.ThrowIfCancellationRequested();
                        stage = "release";
                        RequireParent(parent, strictStamp: false, cancel);
                        RequireBackup(item);
                        var model = item.Index == 0 ? left : right;
                        RequireMember(model, item, desired: false, readOnly: item.Approval.Released, cancel);
                        if (!item.Approval.Released)
                        {
                            LoadedAssemblyFileExchange.Release(model, item.Path);
                            trace.Add($"released {item.Path}");
                            if (cleanParentProbe)
                                RequireParent(parent, strictStamp: false, cancel);
                            if (item.Index == 0)
                                checkpoint("first-release");
                        }
                    }
                }, cancel);
                foreach (var item in members)
                {
                    stage = "replace";
                    Visit((parent, left, right) =>
                    {
                        RequireParent(parent, strictStamp: false, cancel);
                        RequireBackups();
                        cancel.ThrowIfCancellationRequested();
                        RequireMember(item.Index == 0 ? left : right, item, desired: false, readOnly: true, cancel);
                        if (item.File.Current != item.ExpectedPublished)
                        {
                            Publish(item, item.File.Current!, item.DesiredCopy!, item.DesiredState!);
                            if (request.Plan.LoadedPrior?.Interrupted == true)
                            {
                                item.PutBack = true;
                                trace.Add($"put back {item.Path} from interrupted restore");
                            }
                            else
                                trace.Add($"replaced {item.Path}");
                            if (cleanParentProbe)
                                RequireParent(parent, strictStamp: false, cancel);
                            if (item.Index == 0)
                                checkpoint("first-replacement");
                        }
                    }, cancel);
                }
                stage = "reload";
                foreach (var item in members)
                    Reload(item, cancel);
                stage = "verify";
                acknowledge(ChangeBoundary.Verifying);
                Verify(desired: true, cancel);
                return Report("verified", null, null);
            }
            catch (Exception failure) when (Operational(failure))
            {
                try
                {
                    backup.RequireCurrent();
                    AtomicFile.Write(Path.Combine(backup.Path, "failure.json"), JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        request.ChangeId,
                        request.PlanHash,
                        Stage = stage,
                        Reason = failure.Message,
                    }), flushToDisk: true);
                }
                catch (Exception diagnosticError) when (Operational(diagnosticError))
                {
                    trace.Add($"Could not persist the original failure before recovery: {diagnosticError.Message}");
                }
                if (request.Plan.LoadedPrior?.Interrupted == true)
                    return Report("partial", failure.Message, "The formerly interrupted state has no automatic inverse.");
                compensating($"{stage}: {failure.Message}");
                try
                {
                    var errors = new List<string>();
                    foreach (var item in members.Reverse())
                    {
                        try
                        {
                            Visit((parent, left, right) =>
                            {
                                RequireParent(parent, strictStamp: false, CancellationToken.None);
                                RequireBackup(item);
                                var actual = LivePartWritePreflight.ReadFile(item.Path);
                                if (actual == item.File.Current)
                                    return;
                                if (actual != item.ExpectedPublished)
                                    throw new IOException("The destination has unknown bytes and must be preserved.");
                                var model = item.Index == 0 ? left : right;
                                if (!model.IsOpenedReadOnly())
                                {
                                    RequireMember(model, item, desired: true, readOnly: false, CancellationToken.None);
                                    LoadedAssemblyFileExchange.Release(model, item.Path);
                                }
                                RequireKnownReleasedModel(model, item, CancellationToken.None);
                                Publish(item, actual, item.OriginalCopy!, item.OriginalState!);
                                item.PutBack = true;
                                trace.Add($"put back {item.Path}");
                            }, CancellationToken.None);
                            Reload(item, CancellationToken.None);
                        }
                        catch (Exception memberError) when (Operational(memberError))
                        {
                            item.RecoveryError = memberError.Message;
                            errors.Add($"{item.Path}: {memberError.Message}");
                        }
                    }
                    if (errors.Count != 0)
                        return Report("partial", failure.Message, string.Join(System.Environment.NewLine, errors));
                    Verify(desired: false, CancellationToken.None);
                    return Report("compensated", failure.Message, null);
                }
                catch (Exception recoveryError) when (Operational(recoveryError))
                {
                    return Report("partial", failure.Message, recoveryError.Message);
                }
            }

            void Prepare(RestoreMember item, ModelDoc2 live, string previousArchive)
            {
                using var approvedLive = LivePartState.Capture(live, LoadedAssemblyRestoreEvidence.Dimension, cancel,
                    compareStrict: true);
                if (approvedLive.Dirty || approvedLive.NativeContentSha256() != item.Approval.LiveContentSha256 ||
                    live.GetUpdateStamp() != item.Approval.Stamp || live.IsOpenedReadOnly() != item.Approval.Released)
                    throw new IOException($"'{item.Path}' changed since its native preflight inspection.");
                item.OriginalCopy = Path.Combine(backup.Path, $"original-{item.Index}{Path.GetExtension(item.Path)}");
                item.LiveCopy = Path.Combine(backup.Path, $"live-{item.Index}{Path.GetExtension(item.Path)}");
                item.DesiredCopy = Path.Combine(backup.Path, $"desired-{item.Index}{Path.GetExtension(item.Path)}");
                item.OriginalState = Stage(item.Path, item.File.Current!, item.OriginalCopy);
                item.DesiredState = Stage(previousArchive, item.File.Archived!, item.DesiredCopy);
                backup.RequireCurrent();
                LiveStepSource.SaveNativeCopy(live, item.LiveCopy);
                item.LiveState = LivePartWritePreflight.ReadFile(item.LiveCopy);
                if (item.LiveState.Identity == item.File.Current!.Identity || item.LiveState.Identity == item.OriginalState.Identity)
                    throw new IOException($"The native live archive aliases a saved file of '{item.Path}'.");
                item.OriginalModel = ReadNative(item.LiveCopy);
                if (item.OriginalModel.Dirty)
                    throw new IOException($"The independent native live archive for '{item.Path}' did not reopen cleanly.");
                using var saved = ReadNative(item.OriginalCopy);
                if (saved.Dirty || !item.Approval.Released && !saved.SameModel(item.OriginalModel, (PartDoc)live))
                    throw new IOException($"The clean loaded part '{item.Path}' diverges from its saved file.");
                item.DesiredModel = ReadNative(item.DesiredCopy);
                RequireMember(live, item, desired: false, readOnly: item.Approval.Released, cancel);
                using var recheckedLive = LivePartState.Capture(live, LoadedAssemblyRestoreEvidence.Dimension, cancel,
                    compareStrict: true);
                if (!approvedLive.SameLiveState(recheckedLive, (PartDoc)live))
                    throw new IOException($"Capturing the native live archive changed '{item.Path}'.");
                if (item.DesiredModel.Dirty || item.DesiredModel.NativeContentSha256() != item.Approval.ArchivedContentSha256 ||
                    !LivePartDimension.SameValue(item.DesiredModel.Metres, item.Approval.ArchivedMetres))
                    throw new IOException($"The exact staged restore copy for '{item.Path}' no longer matches approval.");
            }

            LivePartState ReadNative(string path) => hidden.With(path, model =>
                LivePartState.Capture(model, LoadedAssemblyRestoreEvidence.Dimension, cancel, compareStrict: true),
                cancel, allowedOpenWarnings: 0);

            WriteFileState Stage(string source, WriteFileState expected, string destination)
            {
                backup.RequireCurrent();
                if (LivePartWritePreflight.ReadFile(source) != expected)
                    throw new IOException($"'{source}' changed before its independent backup was staged.");
                ClosedPartSnapshot.Copy(source, destination);
                var actual = LivePartWritePreflight.ReadFile(destination);
                if (actual.Identity == expected.Identity || actual.Length != expected.Length || actual.Sha256 != expected.Sha256 ||
                    LivePartWritePreflight.ReadFile(source) != expected)
                    throw new IOException($"The independent backup for '{source}' did not verify.");
                return actual;
            }

            void Publish(RestoreMember item, WriteFileState current, string source, WriteFileState archive)
            {
                using var folder = OutputDirectory.Pin(item.File.Scope.OutputFolder, ClosedStepAct.Identity(item.File.Scope.OutputIdentity));
                _ = LoadedAssemblyFileExchange.Replace(folder, item.File.Scope.FileName, source, current, archive);
            }

            void RequireBackups()
            {
                if (LivePartWritePreflight.ReadFile(savedParent) != savedParentState ||
                    parentLive is not null && LivePartWritePreflight.ReadFile(parentLive.Path) != parentLive.File)
                    throw new IOException($"The saved or live archive changed for '{approved.Path}'.");
                foreach (var item in members)
                    RequireBackup(item);
            }

            void RequireBackup(RestoreMember item)
            {
                backup.RequireCurrent();
                if (LivePartWritePreflight.ReadFile(item.OriginalCopy!) != item.OriginalState ||
                    LivePartWritePreflight.ReadFile(item.LiveCopy!) != item.LiveState ||
                    LivePartWritePreflight.ReadFile(item.DesiredCopy!) != item.DesiredState)
                    throw new IOException($"The paired retained archives changed for '{item.Path}'.");
            }

            void Reload(RestoreMember item, CancellationToken token)
            {
                Visit((parent, left, right) =>
                {
                    RequireParent(parent, strictStamp: false, token);
                    var model = item.Index == 0 ? left : right;
                    if (!model.IsOpenedReadOnly())
                        return;
                    RequireBackup(item);
                    RequireKnownReleasedModel(model, item, token);
                    using var targetFolder = OutputDirectory.Pin(item.File.Scope.OutputFolder, ClosedStepAct.Identity(item.File.Scope.OutputIdentity));
                    var disk = LivePartWritePreflight.ReadFile(item.Path);
                    using var targetPin = targetFolder.PinForInPlaceEdit(item.File.Scope.FileName, ClosedStepAct.Identity(disk.Identity));
                    if (disk != item.ExpectedPublished && disk != item.File.Current)
                        throw new IOException($"The exact disk object of '{item.Path}' changed before writable reload.");
                    LoadedAssemblyFileExchange.Reload(model, item.Path);
                    targetFolder.RequireCurrent();
                    if (LivePartWritePreflight.ReadFile(item.Path) != disk)
                        throw new IOException($"Writable reload did not preserve the approved bytes at '{item.Path}'.");
                    trace.Add($"reloaded writable {item.Path}");
                    if (cleanParentProbe)
                        RequireParent(parent, strictStamp: false, token);
                }, token);
            }

            void Verify(bool desired, CancellationToken token)
            {
                Visit((parent, left, right) =>
                {
                    RequireParent(parent, strictStamp: false, token);
                    token.ThrowIfCancellationRequested();
                    RequireMember(left, first, desired, readOnly: false, token);
                    RequireMember(right, second, desired, readOnly: false, token);
                    if (!cleanParentProbe && (!parent.EditRebuild3() || !parent.ForceRebuild3(true)))
                        throw new IOException("The exact parent could not rebuild after reloading both components.");
                }, token);
                Visit((parent, left, right) =>
                {
                    RequireBackups();
                    RequireParent(parent, strictStamp: false, token);
                    RequireMember(left, first, desired, readOnly: false, token);
                    RequireMember(right, second, desired, readOnly: false, token);
                    var mate = LoadedAssemblyRestoreEvidence.ReadMate(parent, first.Path,
                        desired ? first.Approval.ArchivedMetres : first.Approval.LiveMetres,
                        second.Path, desired ? second.Approval.ArchivedMetres : second.Approval.LiveMetres);
                    if (mate != approved.MateSha256)
                        throw new IOException("The supported assembly mate did not solve to the restored component geometry.");
                }, token);
            }

            void Visit(Action<ModelDoc2, ModelDoc2, ModelDoc2> observe, CancellationToken token) =>
                scope.WithOwnedAssembly((parent, left, right) =>
                {
                    approval.Require(app, parent);
                    observe(parent, left, right);
                    return 0;
                }, token, allowReleased: true);

            void RequireParent(ModelDoc2 parent, bool strictStamp, CancellationToken token)
            {
                requireCleanParentProbeArchives?.Invoke();
                var observed = LoadedAssemblyRestoreEvidence.ReadParent(parent, approved.Path, token);
                if (observed.Disk != approved.Disk || observed.Dirty != approved.Dirty ||
                    observed.ContentSha256 != approved.LiveContentSha256 || strictStamp && observed.Stamp != approved.Stamp)
                    throw new IOException($"The approved original parent '{approved.Path}' changed.");
            }

            JsonObject Report(string result, string? failure, string? recoveryFailure)
            {
                var items = new JsonArray();
                foreach (var item in members)
                {
                    var row = new JsonObject { ["destination"] = item.Path, ["stage"] = result,
                        ["diskOutcome"] = "unresolved", ["backup"] = item.OriginalCopy, ["liveBackup"] = item.LiveCopy,
                        ["recoveryError"] = item.RecoveryError };
                    try
                    {
                        var current = LivePartWritePreflight.ReadFile(item.Path);
                        row["currentSha256"] = current.Sha256;
                        row["diskOutcome"] = current == item.File.Current ? item.PutBack ? "put_back" : "untouched" :
                            current == item.ExpectedPublished ? item.PutBack ? "put_back" : "replaced" : "unresolved";
                    }
                    catch (Exception error) when (Operational(error)) { row["observationError"] = error.Message; }
                    items.Add(row);
                }
                bool parentStillMatches = false;
                try
                {
                    Visit((parent, left, right) =>
                    {
                        items[0]!["readOnly"] = left.IsOpenedReadOnly();
                        items[0]!["liveMetres"] = LivePartDimension.Read(left, LoadedAssemblyRestoreEvidence.Dimension);
                        items[1]!["readOnly"] = right.IsOpenedReadOnly();
                        items[1]!["liveMetres"] = LivePartDimension.Read(right, LoadedAssemblyRestoreEvidence.Dimension);
                        RequireParent(parent, strictStamp: false, CancellationToken.None);
                        parentStillMatches = true;
                    }, CancellationToken.None);
                }
                catch (Exception error) when (Operational(error)) { trace.Add(error.Message); }
                return new JsonObject
                {
                    ["summary"] = result == "verified" ? "Verified both reloaded parts and their preserved parent." :
                        result == "compensated" ? "The assembly restore failed and the original two-child state was recovered." :
                        "The assembly restore and compensation did not finish. Keep the current windows and retained copies.",
                    ["stage"] = result, ["changeId"] = request.ChangeId, ["planHash"] = request.PlanHash,
                    ["items"] = items, ["parent"] = approved.Path, ["parentStillMatches"] = parentStillMatches,
                    ["parentSavedBackup"] = savedParent, ["parentLiveBackup"] = parentLive?.Path,
                    ["events"] = trace, ["backupDir"] = backup.Path,
                    ["failureStage"] = failure is null ? null : stage, ["failure"] = failure, ["compensationFailure"] = recoveryFailure,
                };
            }
        }
    }

    private static void RequireMember(ModelDoc2 model, RestoreMember item, bool desired, bool readOnly, CancellationToken token)
    {
        using var live = LivePartState.Capture(model, LoadedAssemblyRestoreEvidence.Dimension, token, compareStrict: true);
        var reference = desired ? item.DesiredModel : item.OriginalModel;
        var expected = desired ? item.ExpectedPublished : item.File.Current;
        if (live.Dirty || model.IsOpenedReadOnly() != readOnly || !reference!.SameModel(live, (PartDoc)model) ||
            LivePartWritePreflight.ReadFile(item.Path) != expected)
            throw new IOException($"The actual live or disk state of '{item.Path}' could not be verified.");
    }

    private static void RequireKnownReleasedModel(ModelDoc2 model, RestoreMember item, CancellationToken token)
    {
        using var live = LivePartState.Capture(model, LoadedAssemblyRestoreEvidence.Dimension, token, compareStrict: true);
        var disk = LivePartWritePreflight.ReadFile(item.Path);
        if (!model.IsOpenedReadOnly() || live.Dirty || disk != item.File.Current && disk != item.ExpectedPublished ||
            !item.OriginalModel!.SameModel(live, (PartDoc)model) && !item.DesiredModel!.SameModel(live, (PartDoc)model))
            throw new IOException($"'{item.Path}' no longer has an exact approved released live and disk state.");
    }

    private static bool Operational(Exception error) => error is IOException or UnauthorizedAccessException or
        InvalidOperationException or COMException or System.ComponentModel.Win32Exception or OperationCanceledException;

    private sealed class RestoreMember(int index, WriteNativeRestoreFile file, WriteLoadedAssemblyMember approval) : IDisposable
    {
        internal int Index { get; } = index;
        internal WriteNativeRestoreFile File { get; } = file;
        internal WriteLoadedAssemblyMember Approval { get; } = approval;
        internal string Path => File.Scope.Destination;
        internal WriteFileState ExpectedPublished => File.Archived! with { Identity = File.Current!.Identity };
        internal string? OriginalCopy { get; set; }
        internal string? LiveCopy { get; set; }
        internal string? DesiredCopy { get; set; }
        internal WriteFileState? OriginalState { get; set; }
        internal WriteFileState? LiveState { get; set; }
        internal WriteFileState? DesiredState { get; set; }
        internal LivePartState? OriginalModel { get; set; }
        internal LivePartState? DesiredModel { get; set; }
        internal bool PutBack { get; set; }
        internal string? RecoveryError { get; set; }

        public void Dispose()
        {
            OriginalModel?.Dispose();
            DesiredModel?.Dispose();
        }
    }
}
