using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Uses the same single-file transaction for each member of an approved native batch restore.</summary>
internal static class ClosedFileSetRestore
{
    internal static JsonObject Inspect(WriteRecoveryRequest request, AttachedInstance instance, DataRoot data, CancellationToken cancel,
        LoadedPreview? loaded = null)
    {
        var batch = request.NativeBatch!;
        using var previous = ClosedFileSetRecovery.OpenGroup(data, request.ChangeId);
        if (request.LoadedPrior is not null && loaded is null)
            throw new IOException("The retained group requires a fresh approved loaded-assembly restore on its exact open parent.");
        var entries = request.LoadedPrior is null ? ReadEntries(previous, request.ChangeId, batch.PlanHash, batch.Files) : null;
        var files = new List<WriteNativeRestoreFile>(batch.Files.Count);
        var changes = new JsonArray();
        long bytes = 0;
        for (var i = 0; i < batch.Files.Count; i++)
        {
            var target = ClosedFileSetRecovery.FromWire(batch.Files[i]);
            if (loaded is null)
                CheckOwnership(target, request.Instance, instance, data, cancel);
            using var output = OutputDirectory.Pin(target.Parent, target.Identity);
            using var history = entries is null ? null : ClosedFileSetRecovery.PinItem(previous, i, entries[i].BackupIdentity);
            var prior = history is null ? null : new StepOutputChange(output, history, target.Leaf).Read();
            if (prior is not null && prior.ChangeId != request.ChangeId)
                throw new IOException($"The backup for '{target.Path}' belongs to another change.");
            using var archive = prior is null ? null : StepOutputChange.OpenArchive(prior, history!, allowInterrupted: true);
            var archivePath = archive is not null
                ? Path.Combine(history!.Path, StepOutputChange.StorageLeaf(StepOutputChange.BackupLeaf, target.Leaf))
                : null;
            var archived = State(archive);
            if (request.LoadedPrior is { } loadedPrior)
            {
                var priorFile = i == 0 ? loadedPrior.First : loadedPrior.Second;
                archivePath = Path.Combine(previous.Path, $"original-{i}{Path.GetExtension(target.Path)}");
                archived = LivePartWritePreflight.ReadFile(archivePath);
                if (archived.Length != priorFile.Current!.Length || archived.Sha256 != priorFile.Current.Sha256)
                    throw new IOException($"The retained original for '{target.Path}' differs from the earlier approved bytes.");
            }
            var currentIdentity = output.Find(target.Leaf);
            if (loaded is null && currentIdentity is not null)
                WritePreflight.RequireClosedIndependentPart((ISldWorks)instance.App, target.Path);
            using var current = loaded is not null || currentIdentity is null ? null : output.OpenForBackup(target.Leaf);
            var state = loaded is null || currentIdentity is null ? State(current) : LivePartWritePreflight.ReadFile(target.Path);
            if ((state is null ? (FileObjectIdentity?)null : ClosedStepAct.Identity(state.Identity)) != currentIdentity)
                throw new IOException($"The current or archived bytes of '{target.Path}' could not be established.");
            files.Add(new(batch.Files[i], state, archived));
            changes.Add(new JsonObject
            {
                ["destination"] = target.Path,
                ["hasLaterWrite"] = state != (prior?.Staged is { } staged
                    ? new WriteFileState(StepOutputInventory.Wire(staged.Identity), staged.Length, staged.Sha256) : null),
                ["archive"] = archivePath,
            });
            bytes = checked(bytes + (state?.Length ?? 0) + (archived?.Length ?? 0));
        }
        var first = files[0];
        WritePreflight.RequireBackupCapability(data, ClosedStepAct.Identity(first.Scope.OutputIdentity), bytes);
        var plan = new StepRestorePlan(request.Instance, request.ChangeId, first.Scope.OutputFolder, first.Scope.OutputIdentity,
            first.Scope.FileName, first.Current, first.Archived, NativePart: true, NativeBatch: new(batch.PlanHash, files));
        if (loaded is { } preview)
        {
            if (files is not [var one, var two] || changes[0]!["archive"]?.GetValue<string>() is not { } oneArchive ||
                changes[1]!["archive"]?.GetValue<string>() is not { } twoArchive ||
                request.LoadedPrior is { } priorLoaded && priorLoaded.Parent != preview.ParentPath)
                throw new IOException("The in-place assembly route requires two independently archived existing parts.");
            plan = plan with { LoadedAssembly = LoadedAssemblyRestoreEvidence.Capture(instance, preview.ParentPath,
                one, two, oneArchive, twoArchive, preview.Verification, preview.Hidden, preview.Token, cancel, request.LoadedPrior,
                preview.CleanParentProbe),
                LoadedPrior = request.LoadedPrior };
        }
        var inputs = new StepRestoreInputs(plan, changes[0]!["archive"]?.GetValue<string>(),
            changes.Any(row => row!["hasLaterWrite"]!.GetValue<bool>()));
        return new JsonObject
        {
            ["summary"] = loaded is null ? "Inspected all closed parts and their retained backups." :
                "Observed the protected parent and verified both loaded parts against independent native copies.",
            ["stepRestoreInputs"] = inputs.ToJson(),
            ["nativeRestoreItems"] = changes,
        };
    }

    internal sealed record LoadedPreview(string ParentPath, OutputDirectory Verification, HiddenDoc<ModelDoc2> Hidden, Guid Token,
        bool CleanParentProbe = false);

    internal static string? LoadedParent(WriteRecoveryRequest request, AttachedInstance instance, CancellationToken cancel)
    {
        if (request.NativeBatch?.Files is not [var first, var second])
            return null;
        var app = (ISldWorks)instance.App;
        var observed = WriteOwnership.Capture(instance, cancel);
        var classified = DocumentWritePreflight.Classify([first.Destination, second.Destination],
            instance.Pid, observed.Instances, observed.Problems);
        if (classified.All(child => child.State == DocumentWritePreflight.State.Closed))
            return null;
        var session = observed.Instances.Single(item => item.Pid == instance.Pid);
        var referring = DocumentWritePreflight.DescribeReferencingDocuments(classified, session);
        var active = app.ActiveDoc;
        try
        {
            if (active is ModelDoc2 model && model is AssemblyDoc && model.Visible && model.GetPathName() is { Length: > 0 } path)
                return path;
        }
        finally { ComObjects.Release(active); }
        throw new IOException($"No verified in-place restore is available without the active owning assembly. Referencing parents kept open: {string.Join(", ", referring)}.");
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
