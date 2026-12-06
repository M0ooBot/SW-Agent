using System.IO;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Tools;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;

namespace SwAgent.Bridge.Jobs;

// SPEC/11 §6.5: undo of a live edit kept at recovery level disk-backup. It restores the saved file from the live edit's backup only
// while the part is closed in every SolidWorks session (the worker checks), so no unsaved live state is discarded; the file it
// replaces is archived first. A reload of an open part, which would discard its live state, is not offered.
internal sealed partial class WriteAdmission
{
    // The restore scope of a completed live edit whose plan kept only the disk backup, or null for any other change.
    private AgentDiskRestoreRequest? DiskRestoreScope(ChangeRecord prior, InstanceRef instance)
    {
        if (AgentApproval(prior)?.Plan is not { Route: AgentWritePlan.LiveEdit, RecoveryLevel: RecoveryLevels.DiskBackup, Source: { Length: > 0 } source } plan ||
            prior.Report is not { } report || !prior.UndoAvailable || ReceiptText(report, "diskBackup") is not { } backup ||
            !PathIdentity.Comparer.Equals(Path.GetDirectoryName(backup), Path.Combine(backupsDirectory, prior.Id)) ||
            ParseEvidence<WriteFileState>(plan.Evidence["disk"]) is not { } original)
            return null;
        return new(instance, prior.Id, source, backup, original.Length, original.Sha256);
    }

    private PreparedWrite PrepareDiskRestore(RunningWrite running, AgentDiskRestoreRequest request, JsonObject observed)
    {
        var plan = AgentDiskRestorePlan.Read(observed[AgentDiskRestorePlan.Field] ?? observed["value"]?[AgentDiskRestorePlan.Field]);
        if (plan is null || plan.Request != request || plan.Current is null || plan.Folder is null)
            throw Refused("The disk backup restore preflight did not observe the requested part and backup.", SafetyRules.PlumbingPlanBinding);
        var nonce = Guid.NewGuid();
        var hash = plan.ComputeHash();
        var act = new AgentDiskRestoreActRequest(running.Id, running.Session.SessionId, nonce.ToString("N"), hash, plan);
        var payload = act.ToPayload();
        _ = AgentDiskRestoreActRequest.Parse(payload);
        var paths = new List<WriteApprovalPath>
        {
            new("Back up and replace the saved file", request.Target, plan.Current.Sha256),
            new("Restore from the live edit's disk backup", request.Backup, request.BackupSha256),
        };
        var display = Approval(running, "restore a saved part from its disk backup",
            $"Undo change {request.PriorChangeId}: put back the saved file it backed up. The part is closed in every SolidWorks session, " +
            "so no unsaved work is discarded. Any save of the part since that change is reverted too; the file it replaces is archived first " +
            "in this undo's backup folder.",
            "Restore", request.Target, null, paths, Path.GetDirectoryName(request.Target)!, hash);
        return new(AgentDiskRestoreActRequest.Tool, payload, nonce, hash, display);
    }

    private ToolResult FinishDiskRestore(RunningWrite running, ChangeRecord durable, ToolResult result)
    {
        var request = running.DiskRestore!;
        var receipt = result.ToJson();
        if (result.Ok && (durable.Stage != ChangeStage.Verifying || ReceiptText(receipt, "stage") != "verified" ||
            ReceiptText(receipt, "changeId") != running.Id || ReceiptText(receipt, "planHash") != running.Boundary?.PlanSha256 ||
            ReceiptText(receipt, "route") != AgentDiskRestoreRequest.Route ||
            !PathIdentity.Comparer.Equals(ReceiptText(receipt, "restored"), request.Target) ||
            !string.Equals(ReceiptText(receipt, "sha256"), request.BackupSha256, StringComparison.OrdinalIgnoreCase) ||
            !PathIdentity.Comparer.Equals(Path.GetDirectoryName(ReceiptText(receipt, "replacedArchive")), Path.Combine(backupsDirectory, running.Id))))
            result = ToolResult.Failure(ErrorCode.VerifyIncomplete, "The worker did not prove the restored saved file.").WithField("observation", receipt);
        result = result.Edit(body => body["route"] ??= AgentDiskRestoreRequest.Route);
        return FinishScopedAct(running, durable.Stage, result, outcome: result.Ok ? "restored" : null);
    }

    // Whether a verified live edit keeps an undo through its disk backup (SPEC/11 §6.5): its plan kept only that backup, and the
    // receipt names it in the change's backup folder.
    private bool HasLiveDiskUndo(RunningWrite running, ChangeStage stage, ToolResult result, JsonObject receipt) =>
        result.Ok && stage == ChangeStage.Verifying &&
        running.AgentPlan is { Route: AgentWritePlan.LiveEdit, RecoveryLevel: RecoveryLevels.DiskBackup, Source.Length: > 0 } &&
        ReceiptText(receipt, "diskBackup") is { } backup && PathIdentity.Comparer.Equals(Path.GetDirectoryName(backup), Path.Combine(backupsDirectory, running.Id));
}
