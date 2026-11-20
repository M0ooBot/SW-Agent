using System.Text.Json.Nodes;
using SwAgent.Core;
using SwAgent.Core.Ipc;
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
        using var current = output.Find(target.FileName) is null ? null : output.Open(target.FileName);
        ClosedStepAct.RequireOutputTree(target.OutputFolder, target.FileName, current is not null);
        if (archive is null && current is null)
            throw new IOException("The STEP destination is already absent, so there is nothing to restore.");
        var bytes = checked((current?.State.Length ?? 0) + (archive?.State.Length ?? 0));
        if (output.Identity.Volume != previous.Identity.Volume ||
            bytes > new DriveInfo(Path.GetPathRoot(previousPath)!).AvailableFreeSpace / 2)
            throw new IOException("The STEP restore requires enough space for its private backups on the same volume.");
        cancel.ThrowIfCancellationRequested();
        var plan = new StepRestorePlan(target.Instance, target.ChangeId, target.OutputFolder, target.OutputIdentity,
            target.FileName, State(current), State(archive));
        var inputs = new StepRestoreInputs(plan, archive is null ? null : Path.Combine(previousPath, StepOutputChange.BackupLeaf),
            current?.State != prior.Staged);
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
