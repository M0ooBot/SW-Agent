using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Slots;
using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Worker;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;

namespace SwAgent.Bridge.Jobs;

internal sealed partial class WriteAdmission
{
    private sealed record CaptureSubmission(JsonElement Original, string Source, string RunFolder, bool AuthorizeVariants) : Submission(Original);

    public ToolResult? StartServiceCapture(JobId jobId, string changeId, ClientJobRequest request, string source,
        string runFolder, bool authorizeVariants)
    {
        var attribution = new ServiceJobAttribution(request.ServiceName, request.InitiatingSessionId, request.StudyId, jobId.Value);
        var session = new AgentSession("service:" + jobId.Value, CallerInfo.Windows, "", request.ServiceName);
        return Start(session, new CaptureSubmission(request.Input, source, runFolder, authorizeVariants), new ServiceWrite(jobId, changeId, attribution)).Refusal;
    }

    private static bool HasCaptureCapability(SupervisorSnapshot state, InstanceRef instance, string? generation) =>
        state.Attached == instance && generation is not null && state.WorkerGeneration == generation &&
        state is { State: BridgeState.Ready, SelectionPending: false } &&
        StepRevisionQualification.AllowsCapability(state.Connection?.Revision, StudyCaptureActRequest.Capability) &&
        state.WriteCapabilities?.Contains(StudyCaptureActRequest.Capability, StringComparer.Ordinal) == true;

    private static bool HasCaptureRecoveryCapability(SupervisorSnapshot state, string? generation) =>
        state is { State: BridgeState.Ready, SelectionPending: false, Answer.Call: CallAnswer.Run, UserDialog: null } &&
        generation is not null &&
        state.WorkerGeneration == generation &&
        StepRevisionQualification.AllowsCapability(state.Connection?.Revision, StudyCaptureRecoveryRequest.Capability) &&
        state.WriteCapabilities?.Contains(StudyCaptureRecoveryRequest.Capability, StringComparer.Ordinal) == true;

    private PreparedWrite PrepareCapture(RunningWrite running, StudyCapturePreflightRequest scope, JsonObject observation)
    {
        if (observation["eligible"] is not JsonValue eligible || !eligible.TryGetValue<bool>(out var allowed) || !allowed ||
            observation["plan"] is not JsonObject measured || running.Service is not { Attribution.StudyId: { } study } service)
            throw new ArgumentException("The worker did not establish an eligible native capture scope.");
        var inspection = StudyCaptureInspection.Parse(JsonSerializer.SerializeToElement(measured));
        if (inspection.Instance != scope.Instance || !PathIdentity.Comparer.Equals(inspection.RunFolder, scope.RunFolder) ||
            !PathIdentity.Comparer.Equals(inspection.Inputs[0].Path, scope.Source) ||
            ReceiptText(observation, "planSha256") != inspection.ComputeHash())
            throw new ArgumentException("The capture inspection did not match the requested files and worker generation.");

        var nonce = Guid.NewGuid();
        var act = new StudyCaptureActRequest(running.Id, running.Session.SessionId, nonce.ToString("N"), "", inspection,
            service.JobId, running.Session.DisplayClient, study, service.Attribution.InitiatingSessionId,
            running.AuthorizeStudyVariants ? true : null);
        act = act with { PlanHash = act.ComputePlanHash() };
        var payload = act.ToPayload();
        _ = StudyCaptureActRequest.Parse(payload);
        var paths = inspection.Inputs.Select(input => new WriteApprovalPath(
            input.Dirty ? "Preserve saved and unsaved original" : "Preserve original", input.Path, input.Saved.Sha256))
            .Append(new WriteApprovalPath("New study run folder", inspection.RunFolder, null));
        var purpose = "Archive saved originals, capture the current live assembly and both parts, and verify all references inside the study copy.";
        if (running.AuthorizeStudyVariants)
            purpose += " Allow this client and study to rebuild supported variants from the verified copies and save new geometry handoffs inside this run folder. This permission preserves the original and captured native files.";
        var review = Approval(running, "writes-new-files", purpose,
            "Capture study copy", inspection.RunFolder, null, paths, inspection.RunFolder, act.PlanHash);
        return new(StudyCaptureActRequest.Tool, payload, nonce, act.PlanHash, review);
    }

    private ToolResult FinishCapture(RunningWrite running, ChangeRecord record, ToolResult result)
    {
        if (record.Stage == ChangeStage.Backup)
            return Finish(running, record.Stage, result.Ok
                ? ToolResult.Failure(ErrorCode.VerifyIncomplete, "The capture worker did not acknowledge the act boundary.")
                : result);
        var approval = CaptureApproval(record);
        if (record.Stage == ChangeStage.Verifying && VerifiedCapture(result, approval))
            return FinishCaptureReceipt(record, approval, result);

        var interrupted = result.Ok
            ? ToolResult.Failure(ErrorCode.VerifyIncomplete, "The capture worker returned no matching verified receipt.")
            : result;
        return changes.Advance(record.Id, record.Stage, ChangeStage.NeedsRecovery, interruption: interrupted).ToResult();
    }

    private static bool VerifiedCapture(ToolResult result, StudyCaptureActRequest approval)
    {
        var receipt = result.ToJson();
        return result.Ok && ReceiptText(receipt, "status") == "ok" &&
            IsSha256(ReceiptText(receipt, "captureSha256")) &&
            (approval.AuthorizeVariants != true || CaptureVariantEvidence(receipt)) &&
            receipt["verification"] is JsonObject verification &&
            VerifiedFlag(verification, "originalsPreserved") && VerifiedFlag(verification, "nativeContentsMatched") &&
            VerifiedFlag(verification, "referenceClosureVerified") &&
            PathIdentity.Comparer.Equals(ReceiptText(receipt, "runFolder"), approval.Plan.RunFolder) &&
            PathIdentity.Comparer.Equals(ReceiptText(receipt, "manifest"), Path.Combine(approval.Plan.RunFolder, "capture.json"));
    }

    private static bool CaptureVariantEvidence(JsonObject receipt)
    {
        if (!TryReadIdentity(receipt["manifestIdentity"], out var manifest) ||
            !TryReadIdentity(receipt["runFolderIdentity"], out var run) || manifest == run || manifest.Volume != run.Volume ||
            receipt["capturedPartLeaves"] is not JsonArray { Count: 2 } leaves)
            return false;
        var names = leaves.OfType<JsonValue>().Select(leaf => leaf.TryGetValue<string>(out var name) ? name : null).ToArray();
        return names.Length == 2 && names.All(ClosedStepPlan.IsPartLeaf) &&
            !PathIdentity.Comparer.Equals(names[0], names[1]);
    }

    private static bool TryReadIdentity(JsonNode? evidence, out WriteFileIdentity identity)
    {
        if (TryNumber("volume", out var volume) && volume != 0 &&
            TryNumber("low", out var low) && TryNumber("high", out var high) && (low != 0 || high != 0))
        {
            identity = new(volume, low, high);
            return true;
        }
        identity = null!;
        return false;

        bool TryNumber(string field, out ulong number)
        {
            if (evidence is JsonObject obj && obj[field] is JsonValue value && value.TryGetValue(out number))
                return true;
            number = 0;
            return false;
        }
    }

    private static bool VerifiedFlag(JsonObject evidence, string key) =>
        evidence[key] is JsonValue value && value.TryGetValue<bool>(out var verified) && verified;

    internal static StudyCaptureActRequest CaptureApproval(ChangeRecord record)
    {
        if (record.Tool != ServiceProtocol.CaptureStudy || record.Approval is not { } payload)
            throw new ArgumentException("The retained change has no study capture approval.");
        var approval = StudyCaptureActRequest.Parse(payload);
        if (approval.ChangeId != record.Id || approval.OwnerSessionId != record.Owner.SessionId ||
            approval.ServiceJobId != record.Owner.ServiceJobId || approval.ClientId != record.Owner.Client ||
            approval.StudyId != record.Owner.Service?.StudyId ||
            approval.InitiatingSessionId != record.Owner.Service?.InitiatingSessionId ||
            new ChangeInstance(approval.Plan.Instance.Pid, approval.Plan.Instance.Start) != record.Instance)
            throw new ArgumentException("The retained study capture approval does not match the change owner.");
        return approval;
    }

    private ToolResult FinishCaptureReceipt(ChangeRecord record, StudyCaptureActRequest approval, ToolResult result)
    {
        var body = result.ToJson();
        body["serviceJobId"] = approval.ServiceJobId.Value;
        body["client"] = approval.ClientId;
        body["studyId"] = approval.StudyId;
        // The report is readable by any session through sw_change: name the initiator by its label, never its id.
        body["initiatingSession"] = approval.InitiatingSessionId is { } initiator ? AgentSession.SessionRef(initiator) : null;
        body["planHash"] = approval.PlanHash;
        body["authorizeVariants"] = approval.AuthorizeVariants == true;
        return changes.Finish(record.Id, record.Stage, "ok", undoAvailable: false,
            WithBackupDirectory(ToolResult.FromPersisted(body, result.Error), record.Id)).ToResult();
    }

    private ToolResult FinishIncompleteCapture(ChangeRecord record, StudyCaptureActRequest approval, ToolResult evidence)
    {
        var interruption = record.Interruption;
        var code = interruption?["error"] is JsonObject error && ErrorCodes.TryParse(ReceiptText(error, "code"), out var cause)
            ? cause : ErrorCode.VerifyIncomplete;
        var recovery = evidence.ToJson();
        recovery.Remove("manifest");
        recovery.Remove("captureSha256");
        if (ReceiptText(recovery, "status") == "ok")
            recovery["status"] = "unaccepted";
        var report = ToolResult.Failure(code, "The study capture is incomplete. No verified handoff is available.")
            .WithField("status", JsonValue.Create("partial")!)
            .WithField("runFolder", JsonValue.Create(approval.Plan.RunFolder)!)
            .WithField("recovery", recovery);
        if (interruption is not null)
            report = report.WithField("interruption", interruption.DeepClone());
        return changes.Finish(record.Id, record.Stage, "partial", undoAvailable: false, WithBackupDirectory(report, record.Id)).ToResult();
    }

    private async Task ReconcileCaptureAsync(ChangeRecord record, string generation)
    {
        var approval = CaptureApproval(record);
        var payload = new StudyCaptureRecoveryRequest(approval).ToPayload();
        for (var attempt = 0; ; attempt++)
        {
            Job job;
            lock (_gate)
            {
                if (_stopping)
                    return;
                if (!HasCaptureRecoveryCapability(slot.Supervisor.Snapshot(), generation))
                {
                    // Selection or transport may settle again on the same worker generation.
                    _recoveryAttempt = null;
                    return;
                }
                job = SubmitChangeJob(record.Id, "recovery", new JobRequest(record.Owner.SessionId, StudyCaptureRecoveryRequest.Tool, JobKind.Tool,
                    payload, CallerInfo.Windows, ToolDispatcher.ReadToolDeadlines, JobResultReader.Bridge, Service: record.Owner.Service,
                    Durable: new(record.Id, record.Tool), Origin: new(record.Owner.Client, null)));
            }

            var evidence = await JobResultAsync(job).ConfigureAwait(false);
            if (attempt < 2 && RetriesCaptureRecovery(evidence))
            {
                await Task.Delay(TimeSpan.FromSeconds(1), time, CancellationToken.None).ConfigureAwait(false);
                continue;
            }

            if (!evidence.Ok)
            {
                // A scheduler refusal cannot establish whether the manifest was committed. Preserve the
                // durable recovery stage and retry on a later readiness transition or worker generation.
                lock (_gate)
                {
                    if (!HasCaptureRecoveryCapability(slot.Supervisor.Snapshot(), generation))
                        _recoveryAttempt = null;
                }
                return;
            }

            if (record.Stages.Any(step => step.Stage == ChangeStage.Verifying) && VerifiedCapture(evidence, approval))
                _ = FinishCaptureReceipt(record, approval, evidence);
            else if (ReceiptText(evidence.ToJson(), "status") == "partial" ||
                (!record.Stages.Any(step => step.Stage == ChangeStage.Verifying) && VerifiedCapture(evidence, approval)))
                _ = FinishIncompleteCapture(record, approval, evidence);
            return;
        }
    }

    // Recovery reads and reconciles; it is safe to repeat.
    // A document closed during the recovery was taken for a lost SolidWorks before, and keeps that retry.
    internal static bool RetriesCaptureRecovery(ToolResult evidence) => evidence.Error is ErrorCode.BridgeUnavailable or ErrorCode.SwBusy
        or ErrorCode.SwLost or ErrorCode.Timeout or ErrorCode.SwModalDialog or ErrorCode.VerifyIncomplete ||
        evidence.ToJson()["findings"] is JsonArray findings && findings.Any(finding => finding?["kind"]?.GetValue<string>() == "documentClosed");

}
