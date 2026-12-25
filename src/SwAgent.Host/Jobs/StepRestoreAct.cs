using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Safety;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Worker action for a confirmed restore of one published STEP output.</summary>
internal static class StepRestoreAct
{
    private sealed class RecoveryOwnershipException(IOException inner) : IOException(inner.Message, inner);

    internal static JsonObject Run(WriteRestoreRequest request, AttachedInstance instance, DataRoot data,
        Action<ChangeBoundary> acknowledge, Action<JobFinding> reportFinding, CancellationToken cancel)
    {
        var plan = request.Plan;
        RequireRevision(instance, plan.ServiceOpenStep);
        ClosedStepAct.RecheckOwnership(plan.Instance, [], plan.OutputFolder, instance, data, verifyClosedDependencies: false, cancel);
        if (plan.OutputTree is null && !plan.NativePart)
            ClosedStepAct.RequireOutputTree(plan.OutputFolder, plan.FileName, plan.Current is not null);
        var previousDirectory = Path.Combine(data.BackupsDir, plan.PriorChangeId);
        using var backup = ClosedStepAct.NewBackupDirectory(data, request.ChangeId);
        var work = backup.Path;
        using var output = OutputDirectory.Pin(plan.OutputFolder, ClosedStepAct.Identity(plan.OutputIdentity));
        using var previous = OutputDirectory.Pin(previousDirectory, FileObjectIdentity.ReadDirectory(previousDirectory));
        var prior = new StepOutputChange(output, previous, plan.FileName).Read();
        var destination = Path.Combine(output.Path, plan.FileName);
        var archive = plan.Archived is null ? null : new FileFingerprint(ClosedStepAct.Identity(plan.Archived.Identity),
            plan.Archived.Length, plan.Archived.Sha256.ToUpperInvariant());
        if (prior.ChangeId != plan.PriorChangeId ||
            prior.OriginalBackup != archive)
            throw new IOException("The approved restore plan no longer matches the previous verified change.");
        var bytes = checked((plan.OutputTree?.Sum(entry => entry.Length ?? 0) ?? plan.Current?.Length ?? 0) +
            (plan.Archived?.Length ?? 0) + (plan.NativeClosure?.Members.Skip(1).Sum(member => member.State.Length) ?? 0));
        if (bytes > new DriveInfo(Path.GetPathRoot(work)!).AvailableFreeSpace / 2)
            throw new IOException("There is insufficient free space for verified restore backups.");
        using var tree = plan.OutputTree is null ? null : StepOutputBackup.Capture(output, backup, plan.FileName,
            new HashSet<FileObjectIdentity>(), plan.OutputTree, cancel);
        using var closure = NativeClosureRestoreGuard.Start(plan.NativeClosure, cancel);
        closure?.BackUp(backup, cancel);
        var transaction = new StepOutputChange(output, backup, plan.FileName);
        var manifest = transaction.StageRestore(request.ChangeId, prior, previous, ClosedStepAct.ExistingState(plan.Current), tree);
        closure?.Verify(instance, Path.Combine(work, StepOutputChange.StorageLeaf(StepOutputChange.StagedLeaf, plan.FileName)), cancel);
        if (plan.Current is not null)
            closure?.Verify(instance, destination, cancel);
        cancel.ThrowIfCancellationRequested();
        CheckTree(plan.Current is not null, requireApproved: true, cancel);
        acknowledge(ChangeBoundary.Acting);
        manifest = transaction.Publish(manifest,
            () => CheckBeforePublication(plan.Current is not null),
            () => CheckBeforePublication(destinationPresent: false));
        acknowledge(ChangeBoundary.Verifying);
        if (plan.Archived is not null)
            closure?.Verify(instance, destination, CancellationToken.None);
        manifest = transaction.Verify(manifest, () =>
        {
            tree?.VerifyArchive(CancellationToken.None);
            CheckTree(plan.Archived is not null, requireApproved: false, CancellationToken.None);
        });
        var report = transaction.Report(manifest);
        if (plan.NativePart || plan.NativeOutput)
            report["summary"] = "Verified the native part restore from backup.";
        ClosedStepAct.AddPackageProvenance(report, plan.Package, request.PlanHash);
        if (closure is not null)
        {
            report["nativeClosure"] = closure.Report();
            report["planHash"] = request.PlanHash;
        }
        return report;

        void CheckTree(bool present, bool requireApproved, CancellationToken token)
        {
            if (plan.NativePart)
            {
                if ((output.Find(plan.FileName) is not null) != present)
                    throw new IOException("The selected native part's presence changed during restore.");
                closure?.Verify(instance, null, token);
                return;
            }
            StepOutputBackup.Check(tree, plan.OutputFolder, plan.FileName, present, requireApproved, reportFinding, token);
        }

        void CheckBeforePublication(bool destinationPresent)
        {
            cancel.ThrowIfCancellationRequested();
            CheckTree(destinationPresent, requireApproved: true, cancel);
            tree?.RequireCoverage(reportFinding, cancel);
            ClosedStepAct.RecheckOwnership(plan.Instance, [], plan.OutputFolder, instance, data, verifyClosedDependencies: false, cancel);
        }
    }

    internal static void RequireRevision(AttachedInstance instance, ServiceOpenStepProvenance? service,
        string capability = WriteCapabilities.ClosedStepRestore)
    {
        var revision = ((SolidWorks.Interop.sldworks.ISldWorks)instance.App).RevisionNumber();
        if (StepRevisionQualification.RestoreRefusal(revision, capability, service) is { } refusal)
            throw SafetyRules.Attach(new IOException(refusal), StepRevisionQualification.RestoreRule(revision, capability, service)!);
    }

    internal static JsonObject Recover(WriteRecoveryRequest request, AttachedInstance instance, DataRoot data,
        CancellationToken cancel)
    {
        RequireRevision(instance, request.ServiceOpenStep, WriteCapabilities.ClosedStepRecovery);
        NativeClosureRestoreGuard? closure = null;
        try
        {
            return Replay(request, data, () => closure = NativeClosureRestoreGuard.Start(request.NativeClosure, cancel),
                CheckOwnership, CheckClosureDestination, cancel);
        }
        finally
        {
            closure?.Dispose();
        }

        void CheckOwnership()
        {
            cancel.ThrowIfCancellationRequested();
            try
            {
                ClosedStepAct.RecheckOwnership(request.Instance, [], request.OutputFolder, instance, data,
                    verifyClosedDependencies: false, cancel);
                closure?.Verify(instance, null, cancel);
            }
            catch (IOException error) when (error is not WritePreflight.BusyException &&
                (error.HResult & 0xffff) is not (32 or 33))
            {
                throw new RecoveryOwnershipException(error);
            }
        }

        void CheckClosureDestination()
        {
            if (closure is null)
                return;
            var destination = Path.Combine(request.OutputFolder, request.FileName);
            try { closure.Verify(instance, File.Exists(destination) ? destination : null, cancel); }
            catch (IOException error) { throw new RecoveryOwnershipException(error); }
        }
    }

    /// <summary>The disk part of <see cref="Recover"/>; what it asks SolidWorks comes in as the three actions.</summary>
    internal static JsonObject Replay(WriteRecoveryRequest request, DataRoot data, Action start, Action checkOwnership,
        Action checkDestination, CancellationToken cancel)
    {
        var directory = Path.Combine(data.BackupsDir, request.ChangeId);
        OutputDirectory? output = null;
        OutputDirectory? work = null;
        var replayStarted = false;
        var nothingPublished = false;
        try
        {
            start();
            // Who holds the output folder matters only where something is to be moved. A change that failed before it moved anything
            // has nothing to recover, whatever cannot be inspected: the files are read first.
            (nothingPublished, var unreadable) = Untouched(request, directory);
            if (!nothingPublished)
                checkOwnership();
            unreadable?.Throw();
            output = OutputDirectory.Pin(request.OutputFolder, ClosedStepAct.Identity(request.OutputIdentity));
            work = OutputDirectory.Pin(directory, FileObjectIdentity.ReadDirectory(directory));
            var transaction = new StepOutputChange(output, work, request.FileName);
            var manifest = transaction.Read();
            if (manifest.ChangeId != request.ChangeId)
                throw new IOException("The output manifest belongs to another change.");
            cancel.ThrowIfCancellationRequested();
            if (manifest.Stage == OutputChangeStage.Verified)
            {
                checkDestination();
                return transaction.Report(manifest);
            }
            // A recovery that finished before only reads the file, so one that cannot read it now may be asked again.
            replayStarted = manifest.Stage != OutputChangeStage.Restored;
            var recovered = transaction.Recover(manifest, checkOwnership);
            if (recovered.Stage == OutputChangeStage.Restored)
                checkDestination();
            var outcome = transaction.Report(recovered);
            if (nothingPublished && recovered.Stage == OutputChangeStage.Restored)
                outcome["nothingPublished"] = true;
            if (manifest.Stage == OutputChangeStage.Restored && recovered.Stage == OutputChangeStage.Conflict)
                outcome["detail"] = "A later writer changed the previously restored path.";
            return outcome;
        }
        catch (Exception error) when (error is RecoveryOwnershipException or WritePreflight.BusyException ||
            (!replayStarted && error is (IOException or Win32Exception or UnauthorizedAccessException or JsonException)))
        {
            var retryable = error switch
            {
                WritePreflight.BusyException => true,
                Win32Exception native => native.NativeErrorCode is 32 or 33,
                IOException io => (io.HResult & 0xffff) is 32 or 33,
                _ => false,
            };
            var report = new JsonObject
            {
                ["stage"] = retryable ? "retryable" : "conflict",
                ["destination"] = Path.Combine(request.OutputFolder, request.FileName),
                ["backupDir"] = directory,
                ["detail"] = error.Message,
            };
            if (output is not null)
                Observe(report, output, request.FileName, "destinationState");
            if (work is not null && replayStarted)
                Observe(report, work, StepOutputChange.StorageLeaf(StepOutputChange.RecoveredLeaf, request.FileName), "quarantineState");
            return report;
        }
        finally
        {
            work?.Dispose();
            output?.Dispose();
        }
    }

    // Whether the change stopped before it moved a file, read from the manifest and the destination alone: the manifest is at a
    // stage before any move, and the destination is still the original, or still vacant. A failure to read them is returned, to be
    // thrown after the ownership check as before.
    private static (bool Untouched, ExceptionDispatchInfo? Unreadable) Untouched(WriteRecoveryRequest request, string directory)
    {
        if (request.NativeClosure is not null)
            return (false, null);
        try
        {
            using var output = OutputDirectory.Pin(request.OutputFolder, ClosedStepAct.Identity(request.OutputIdentity));
            using var work = OutputDirectory.Pin(directory, FileObjectIdentity.ReadDirectory(directory));
            var manifest = new StepOutputChange(output, work, request.FileName).Read();
            if (manifest.ChangeId != request.ChangeId || manifest.Stage is not (OutputChangeStage.BackedUp or OutputChangeStage.Staged))
                return (false, null);
            // At Staged, a new file may already have been renamed into place, and moved away again since, before the manifest could
            // say so: only the prepared file still lying in the work folder shows that it never left.
            if (manifest.Stage == OutputChangeStage.Staged && manifest.Staged is { } prepared)
            {
                var leaf = StepOutputChange.StorageLeaf(StepOutputChange.StagedLeaf, request.FileName);
                if (work.Find(leaf) != prepared.Identity)
                    return (false, null);
                using var waiting = work.Open(leaf);
                if (waiting.State != prepared)
                    return (false, null);
            }
            var occupant = output.Find(request.FileName);
            if (manifest.Original is not { } original)
                return (occupant is null, null);
            if (occupant != original.Identity)
                return (false, null);
            using var existing = output.Open(request.FileName);
            return (existing.State == original, null);
        }
        catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException or JsonException)
        {
            return (false, ExceptionDispatchInfo.Capture(error));
        }
    }

    private static void Observe(JsonObject report, OutputDirectory directory, string leaf, string field)
    {
        var observed = new JsonObject { ["path"] = Path.Combine(directory.Path, leaf) };
        report[field] = observed;
        try
        {
            if (directory.Find(leaf) is { } identity)
            {
                observed["state"] = "present";
                observed["identity"] = new JsonObject
                {
                    ["volume"] = identity.Volume,
                    ["low"] = identity.Low,
                    ["high"] = identity.High,
                };
            }
            else
                observed["state"] = "absent";
        }
        catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException)
        {
            observed["state"] = "unverified";
            observed["detail"] = error.Message;
        }
    }
}
