using System.Text.Json.Nodes;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>
/// Undo of a live edit at recovery level <c>disk-backup</c> (SPEC/11 §6.5): the live edit's backup of the saved file is put back,
/// only while every SolidWorks session has the part closed, so no unsaved live state is discarded. The file it replaces is archived
/// in the restore's own backup folder first, and the new bytes arrive by a same-volume rename, never a partial write.
/// </summary>
internal static class AgentDiskRestore
{
    /// <summary>Observes the restore: the part closed everywhere, the backup's bytes, and the file it would replace.</summary>
    /// <param name="request">The request.</param>
    /// <param name="instance">The attached SolidWorks.</param>
    /// <param name="data">SW-Agent's data root.</param>
    /// <param name="cancel">Cancels the inspection.</param>
    /// <returns>The plan.</returns>
    internal static AgentDiskRestorePlan Inspect(AgentDiskRestoreRequest request, AttachedInstance instance, DataRoot data, CancellationToken cancel)
    {
        if (request.Instance != new InstanceRef(instance.Pid, instance.Started))
            throw new IOException("The SolidWorks instance changed. Discover the new attachment first.");
        var target = request.Target;
        if (!PathIdentity.Comparer.Equals(target, WritePreflight.ResolveDeclaredPath(target, "Restored part")))
            throw SafetyRules.Attach(new IOException("The part's canonical path could not be established."), SafetyRules.FloorPathIdentity);
        var dataRoot = WritePreflight.Resolve(data.Root);
        if (WritePreflight.Contains(dataRoot, target) ||
            !PathIdentity.Comparer.Equals(Path.GetDirectoryName(request.Backup), Path.Combine(data.BackupsDir, request.PriorChangeId)))
            throw SafetyRules.Attach(new IOException("The restore must write the user's part from the live edit's own backup."), SafetyRules.FloorPrivateDataRoot);
        RequireClosed(target, instance, cancel);
        var backup = LivePartWritePreflight.ReadFile(request.Backup);
        if (backup.Length != request.BackupLength || !string.Equals(backup.Sha256, request.BackupSha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The live edit's disk backup no longer holds the saved file it backed up.");
        var current = LivePartWritePreflight.ReadFile(target);
        var folder = StepOutputInventory.Wire(FileObjectIdentity.ReadDirectory(Path.GetDirectoryName(target)!));
        WritePreflight.RequireBackupCapability(data, ClosedStepAct.Identity(folder), checked(current.Length + backup.Length * 2));
        return new(request, current, folder);
    }

    /// <summary>Archives the current file and puts the backup back, then verifies the bytes.</summary>
    /// <param name="act">The approved dispatch.</param>
    /// <param name="instance">The attached SolidWorks.</param>
    /// <param name="data">SW-Agent's data root.</param>
    /// <param name="boundary">Advances the durable change.</param>
    /// <param name="report">Reports findings.</param>
    /// <param name="cancel">Cancels before the act.</param>
    /// <returns>The receipt.</returns>
    internal static JsonObject Restore(AgentDiskRestoreActRequest act, AttachedInstance instance, DataRoot data, Action<ChangeBoundary> boundary,
        Action<JobFinding> report, CancellationToken cancel)
    {
        var plan = act.Plan;
        var request = plan.Request;
        if (Inspect(request, instance, data, cancel) != plan)
            throw SafetyRules.Attach(new IOException("The part or its backup changed after the restore was approved. Submit it again."),
                SafetyRules.PlumbingScopeDrift);
        var target = request.Target;
        var folder = Path.GetDirectoryName(target)!;
        using var work = ClosedStepAct.NewBackupDirectory(data, act.ChangeId);
        var replaced = Path.Combine(work.Path, "replaced-" + Path.GetFileName(target));
        ClosedPartSnapshot.Copy(target, replaced);
        var archived = LivePartWritePreflight.ReadFile(replaced);
        if (archived.Length != plan.Current.Length || archived.Sha256 != plan.Current.Sha256)
            throw new IOException("The replaced saved file could not be archived.");
        report(new("backupRetained", replaced, "The saved file the restore replaces was copied and verified."));
        var staged = Path.Combine(folder, "~swagent-restore-" + Guid.NewGuid().ToString("N") + Path.GetExtension(target));
        boundary(ChangeBoundary.Acting);
        try
        {
            ClosedPartSnapshot.Copy(request.Backup, staged);
            var copy = LivePartWritePreflight.ReadFile(staged);
            if (copy.Length != request.BackupLength || !string.Equals(copy.Sha256, request.BackupSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The staged restore does not hold the backup's bytes.");
            if (LivePartWritePreflight.ReadFile(target) != plan.Current)
                throw new IOException("The saved file changed while the restore was staged. Nothing was replaced.");
            RequireClosed(target, instance, CancellationToken.None);
            File.Move(staged, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(staged))
                File.Delete(staged);
        }
        boundary(ChangeBoundary.Verifying);
        var restored = LivePartWritePreflight.ReadFile(target);
        if (restored.Length != request.BackupLength || !string.Equals(restored.Sha256, request.BackupSha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The restored saved file does not hold the backup's bytes.");
        RequireClosed(target, instance, CancellationToken.None);
        return new JsonObject
        {
            ["summary"] = "Restored the part's saved file from the live edit's disk backup while it was closed, after archiving the file it replaced.",
            ["stage"] = "verified",
            ["changeId"] = act.ChangeId,
            ["planHash"] = act.PlanHash,
            ["route"] = AgentDiskRestoreRequest.Route,
            ["restored"] = target,
            ["sha256"] = restored.Sha256,
            ["replacedArchive"] = replaced,
            ["backupDir"] = work.Path,
        };
    }

    // Every SolidWorks session must have the part closed: a loaded or open model would keep its live state over the restored file.
    private static void RequireClosed(string target, AttachedInstance instance, CancellationToken cancel)
    {
        var ownership = WriteOwnership.Capture(instance, cancel);
        var scope = DocumentWritePreflight.Classify([target], instance.Pid, ownership.Instances, ownership.Problems).Single();
        RequireClosedScope(scope.State, scope.Display, ownership.Problems);
    }

    /// <summary>
    /// Refuses a restore unless the part is closed in every SolidWorks session and every session could be inspected: open, loaded by an
    /// assembly, hidden, in another session, or uninspectable all refuse with <c>scope.restore-target-open</c> and the next step.
    /// </summary>
    /// <param name="state">How the part is held across the SolidWorks sessions.</param>
    /// <param name="display">The observation, in words.</param>
    /// <param name="problems">Sessions that could not be inspected.</param>
    internal static void RequireClosedScope(DocumentWritePreflight.State state, string display, IReadOnlyCollection<string> problems)
    {
        if (state != DocumentWritePreflight.State.Closed || problems.Count != 0)
            throw SafetyRules.MarkNoRelaxedPath(SafetyRules.Attach(new IOException(
                $"A disk backup is restored only while the part is closed in every SolidWorks session. Observed {display}" +
                (problems.Count == 0 ? ". " : $"; not every session could be inspected ({string.Join(" ", problems)}). ") +
                "Next step: save or close the part and every assembly that loads it, in every SolidWorks session, then call sw_undo_change again."),
                SafetyRules.ScopeRestoreTargetOpen));
    }
}
