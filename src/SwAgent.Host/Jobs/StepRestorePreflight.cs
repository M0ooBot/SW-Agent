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
        ClosedStepAct.RecheckOwnership(target.Instance, [], target.OutputFolder, instance, data, verifyClosedDependencies: true, cancel);
        var previousPath = Path.Combine(data.BackupsDir, target.ChangeId);
        using var output = OutputDirectory.Pin(target.OutputFolder, ClosedStepAct.Identity(target.OutputIdentity));
        using var previous = OutputDirectory.Pin(previousPath, FileObjectIdentity.ReadDirectory(previousPath));
        var prior = new StepOutputChange(output, previous, target.FileName).Read();
        if (prior.ChangeId != target.ChangeId)
            throw new IOException("The prior STEP publication has a different change ID.");
        using var archive = StepOutputChange.OpenArchive(prior, previous);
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
            target.FileName, current, State(archive), tree);
        var inputs = new StepRestoreInputs(plan, archive is null ? null : Path.Combine(previousPath, StepOutputChange.BackupLeaf),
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
