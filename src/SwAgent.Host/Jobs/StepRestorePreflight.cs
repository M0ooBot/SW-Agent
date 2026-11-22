using System.Text.Json.Nodes;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Connection;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal static class StepRestorePreflight
{
    internal static JsonObject Inspect(WriteRecoveryRequest target, AttachedInstance instance, DataRoot data, CancellationToken cancel)
    {
        if (target.ServiceRestorePriorChangeId is not null)
            throw new IOException("An interrupted linked restore can be recovered only through its own recorded change.");
        StepRestoreAct.RequireServiceRevision(instance, target.ServiceOpenStep);
        ClosedStepAct.RecheckOwnership(target.Instance, [], target.OutputFolder, instance, data, verifyClosedDependencies: true, cancel);
        var previousPath = Path.Combine(data.BackupsDir, target.ChangeId);
        using var output = OutputDirectory.Pin(target.OutputFolder, ClosedStepAct.Identity(target.OutputIdentity));
        using var previous = OutputDirectory.Pin(previousPath, FileObjectIdentity.ReadDirectory(previousPath));
        if (output.Find(target.FileName) is not null)
            WritePreflight.RequireFileAvailable(Path.Combine(output.Path, target.FileName));
        var prior = new StepOutputChange(output, previous, target.FileName).Read();
        if (prior.ChangeId != target.ChangeId)
            throw new IOException("The prior STEP publication has a different change ID.");
        var archivePath = Path.Combine(previousPath, StepOutputChange.StorageLeaf(StepOutputChange.BackupLeaf, target.FileName));
        using var closure = NativeClosureRestoreGuard.Start(target.NativeClosure, cancel);
        if (closure is not null)
        {
            closure.Verify(instance, archivePath, cancel);
            if (output.Find(target.FileName) is not null)
                closure.Verify(instance, Path.Combine(output.Path, target.FileName), cancel);
        }
        using var archive = StepOutputChange.OpenArchive(prior, previous);
        if (target.NativePart)
        {
            var currentIdentity = output.Find(target.FileName);
            using var pinnedCurrent = currentIdentity is null ? null : output.OpenForBackup(target.FileName);
            if (pinnedCurrent?.State.Identity != currentIdentity || archive is null)
                throw new IOException("The current part or the original native backup could not be established.");
            closure?.Verify(instance, null, cancel);
            WritePreflight.RequireBackupCapability(data, output.Identity,
                checked((pinnedCurrent?.State.Length ?? 0) + archive.State.Length +
                    (target.NativeClosure?.Members.Skip(1).Sum(member => member.State.Length) ?? 0)));
            var nativePlan = new StepRestorePlan(target.Instance, target.ChangeId, target.OutputFolder, target.OutputIdentity,
                target.FileName, State(pinnedCurrent), State(archive), NativePart: true, NativeClosure: target.NativeClosure);
            var nativeInputs = new StepRestoreInputs(nativePlan, archivePath,
                pinnedCurrent?.State != prior.Staged);
            return new JsonObject
            {
                ["summary"] = "Inspected the closed native part and its previous backup.",
                ["stepRestoreInputs"] = nativeInputs.ToJson(),
            };
        }
        var protectedFiles = new HashSet<FileObjectIdentity>();
        var inventory = WritePreflight.Inventory(output.Path, protectedFiles, cancel);
        var files = inventory.Where(entry => !entry.Directory).Select(entry => entry.Path).ToArray();
        using var observation = files.Length == 0 ? null : FileWriteObservation.Arm(files, cancel);
        observation?.CaptureBaseline(cancel);
        var tree = StepOutputInventory.Read(output, protectedFiles, cancel);
        var selected = tree.SingleOrDefault(entry => PathIdentity.Comparer.Equals(entry.RelativePath, target.FileName));
        if (selected is { IsDirectory: true })
            throw new IOException("The selected STEP destination is an existing directory.");
        var current = selected is null ? null : new WriteFileState(selected.Identity, selected.Length!.Value, selected.Sha256!);
        if (!WritePreflight.Inventory(output.Path, protectedFiles, cancel).SequenceEqual(inventory) ||
            observation?.Verify(cancel) is { Count: > 0 })
            throw new IOException("The output tree changed while it was inspected before restore.");
        if (archive is null && current is null)
            throw new IOException("The STEP destination is already absent, so there is nothing to restore.");
        var bytes = checked(tree.Sum(entry => entry.Length ?? 0) + (archive?.State.Length ?? 0));
        if (output.Identity.Volume != previous.Identity.Volume ||
            bytes > new DriveInfo(Path.GetPathRoot(previousPath)!).AvailableFreeSpace / 2)
            throw new IOException("The STEP restore requires enough space for its private backups on the same volume.");
        cancel.ThrowIfCancellationRequested();
        var plan = new StepRestorePlan(target.Instance, target.ChangeId, target.OutputFolder, target.OutputIdentity,
            target.FileName, current, State(archive), tree, NativeOutput: target.NativeOutput, ServiceOpenStep: target.ServiceOpenStep);
        var inputs = new StepRestoreInputs(plan, archive is null ? null : Path.Combine(previousPath, StepOutputChange.StorageLeaf(StepOutputChange.BackupLeaf, target.FileName)),
            ClosedStepAct.ExistingState(current) != prior.Staged);
        return new JsonObject
        {
            ["summary"] = "Inspected the current STEP output and its previous backup.",
            ["stepRestoreInputs"] = inputs.ToJson(),
        };
    }

    private static WriteFileState? State(OutputDirectory.OutputFile? file) => file is null ? null :
        new(new WriteFileIdentity(file.State.Identity.Volume, file.State.Identity.Low, file.State.Identity.High),
            file.State.Length, file.State.Sha256);
}
