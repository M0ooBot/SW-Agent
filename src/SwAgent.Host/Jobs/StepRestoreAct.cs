using System.Text.Json.Nodes;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Worker action for a confirmed restore of one published STEP output.</summary>
internal static class StepRestoreAct
{
    internal static JsonObject Run(WriteRestoreRequest request, AttachedInstance instance, DataRoot data,
        Action<ChangeBoundary> acknowledge, Action<JobFinding> reportFinding, CancellationToken cancel)
    {
        var plan = request.Plan;
        ClosedStepAct.RecheckOwnership(plan.Instance, [], plan.OutputFolder, instance, data, verifyClosedDependencies: false, cancel);
        if (plan.OutputTree is null)
            ClosedStepAct.RequireOutputTree(plan.OutputFolder, plan.FileName, plan.Current is not null);
        var previousDirectory = Path.Combine(data.BackupsDir, plan.PriorChangeId);
        using var backup = ClosedStepAct.NewBackupDirectory(data, request.ChangeId);
        var work = backup.Path;
        using var output = OutputDirectory.Pin(plan.OutputFolder, ClosedStepAct.Identity(plan.OutputIdentity));
        using var previous = OutputDirectory.Pin(previousDirectory, FileObjectIdentity.ReadDirectory(previousDirectory));
        var prior = new StepOutputChange(output, previous, plan.FileName).Read();
        var archive = plan.Archived is null ? null : new FileFingerprint(ClosedStepAct.Identity(plan.Archived.Identity),
            plan.Archived.Length, plan.Archived.Sha256.ToUpperInvariant());
        if (prior.ChangeId != plan.PriorChangeId ||
            prior.OriginalBackup != archive)
            throw new IOException("The approved restore plan no longer matches the previous verified change.");
        var bytes = checked((plan.OutputTree?.Sum(entry => entry.Length ?? 0) ?? plan.Current?.Length ?? 0) +
            (plan.Archived?.Length ?? 0));
        if (bytes > new DriveInfo(Path.GetPathRoot(work)!).AvailableFreeSpace / 2)
            throw new IOException("There is insufficient free space for verified restore backups.");
        using var tree = plan.OutputTree is null ? null : StepOutputBackup.Capture(output, backup, plan.FileName,
            new HashSet<FileObjectIdentity>(), plan.OutputTree, cancel);
        var transaction = new StepOutputChange(output, backup, plan.FileName);
        var manifest = transaction.StageRestore(request.ChangeId, prior, previous, ClosedStepAct.ExistingState(plan.Current), tree);
        cancel.ThrowIfCancellationRequested();
        CheckTree(plan.Current is not null, requireApproved: true, cancel);
        acknowledge(ChangeBoundary.Acting);
        manifest = transaction.Publish(manifest,
            () => CheckBeforePublication(plan.Current is not null),
            () => CheckBeforePublication(destinationPresent: false));
        acknowledge(ChangeBoundary.Verifying);
        manifest = transaction.Verify(manifest, () =>
        {
            tree?.VerifyArchive(CancellationToken.None);
            CheckTree(plan.Archived is not null, requireApproved: false, CancellationToken.None);
        });
        return transaction.Report(manifest);

        void CheckTree(bool present, bool requireApproved, CancellationToken token) =>
            StepOutputBackup.Check(tree, plan.OutputFolder, plan.FileName, present, requireApproved, reportFinding, token);

        void CheckBeforePublication(bool destinationPresent)
        {
            cancel.ThrowIfCancellationRequested();
            CheckTree(destinationPresent, requireApproved: true, cancel);
            ClosedStepAct.RecheckOwnership(plan.Instance, [], plan.OutputFolder, instance, data, verifyClosedDependencies: false, cancel);
            tree?.RequireCoverage(reportFinding, cancel);
            WritePreflight.RequireOnlyAttachedProcess(instance.Pid);
        }
    }

    internal static JsonObject Recover(WriteRecoveryRequest request, AttachedInstance instance, DataRoot data,
        CancellationToken cancel)
    {
        ClosedStepAct.RecheckOwnership(request.Instance, [], request.OutputFolder, instance, data, verifyClosedDependencies: false, cancel);
        var directory = Path.Combine(data.BackupsDir, request.ChangeId);
        using var output = OutputDirectory.Pin(request.OutputFolder, ClosedStepAct.Identity(request.OutputIdentity));
        using var work = OutputDirectory.Pin(directory, FileObjectIdentity.ReadDirectory(directory));
        var transaction = new StepOutputChange(output, work, request.FileName);
        var manifest = transaction.Read();
        if (manifest.ChangeId != request.ChangeId)
            throw new IOException("The output manifest belongs to another change.");
        cancel.ThrowIfCancellationRequested();
        if (manifest.Stage == OutputChangeStage.Verified)
            return transaction.Report(manifest);
        return transaction.Report(transaction.Recover(manifest));
    }
}
