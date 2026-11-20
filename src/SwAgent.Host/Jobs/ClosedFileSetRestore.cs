using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Host.Connection;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Uses the same single-file transaction for each member of an approved native batch restore.</summary>
internal static class ClosedFileSetRestore
{
    internal static JsonObject Inspect(WriteRecoveryRequest request, AttachedInstance instance, DataRoot data, CancellationToken cancel)
    {
        var batch = request.NativeBatch!;
        using var previous = ClosedFileSetRecovery.OpenGroup(data, request.ChangeId);
        var entries = ReadEntries(previous, request.ChangeId, batch.PlanHash, batch.Files);
        var files = new List<WriteNativeRestoreFile>(entries.Count);
        var changes = new JsonArray();
        long bytes = 0;
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var target = entry.Target;
            CheckOwnership(target, request.Instance, instance, data, cancel);
            using var output = OutputDirectory.Pin(target.Parent, target.Identity);
            using var history = ClosedFileSetRecovery.PinItem(previous, i, entry.BackupIdentity);
            var prior = new StepOutputChange(output, history, target.Leaf).Read();
            if (prior.ChangeId != request.ChangeId)
                throw new IOException($"The backup for '{target.Path}' belongs to another change.");
            using var archive = StepOutputChange.OpenArchive(prior, history, allowInterrupted: true);
            var currentIdentity = output.Find(target.Leaf);
            if (currentIdentity is not null)
                WritePreflight.RequireClosedIndependentPart((ISldWorks)instance.App, target.Path);
            using var current = currentIdentity is null ? null : output.OpenForBackup(target.Leaf);
            if (current?.State.Identity != currentIdentity)
                throw new IOException($"The current or archived bytes of '{target.Path}' could not be established.");
            files.Add(new(batch.Files[i], State(current), State(archive)));
            changes.Add(new JsonObject
            {
                ["destination"] = target.Path,
                ["hasLaterWrite"] = current?.State != prior.Staged,
                ["archive"] = archive is null ? null : Path.Combine(history.Path,
                    StepOutputChange.StorageLeaf(StepOutputChange.BackupLeaf, target.Leaf)),
            });
            bytes = checked(bytes + (current?.State.Length ?? 0) + (archive?.State.Length ?? 0));
        }
        var first = files[0];
        WritePreflight.RequireBackupCapability(data, ClosedStepAct.Identity(first.Scope.OutputIdentity), bytes);
        var plan = new StepRestorePlan(request.Instance, request.ChangeId, first.Scope.OutputFolder, first.Scope.OutputIdentity,
            first.Scope.FileName, first.Current, first.Archived, NativePart: true, NativeBatch: new(batch.PlanHash, files));
        var inputs = new StepRestoreInputs(plan, changes[0]!["archive"]?.GetValue<string>(),
            changes.Any(row => row!["hasLaterWrite"]!.GetValue<bool>()));
        return new JsonObject
        {
            ["summary"] = "Inspected all closed parts and their retained backups.",
            ["stepRestoreInputs"] = inputs.ToJson(),
            ["nativeRestoreItems"] = changes,
        };
    }

    internal static JsonObject Run(WriteRestoreRequest request, AttachedInstance instance, DataRoot data,
        Action<ChangeBoundary> acknowledge, CancellationToken cancel)
    {
        var plan = request.Plan;
        var batch = plan.NativeBatch!;
        var scopes = batch.Files.Select(file => file.Scope).ToArray();
        var approval = new WriteRecoveryRequest(plan.PriorChangeId, plan.Instance, plan.OutputFolder, plan.OutputIdentity,
            plan.FileName, NativePart: true, NativeBatch: new(batch.PriorPlanHash, scopes));
        var check = StepRestoreInputs.Read(Inspect(approval, instance, data, cancel)["stepRestoreInputs"]!).Plan;
        if (check.NativeBatch is not { } current || !current.Files.SequenceEqual(batch.Files))
            throw new IOException("The native file set changed after restore approval.");
        using var previous = ClosedFileSetRecovery.OpenGroup(data, plan.PriorChangeId);
        var entries = ReadEntries(previous, plan.PriorChangeId, batch.PriorPlanHash, scopes);
        using var group = ClosedStepAct.NewBackupDirectory(data, request.ChangeId);
        var prepared = new List<PendingRestore>(entries.Count);
        try
        {
            for (var i = 0; i < entries.Count; i++)
                prepared.Add(BackUp(request.ChangeId, plan.PriorChangeId, group, previous, i, entries[i], batch.Files[i]));
            ClosedFileSetRecovery.Commit(group, request.ChangeId, request.PlanHash, prepared.Select(item => item.Entry).ToArray());
            foreach (var item in prepared)
                CheckOwnership(item.Entry.Target, plan.Instance, instance, data, cancel);
            acknowledge(ChangeBoundary.Acting);
            foreach (var item in prepared)
            {
                item.Publish(() => CheckOwnership(item.Entry.Target, plan.Instance, instance, data, cancel));
            }
            acknowledge(ChangeBoundary.Verifying);
            var results = new JsonArray();
            foreach (var item in prepared)
                results.Add(item.Verify(() => CheckOwnership(item.Entry.Target, plan.Instance, instance, data, CancellationToken.None)));
            ClosedFileSetRecovery.VerifyPublishedSet(prepared.Select(item => (item.Entry.Target, item.Published)).ToArray());
            return new JsonObject
            {
                ["summary"] = "Verified every native part restore from backup.",
                ["changeId"] = request.ChangeId,
                ["stage"] = "verified",
                ["planHash"] = request.PlanHash,
                ["backupDir"] = group.Path,
                ["items"] = results,
            };
        }
        finally
        {
            for (var i = prepared.Count - 1; i >= 0; i--)
                prepared[i].Dispose();
        }
    }

    internal static JsonObject Recover(WriteRecoveryRequest request, AttachedInstance instance, DataRoot data, CancellationToken cancel,
        Action<ClosedFileSetRecovery.Target>? checkpoint = null)
    {
        var batch = request.NativeBatch!;
        using var group = ClosedFileSetRecovery.OpenGroup(data, request.ChangeId);
        return ClosedFileSetRecovery.Recover(group, request.ChangeId, batch.PlanHash,
            batch.Files.Select(ClosedFileSetRecovery.FromWire).ToArray(),
            target =>
            {
                CheckOwnership(target, request.Instance, instance, data, cancel);
                checkpoint?.Invoke(target);
            }, cancel);
    }

    private static IReadOnlyList<ClosedFileSetRecovery.Entry> ReadEntries(OutputDirectory previous, string id, string planHash,
        IReadOnlyList<WriteNativeFile> scopes) =>
        ClosedFileSetRecovery.Read(previous, id, planHash, scopes.Select(ClosedFileSetRecovery.FromWire).ToArray());

    private static void CheckOwnership(ClosedFileSetRecovery.Target target, InstanceRef generation,
        AttachedInstance instance, DataRoot data, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        ClosedStepAct.RecheckOwnership(generation, [], target.Parent, instance, data, verifyClosedDependencies: false, cancel);
    }

    private static PendingRestore BackUp(string id, string priorId, OutputDirectory group, OutputDirectory previous,
        int index, ClosedFileSetRecovery.Entry entry, WriteNativeRestoreFile approved)
    {
        var output = OutputDirectory.Pin(entry.Target.Parent, entry.Target.Identity);
        OutputDirectory? work = null;
        try
        {
            using var history = ClosedFileSetRecovery.PinItem(previous, index, entry.BackupIdentity);
            var prior = new StepOutputChange(output, history, entry.Target.Leaf).Read();
            if (prior.ChangeId != priorId)
                throw new IOException($"The restore archive for '{entry.Target.Path}' did not match the approved change.");
            var archive = approved.Archived is { } a ? new SwAgent.Host.Documents.FileFingerprint(ClosedStepAct.Identity(a.Identity),
                a.Length, a.Sha256.ToUpperInvariant()) : null;
            if (prior.OriginalBackup != archive)
                throw new IOException($"The restore archive for '{entry.Target.Path}' changed after approval.");
            work = group.CreateChild(ClosedFileSetRecovery.BackupLeaf(index));
            var change = new StepOutputChange(output, work, entry.Target.Leaf);
            var manifest = change.StageRestore(id, prior, history, ClosedStepAct.ExistingState(approved.Current), allowInterrupted: true);
            using var staged = manifest.RemovesDestination ? null : work.OpenForBackup(
                StepOutputChange.StorageLeaf(StepOutputChange.StagedLeaf, entry.Target.Leaf));
            if (staged?.State.Length != approved.Archived?.Length ||
                !string.Equals(staged?.State.Sha256, approved.Archived?.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"The private restore stage for '{entry.Target.Path}' did not match the approved archive.");
            return new(output, work, entry.Target, change, manifest, staged?.State);
        }
        catch
        {
            work?.Dispose();
            output.Dispose();
            throw;
        }
    }

    private static WriteFileState? State(OutputDirectory.OutputFile? file) => file is null ? null :
        new(new(file.State.Identity.Volume, file.State.Identity.Low, file.State.Identity.High), file.State.Length, file.State.Sha256);

    private sealed class PendingRestore(OutputDirectory output, OutputDirectory work, ClosedFileSetRecovery.Target target,
        StepOutputChange change, StepOutputManifest backup, OutputFileState? staged) : IDisposable
    {
        private StepOutputManifest _manifest = backup;

        internal ClosedFileSetRecovery.Entry Entry => new(target, work.Identity);
        internal OutputFileState? Published => _manifest.Staged;

        internal void Publish(Action checkOwnership) =>
            _manifest = change.Publish(_manifest, checkOwnership, checkOwnership, staged);

        internal JsonObject Verify(Action checkOwnership)
        {
            _manifest = change.Verify(_manifest, checkOwnership);
            return change.Report(_manifest);
        }

        public void Dispose()
        {
            work.Dispose();
            output.Dispose();
        }
    }
}
