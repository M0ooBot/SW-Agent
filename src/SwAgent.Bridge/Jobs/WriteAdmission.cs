using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Knowledge;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Slots;
using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Worker;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;

namespace SwAgent.Bridge.Jobs;

/// <summary>Owns the user slot from admission through approval, the reserved worker item and durable reporting.</summary>
internal sealed class WriteAdmission(ChangeHistory changes, InstanceSlot slot, IBridgeLog log, TimeProvider time,
    string backupsDirectory, IWriteApprovalPresenter? presenter, Func<int, DateTimeOffset, bool?> isRunning,
    TimeSpan? approvalTimeout = null)
{
    internal const string UndoTool = "sw_undo_change";
    // An idle worker polls for a new attachment every two seconds.
    private static readonly TimeSpan RecoveryAttachGrace = TimeSpan.FromSeconds(5);
    private readonly Lock _gate = new();
    private RunningWrite? _running;
    private int _pinChanges;
    private (string ChangeId, string Generation)? _recoveryAttempt;
    private int _recoveryRetries;
    private Task? _recoveryTask;
    private (string ChangeId, long Started)? _waitingForRecoveryAttachment;
    private bool _stopping;
    private int _checkingRecovery;

    public Task<ToolResult> RunAsync(AgentSession session, WritePreflightRequest request, JsonElement original,
        TimeSpan inlineWindow, CancellationToken clientCancel) =>
        RunSubmissionAsync(session, new ExportSubmission(original, request), inlineWindow, clientCancel);

    public Task<ToolResult> InspectDocumentWriteAsync(AgentSession session, DocumentWriteInspection request, JsonElement original,
        TimeSpan inlineWindow, CancellationToken clientCancel, LivePartDimensionEdit? edit = null, UntitledPartFirstSave? firstSave = null) =>
        RunSubmissionAsync(session, new DocumentSubmission(original, request, edit, firstSave), inlineWindow, clientCancel);

    public Task<ToolResult> UndoAsync(AgentSession session, string id, JsonElement original,
        TimeSpan inlineWindow, CancellationToken clientCancel) =>
        RunSubmissionAsync(session, new RestoreSubmission(original, id), inlineWindow, clientCancel);

    public Task<ToolResult> RunPackageAsync(AgentSession session, PackageWriteBinding binding, int timeoutMinutes,
        JsonElement original, TimeSpan inlineWindow, CancellationToken clientCancel) =>
        RunSubmissionAsync(session, new PackageSubmission(original, binding, timeoutMinutes), inlineWindow, clientCancel);

    public Task<ToolResult> RunPackagedFileWriteAsync(AgentSession session, ResolvedPackagedFileWrite package, JsonElement original,
        TimeSpan inlineWindow, CancellationToken clientCancel) =>
        RunSubmissionAsync(session, new ExportSubmission(original, package.Scope, package), inlineWindow, clientCancel);

    private async Task<ToolResult> RunSubmissionAsync(AgentSession session, Submission request,
        TimeSpan inlineWindow, CancellationToken clientCancel)
    {
        if (changes.SlotStatus is { } held)
            return Busy(held);
        var started = await Task.Run(() => Start(session, request), clientCancel).ConfigureAwait(false);
        if (started.Refusal is { } refusal)
            return refusal;
        var active = started.Active!;
        try { return await active.Completion.WaitAsync(inlineWindow, time, clientCancel).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            try { return (changes.Find(active.Id) ?? throw new IOException("The admitted change record disappeared.")).ToResult(); }
            catch (Exception error) when (IsLedgerFailure(error)) { return PersistenceFailure(error, active.Id); }
        }
    }

    public ToolResult Cancel(string id, string sessionId)
    {
        lock (_gate)
        {
            try
            {
                if (changes.Find(id) is not { } record)
                    return ToolResult.Failure(ErrorCode.NotFound, $"No durable change has the id {id}.");
                if (record.Owner.SessionId != sessionId)
                    return ToolResult.Failure(ErrorCode.NotOwner, $"Only the owning session can cancel change {id}.");
                if (record.Stage == ChangeStage.Done)
                    return ToolResult.Failure(ErrorCode.InvalidArgument, $"Change {id} has already completed.");
                if (_running is not { } running || running.Id != id)
                    return ToolResult.Failure(ErrorCode.SwBusy, $"Change {id} has no running preflight to cancel. Poll sw_change for its state.");
                if (record.Stage == ChangeStage.Verifying)
                    return ToolResult.Success($"Verification of change {id} will finish before it reports.", ("id", id));
                RequestCancellation(running);
                return ToolResult.Success($"Cancellation requested for change {id}.", ("id", id));
            }
            catch (Exception error) when (IsLedgerFailure(error)) { return PersistenceFailure(error, id); }
        }
    }

    public void SessionExpired(string sessionId)
    {
        lock (_gate)
        {
            if (_running is { } running && running.Session.SessionId == sessionId &&
                changes.SlotStatus is { Stage: "preflight" or "confirming" })
                RequestCancellation(running);
        }
    }

    public bool StopConfirmation()
    {
        lock (_gate)
        {
            if (_running is not { } running || changes.SlotStatus is not { Stage: "confirming" })
                return false;
            RequestCancellation(running);
            return true;
        }
    }

    private void RequestCancellation(RunningWrite running)
    {
        running.Cancellation.Cancel();
        if (!running.Job.IsDone)
            _ = slot.Scheduler.Cancel(running.Job.Id, running.Session.SessionId);
    }

    public Task DrainAsync()
    {
        lock (_gate)
            return Task.WhenAll(_running?.Completion ?? Task.CompletedTask, _recoveryTask ?? Task.CompletedTask);
    }

    public void StopWaiting()
    {
        lock (_gate)
        {
            _stopping = true;
            if (_running is { } running && changes.SlotStatus is { Stage: "preflight" or "confirming" })
                RequestCancellation(running);
        }
    }

    public void WorkerChanged()
    {
        if (changes.SlotStatus is not { Stage: "needs_recovery" or "restore_pending" } held)
            return;
        if (Interlocked.Exchange(ref _checkingRecovery, 1) != 0)
            return;
        _ = Task.Run(() =>
        {
            Interlocked.Exchange(ref _checkingRecovery, 0);
            CheckRecovery(held);
        });
    }

    private void CheckRecovery(HeldWrite held)
    {
        lock (_gate)
        {
            if (_stopping || _running is not null || _recoveryTask is { IsCompleted: false })
                return;
            var supervisor = slot.Supervisor.Snapshot();
            if (supervisor is { State: BridgeState.Ready, SelectionPending: false, Attached: null })
            {
                FinishRecoveryWithoutInstance(held.ChangeId);
                return;
            }
            if (supervisor.Attached is not { } instance || supervisor.WorkerGeneration is not { } generation ||
                !HasCapability(supervisor, instance, generation, WriteCapabilities.ClosedStepRecovery) ||
                _recoveryAttempt == (held.ChangeId, generation))
                return;
            _recoveryAttempt = (held.ChangeId, generation);
            _recoveryRetries = 0;
            _recoveryTask = Task.Run(() => ReconcileAsync(held.ChangeId, instance, generation));
            _ = _recoveryTask.ContinueWith(_ => WorkerChanged(), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private void FinishRecoveryWithoutInstance(string id)
    {
        try
        {
            if (changes.Find(id) is not { Stage: ChangeStage.NeedsRecovery or ChangeStage.RestorePending } record ||
                !record.Stages.Any(step => step.Stage == ChangeStage.Acting) ||
                record.Stages.Any(step => step.Stage == ChangeStage.Verifying) ||
                isRunning(record.Instance.Pid, record.Instance.Started) != false)
                return;
            if (_waitingForRecoveryAttachment is not { } waiting || waiting.ChangeId != id)
            {
                _waitingForRecoveryAttachment = (id, time.GetTimestamp());
                _ = RecheckAfterAttachGraceAsync();
                return;
            }
            if (time.GetElapsedTime(waiting.Started) < RecoveryAttachGrace)
                return;
            var target = ApprovedOutput(record, new InstanceRef(record.Instance.Pid, record.Instance.Started));
            var recovery = new JsonObject
            {
                ["stage"] = "conflict",
                ["destination"] = Path.Combine(target.Request.OutputFolder, target.Request.FileName),
            };
            if (target.Request.NativeBatch is { } batch)
                recovery["items"] = new JsonArray([.. batch.Files.Select(file => new JsonObject
                {
                    ["destination"] = file.Destination,
                    ["stage"] = "conflict",
                    ["detail"] = "No SolidWorks instance was attached to confirm recovery ownership.",
                })]);
            var report = ToolResult.Failure(ErrorCode.SwLost,
                    "The original SolidWorks process exited and no instance is attached to verify recovery ownership.")
                .WithField("recovery", recovery);
            if (record.Interruption is { } interruption)
                report = report.WithField("interruption", interruption.DeepClone());
            var canRestore = target.Request.NativeBatch is not null;
            changes.Finish(id, record.Stage, "partial", undoAvailable: canRestore,
                WithPackage(canRestore ? WithUndoRoute(report, id) : WithBackupDirectory(report, id), target.Package));
        }
        catch (Exception error) when (IsLedgerFailure(error) || error is ArgumentException or ObjectDisposedException)
        {
            _ = PersistenceFailure(error, id);
        }
    }

    private async Task RecheckAfterAttachGraceAsync()
    {
        await Task.Delay(RecoveryAttachGrace, time, CancellationToken.None).ConfigureAwait(false);
        WorkerChanged();
    }

    private async Task ReconcileAsync(string id, InstanceRef attached, string generation)
    {
        try
        {
            ChangeRecord record;
            ApprovedStepOutput target;
            Job job;
            lock (_gate)
            {
                if (_stopping || !HasCapability(slot.Supervisor.Snapshot(), attached, generation, WriteCapabilities.ClosedStepRecovery) ||
                    changes.Find(id) is not { Stage: ChangeStage.NeedsRecovery or ChangeStage.RestorePending } active)
                    return;
                record = active;
                if (record.Approval is null || !record.Stages.Any(step => step.Stage == ChangeStage.Acting) ||
                    record.Stages.Any(step => step.Stage == ChangeStage.Verifying))
                    return;
                target = ApprovedOutput(record, attached);
                if (target.Request.NativePart &&
                    !HasCapability(slot.Supervisor.Snapshot(), attached, generation, WriteCapabilities.NativeClosedPart))
                    return;
                if (target.Request.NativeBatch is not null &&
                    !HasCapability(slot.Supervisor.Snapshot(), attached, generation, WriteCapabilities.NativeClosedPartBatch))
                    return;
                if (target.Request.NativeClosure is not null &&
                    !HasCapability(slot.Supervisor.Snapshot(), attached, generation, WriteCapabilities.NativePartClosure))
                    return;
                if (target.Request.NativeOutput &&
                    !HasCapability(slot.Supervisor.Snapshot(), attached, generation, WriteCapabilities.PackagedStepImport))
                    return;
                if (record.Stage == ChangeStage.NeedsRecovery)
                    changes.Advance(id, ChangeStage.NeedsRecovery, ChangeStage.RestorePending);
                job = slot.Scheduler.Submit(new JobRequest(record.Owner.SessionId, WriteRecoveryRequest.Tool, JobKind.Tool,
                    target.Request.ToPayload(), CallerInfo.Windows, ToolDispatcher.ReadToolDeadlines));
            }
            var recovery = await JobResultAsync(job).ConfigureAwait(false);
            var result = recovery.ToJson();
            var state = result["stage"] is JsonValue value && value.TryGetValue<string>(out var receipt) ? receipt : null;
            if (recovery.Ok && target.Request.NativeBatch is { } nativeBatch &&
                (ReceiptText(result, "planHash") != nativeBatch.PlanHash ||
                !MatchesItemPaths(result, id, nativeBatch.Files.Select(file => file.Destination), state == "restored" ? "restored" : null)))
            {
                changes.RecordRecoveryAttempt(id, ToolResult.Failure(ErrorCode.VerifyIncomplete,
                    "The worker did not return recovery evidence for every approved native file."));
                return;
            }
            if (recovery.Ok && state == "retryable")
            {
                changes.RecordRecoveryAttempt(id, recovery);
                if (++_recoveryRetries <= 2)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), time, CancellationToken.None).ConfigureAwait(false);
                    await ReconcileAsync(id, attached, generation).ConfigureAwait(false);
                }
                return;
            }
            if (!recovery.Ok || state is not ("restored" or "conflict" or "verified"))
            {
                changes.RecordRecoveryAttempt(id, recovery);
                return;
            }

            var observations = record.Interruption?["findings"] as JsonArray;
            var unreconciled = observations?.OfType<JsonObject>()
                .Where(finding => ReceiptText(finding, "kind") == "writeScopeUnreconciled").ToArray() ?? [];
            var selectedRestoredOnly = state == "restored" && unreconciled.Length > 0;
            var outcome = state switch
            {
                "restored" when !selectedRestoredOnly => "restored",
                "restored" or "conflict" => "partial",
                _ => "verify_incomplete",
            };
            var wireCode = record.Interruption?["error"]?["code"]?.GetValue<string>();
            var cause = ErrorCodes.TryParse(wireCode, out var original) ? original : ErrorCode.BridgeRestarted;
            var message = state switch
            {
                "restored" when selectedRestoredOnly =>
                    "The approved destinations were reconciled. Other watched state remains unresolved.",
                "restored" => "The interrupted file change was rolled back and verified.",
                "conflict" => "Recovery preserved paths whose ownership or expected content could not be established. See the affected files in the recovery report.",
                _ => "A completed publication receipt was found and its output was retained.",
            };
            var report = ToolResult.Failure(cause, message).WithField("recovery", result);
            if (record.Interruption is { } interruption)
                report = report.WithField("interruption", interruption.DeepClone());
            if (unreconciled.Length > 0)
                report = report.WithField("unreconciledFindings", new JsonArray([.. unreconciled.Select(finding => finding.DeepClone())]));
            if (selectedRestoredOnly)
                report = report.WithField("restoreScope", JsonValue.Create("approved destinations"));
            var canRestore = state == "conflict" && target.Request.NativeBatch is not null;
            changes.Finish(id, ChangeStage.RestorePending, outcome, undoAvailable: canRestore,
                WithPackage(canRestore ? WithUndoRoute(report, id) : WithBackupDirectory(report, id), target.Package));
        }
        catch (Exception error) when (IsLedgerFailure(error) || error is ArgumentException or ObjectDisposedException)
        {
            _ = PersistenceFailure(error, id);
        }
    }

    public async Task<string?> PinAsync(InstanceRef? pin)
    {
        lock (_gate)
        {
            try
            {
                if (changes.Active() is { } change)
                    return $"Change {change.Id} holds the write slot at {ChangeHistory.StageName(change.Stage)}.";
            }
            catch (Exception error) when (IsLedgerFailure(error))
            {
                _ = PersistenceFailure(error);
                return "The durable write slot could not be checked.";
            }
            _pinChanges++;
        }
        try { return await slot.PinAsync(pin).ConfigureAwait(false); }
        finally { lock (_gate) _pinChanges--; }
    }

    /// <summary>Only pre-act changes can be finalized here. Interrupted writes need a recovery executor.</summary>
    public void SettleInterruptedPreflight()
    {
        lock (_gate)
        {
            try
            {
                var active = changes.Active();
                if (active is { Stage: ChangeStage.Queued or ChangeStage.Preflight or ChangeStage.Confirming or ChangeStage.Backup } change)
                    changes.Finish(change.Id, change.Stage, "cancelled", undoAvailable: false,
                        ToolResult.Failure(ErrorCode.Cancelled, "The bridge restarted before any write was dispatched."));
                else if (active is { Stage: ChangeStage.Acting or ChangeStage.Verifying or ChangeStage.NeedsRecovery or ChangeStage.RestorePending }
                    live && HasLiveApproval(live))
                    FinishInterruptedLive(live.Id, live.Stage, ToolResult.Failure(ErrorCode.BridgeRestarted,
                        "The bridge restarted before the live part operation could be verified."));
                else if (active is { Stage: ChangeStage.Acting or ChangeStage.Verifying } created && HasCreatedPartApproval(created))
                    FinishInterruptedCreatedPart(created.Id, created.Stage, ToolResult.Failure(ErrorCode.BridgeRestarted,
                        "The worker can no longer prove the untitled part's live identity. Open windows were preserved."));
                else if (active is { Stage: ChangeStage.Acting or ChangeStage.Verifying } firstSave && HasFirstSaveApproval(firstSave))
                {
                    var scope = FirstSaveWriteRequest.Parse(firstSave.Approval!.Value).Plan.Scope;
                    FinishInterruptedFirstSave(firstSave.Id, firstSave.Stage, scope, ToolResult.Failure(ErrorCode.BridgeRestarted,
                        "The bridge restarted before first-save verification. Retained artifacts and windows require inspection."));
                }
                else if (active is { Stage: ChangeStage.Acting or ChangeStage.Verifying or ChangeStage.NeedsRecovery or ChangeStage.RestorePending } group &&
                    HasLoadedAssemblyApproval(group))
                {
                    var plan = WriteRestoreRequest.Parse(group.Approval!.Value).Plan;
                    var retained = File.Exists(Path.Combine(backupsDirectory, group.Id, "in-place-intent.json"));
                    var canRetry = plan.LoadedPrior?.Interrupted != true && retained;
                    var report = WithBackupDirectory(ToolResult.Failure(ErrorCode.BridgeRestarted,
                        "The loaded assembly restore was interrupted. The current files and windows need a fresh inspection and approval.")
                        .WithField("parent", plan.LoadedAssembly!.Path)
                        .WithField("items", UnobservedLoadedItems(group.Id, plan.NativeBatch!.Files.Select(file => file.Scope.Destination).ToArray(),
                            retained)), group.Id);
                    changes.Finish(group.Id, group.Stage, "partial", canRetry,
                        canRetry ? WithUndoRoute(report, group.Id) : report);
                }
                else if (active is { Stage: ChangeStage.Acting or ChangeStage.Verifying } dryRun && IsPackagedDryRun(dryRun))
                    changes.Finish(dryRun.Id, dryRun.Stage, "verify_incomplete", undoAvailable: false,
                        WithBackupDirectory(ToolResult.Failure(ErrorCode.VerifyIncomplete,
                            "The bridge restarted before the packaged dry run was verified. Its backups were retained.")
                            .WithField("dryRun", JsonValue.Create(true)!), dryRun.Id));
                else if (active is { Stage: ChangeStage.Acting } acting)
                    changes.Advance(acting.Id, ChangeStage.Acting, ChangeStage.NeedsRecovery);
                else if (active is { Stage: ChangeStage.Verifying } verifying)
                {
                    var interrupted = WithBackupDirectory(ToolResult.Failure(ErrorCode.VerifyIncomplete,
                        "The bridge restarted after the act ended and before verification finished."), verifying.Id);
                    changes.Finish(verifying.Id, ChangeStage.Verifying, "verify_incomplete", undoAvailable: verifying.Approval is not null,
                        verifying.Approval is null ? interrupted : WithUndoRoute(interrupted, verifying.Id));
                }
            }
            catch (Exception error) when (IsLedgerFailure(error)) { _ = PersistenceFailure(error); }
        }
    }

    private (RunningWrite? Active, ToolResult? Refusal) Start(AgentSession session, Submission request)
    {
        lock (_gate)
        {
            string? admittedId = null;
            try
            {
                if (changes.SlotStatus is { } held)
                    return (null, Busy(held));
                var supervisor = slot.Supervisor.Snapshot();
                if (_pinChanges != 0 || supervisor.SelectionPending || supervisor.State != BridgeState.Ready)
                    return (null, ToolResult.Failure(ErrorCode.SwBusy, "Wait for the current SolidWorks attachment to settle."));
                if (supervisor.Attached is not { } instance)
                    return (null, ToolResult.Failure(ErrorCode.SwNotRunning, "No SolidWorks process is attached for write preflight."));

                WritePreflightRequest? export = null;
                WriteRecoveryRequest? previous = null;
                LivePartWriteScope? livePart = null;
                CreatedPartWriteScope? createdPart = null;
                FirstSaveWriteScope? firstSave = null;
                PackageSubmission? package = null;
                ResolvedPackagedFileWrite? packagedExport = null;
                PackagedFileProvenance? provenance = null;
                string preflightTool, publicTool, summary;
                JsonElement preflight;
                if (request is ExportSubmission snippet)
                {
                    packagedExport = snippet.Package;
                    provenance = packagedExport?.Provenance;
                    if (snippet.Scope.NativeEdit is not null &&
                        !HasCapability(supervisor, instance, supervisor.WorkerGeneration, WriteCapabilities.NativeClosedPart))
                        return (null, ToolResult.Failure(ErrorCode.BridgeUnavailable, "The attached worker cannot edit a closed native part."));
                    if (snippet.Scope.NativeBatch &&
                        !HasCapability(supervisor, instance, supervisor.WorkerGeneration, WriteCapabilities.NativeClosedPartBatch))
                        return (null, ToolResult.Failure(ErrorCode.BridgeUnavailable, "The attached worker cannot edit a batch of closed native parts."));
                    if (packagedExport is not null &&
                        !HasCapability(supervisor, instance, supervisor.WorkerGeneration,
                            PackagedCapability(packagedExport.Provenance)))
                        return (null, ToolResult.Failure(ErrorCode.BridgeUnavailable, "The attached worker cannot run this reviewed packaged file write."));
                    export = snippet.Scope with
                    {
                        Instance = instance,
                        ClosedTargetsOnly = packagedExport is not null &&
                            HasCapability(supervisor, instance, supervisor.WorkerGeneration, WriteCapabilities.DocumentWriteInspection),
                        AllowLiveSource = packagedExport is null && snippet.Scope.SupportsLiveSource &&
                            request.Original.GetProperty("code").GetString()?.Trim() == ClosedStepPlan.SupportedCode &&
                            HasCapability(supervisor, instance, supervisor.WorkerGeneration, WriteCapabilities.OpenStepSource),
                    };
                    preflight = export.ToPayload();
                    (preflightTool, publicTool, summary) = packagedExport is null
                        ? (WritePreflightRequest.Tool, SnippetRequest.Tool, "Inspect file export scope")
                        : (WritePreflightRequest.Tool, VerifiedScriptRequest.PackageTool, "Inspect packaged file write scope");
                }
                else if (request is DocumentSubmission document)
                {
                    if (document.FirstSave is { } save &&
                        HasCapability(supervisor, instance, supervisor.WorkerGeneration, FirstSaveWriteScope.Capability))
                    {
                        firstSave = new(instance, save, FirstSaveDirection.Save);
                        preflight = firstSave.ToPayload();
                        (preflightTool, publicTool, summary) = (FirstSaveWriteScope.Tool, SnippetRequest.Tool, "Inspect untitled first save");
                    }
                    else if (CreatedPartWriteScope.Accepts(document.Original, document.Scope, allowOtherTypes: true) &&
                        HasCapability(supervisor, instance, supervisor.WorkerGeneration,
                            document.Scope.NewDocument == "part" ? CreatedPartWriteScope.Capability : CreatedPartWriteScope.OtherTypesCapability))
                    {
                        createdPart = new(instance, Kind: document.Scope.NewDocument == "part" ? null : document.Scope.NewDocument);
                        preflight = createdPart.ToPayload();
                        (preflightTool, publicTool, summary) = (CreatedPartWriteScope.Tool, SnippetRequest.Tool,
                            $"Inspect untitled {createdPart.DocumentKind} creation");
                    }
                    else if (document.Edit is { } edit &&
                        HasCapability(supervisor, instance, supervisor.WorkerGeneration, LivePartWriteScope.Capability) &&
                        (!edit.SaveToCurrentPath || HasCapability(supervisor, instance, supervisor.WorkerGeneration, LivePartWriteScope.SaveCapability)))
                    {
                        livePart = new(instance, edit);
                        preflight = livePart.ToPayload();
                        (preflightTool, publicTool, summary) = (LivePartWriteScope.Tool, SnippetRequest.Tool,
                            edit.SaveToCurrentPath ? "Inspect explicit open-part save" : "Inspect in-memory part edit");
                    }
                    else
                    {
                        if (!HasCapability(supervisor, instance, supervisor.WorkerGeneration, WriteCapabilities.DocumentWriteInspection))
                            return (null, ToolResult.Failure(ErrorCode.BridgeUnavailable, "Update the attached worker to inspect live document writes."));
                        preflight = (document.Scope with { Instance = instance }).ToPayload();
                        (preflightTool, publicTool, summary) = (DocumentWriteInspection.Tool, SnippetRequest.Tool,
                            "Inspect live document write scope");
                    }
                }
                else if (request is PackageSubmission script)
                {
                    if (!HasCapability(supervisor, instance, supervisor.WorkerGeneration, WriteCapabilities.PackageStepDryRun))
                        return (null, ToolResult.Failure(ErrorCode.BridgeUnavailable, "The attached worker cannot verify the convert-step dry run."));
                    package = script;
                    preflight = new PackageDryRunPreflightRequest(instance, script.Binding).ToPayload();
                    (preflightTool, publicTool, summary) = (PackageDryRunPreflightRequest.Tool,
                        VerifiedScriptRequest.PackageTool, "Inspect convert-step dry-run scope");
                }
                else
                {
                    var restore = (RestoreSubmission)request;
                    if (changes.Find(restore.PriorChangeId) is not { } prior)
                        return (null, ToolResult.Failure(ErrorCode.NotFound, $"No durable change has the id {restore.PriorChangeId}."));
                    if (prior.Stage != ChangeStage.Done || !prior.UndoAvailable || prior.Approval is null)
                        return (null, ToolResult.Failure(ErrorCode.StaleChange, "This change does not identify an eligible retained backup."));
                    if (HasFirstSaveApproval(prior))
                    {
                        if (presenter is null || !HasCapability(supervisor, instance, supervisor.WorkerGeneration, FirstSaveWriteScope.Capability))
                            return (null, ToolResult.Failure(ErrorCode.BridgeUnavailable, "A confirmed untitled first-save inverse is unavailable."));
                        var approved = FirstSaveWriteRequest.Parse(prior.Approval.Value);
                        if (approved.ChangeId != prior.Id || approved.OwnerSessionId != prior.Owner.SessionId ||
                            approved.Plan.Scope.Instance != instance || prior.Report is not { } receipt ||
                            !Guid.TryParse(ReceiptText(receipt, "lease"), out var lease) || lease == Guid.Empty ||
                            ReceiptText(receipt, "manifestSha256") is not { } seal || !IsSha256(seal) ||
                            approved.Plan.Scope.Direction == FirstSaveDirection.RestoreSaved)
                            throw new ArgumentException("The retained first-save approval does not match the applicable exact receipt.");
                        var direction = approved.Plan.Scope.Direction == FirstSaveDirection.Save
                            ? FirstSaveDirection.RestoreUntitled : FirstSaveDirection.RestoreSaved;
                        firstSave = new(instance, approved.Plan.Scope.Edit, direction, prior.Id, lease, seal);
                        preflight = firstSave.ToPayload();
                        (preflightTool, publicTool, summary) = (FirstSaveWriteScope.Tool, UndoTool, "Inspect first-save inverse");
                    }
                    else if (HasCreatedPartApproval(prior))
                    {
                        var approved = CreatedPartWriteRequest.Parse(prior.Approval.Value);
                        if (presenter is null || !HasCapability(supervisor, instance, supervisor.WorkerGeneration, approved.Plan.Scope.RequiredCapability))
                            return (null, ToolResult.Failure(ErrorCode.BridgeUnavailable, $"A confirmed untitled {approved.Plan.Scope.DocumentKind} restore is unavailable."));
                        if (approved.ChangeId != prior.Id || approved.OwnerSessionId != prior.Owner.SessionId ||
                            approved.Plan.Scope.Instance != instance || prior.Report is not { } receipt)
                            throw new ArgumentException("The retained untitled part approval does not match the attached generation.");
                        var lease = Guid.TryParse(ReceiptText(receipt, "lease"), out var token) && token != Guid.Empty ? token : (Guid?)null;
                        var seal = ReceiptText(receipt, "manifestSha256");
                        createdPart = new(instance, prior.Id, lease, seal, approved.Plan.Scope.Kind);
                        _ = CreatedPartWriteScope.Parse(createdPart.ToPayload());
                        preflight = createdPart.ToPayload();
                        (preflightTool, publicTool, summary) = (CreatedPartWriteScope.Tool, UndoTool, $"Inspect untitled {createdPart.DocumentKind} restore");
                    }
                    else if (HasLiveApproval(prior))
                    {
                        if (presenter is null || !HasCapability(supervisor, instance, supervisor.WorkerGeneration, LivePartWriteScope.Capability))
                            return (null, ToolResult.Failure(ErrorCode.BridgeUnavailable, "A confirmed live part restore is unavailable on the attached worker."));
                        var approved = LivePartWriteRequest.Parse(prior.Approval.Value);
                        if (approved.Plan.Scope.Edit.SaveToCurrentPath &&
                            !HasCapability(supervisor, instance, supervisor.WorkerGeneration, LivePartWriteScope.SaveCapability))
                            return (null, ToolResult.Failure(ErrorCode.BridgeUnavailable, "The worker cannot restore an explicitly saved live part."));
                        if (approved.ChangeId != prior.Id || approved.OwnerSessionId != prior.Owner.SessionId ||
                            approved.Plan.Scope.Instance != new InstanceRef(prior.Instance.Pid, prior.Instance.Started) ||
                            prior.Report is not { } receipt || ReceiptText(receipt, "manifestSha256") is not { } manifestHash ||
                            !IsSha256(manifestHash))
                            throw new ArgumentException("The retained approval does not identify the original live part change.");
                        livePart = new(instance, approved.Plan.Scope.Edit, prior.Id, approved.PlanHash, manifestHash);
                        preflight = livePart.ToPayload();
                        (preflightTool, publicTool, summary) = (LivePartWriteScope.Tool, UndoTool, "Inspect live part backup restore");
                    }
                    else
                    {
                        if (presenter is null || !HasCapability(supervisor, instance, supervisor.WorkerGeneration, WriteCapabilities.ClosedStepRestore))
                            return (null, ToolResult.Failure(ErrorCode.BridgeUnavailable, "A confirmed file restore is unavailable on the attached worker."));
                        var target = ApprovedOutput(prior, instance);
                        var verified = prior.Stages.Any(step => step.Stage == ChangeStage.Verifying) &&
                            prior.Outcome is "ok" or "restored" or "verify_failed" or "verify_incomplete";
                        var partialBatch = target.Request.NativeBatch is not null && prior.Outcome == "partial" &&
                            prior.Stages.Any(step => step.Stage == ChangeStage.Acting);
                        if (!verified && !partialBatch)
                            return (null, ToolResult.Failure(ErrorCode.StaleChange, "This change does not identify an eligible retained backup."));
                        previous = target.Request;
                        provenance = target.Package;
                        if (previous.LoadedPrior is not null &&
                            !HasCapability(supervisor, instance, supervisor.WorkerGeneration, WriteCapabilities.LoadedAssemblyRestore))
                            return (null, ToolResult.Failure(ErrorCode.BridgeUnavailable, "The attached worker cannot restore the retained loaded assembly pair."));
                        if (previous.LoadedPrior is { Interrupted: true } &&
                            instance != new InstanceRef(prior.Instance.Pid, prior.Instance.Started))
                            return (null, ToolResult.Failure(ErrorCode.StaleChange, "The interrupted loaded restore requires the original SolidWorks generation."));
                        if (previous.NativePart &&
                            !HasCapability(supervisor, instance, supervisor.WorkerGeneration, WriteCapabilities.NativeClosedPart))
                            return (null, ToolResult.Failure(ErrorCode.BridgeUnavailable, "The attached worker cannot restore a closed native part."));
                        if (previous.NativeBatch is not null &&
                            !HasCapability(supervisor, instance, supervisor.WorkerGeneration, WriteCapabilities.NativeClosedPartBatch))
                            return (null, ToolResult.Failure(ErrorCode.BridgeUnavailable, "The attached worker cannot restore a batch of closed native parts."));
                        if (previous.NativeClosure is not null &&
                            !HasCapability(supervisor, instance, supervisor.WorkerGeneration, WriteCapabilities.NativePartClosure))
                            return (null, ToolResult.Failure(ErrorCode.BridgeUnavailable, "The attached worker cannot restore a linked native part."));
                        if (previous.NativeOutput &&
                            !HasCapability(supervisor, instance, supervisor.WorkerGeneration, WriteCapabilities.PackagedStepImport))
                            return (null, ToolResult.Failure(ErrorCode.BridgeUnavailable, "The attached worker cannot restore a created native part."));
                        if (provenance is not null &&
                            !HasCapability(supervisor, instance, supervisor.WorkerGeneration, PackagedCapability(provenance)))
                            return (null, ToolResult.Failure(ErrorCode.BridgeUnavailable, "The attached worker cannot restore this packaged file write."));
                        preflight = previous.ToPayload();
                        (preflightTool, publicTool, summary) = (WriteRecoveryRequest.RestorePreviewTool, UndoTool, "Inspect backup restore scope");
                    }
                }
                var owner = new ChangeOwner(session.SessionId, session.DisplayClient);
                var frozen = JsonSerializer.SerializeToElement(new
                {
                    original = request.Original,
                    scope = preflight,
                    package = provenance,
                    code = packagedExport?.Code,
                });
                if (!changes.TryAdmit(owner, new ChangeInstance(instance.Pid, instance.Start), publicTool,
                        summary, frozen, out var admitted))
                    return (null, Busy(HeldWrite.From(admitted)));
                admittedId = admitted.Id;
                changes.Advance(admitted.Id, ChangeStage.Queued, ChangeStage.Preflight);
                var job = slot.Scheduler.Submit(new JobRequest(session.SessionId, preflightTool, JobKind.Tool,
                    preflight, session.Caller, ToolDispatcher.ReadToolDeadlines));
                var running = new RunningWrite(admitted.Id, job, session, instance, export, previous, package,
                    packagedExport, provenance, request.Original, supervisor.WorkerGeneration)
                { LivePart = livePart, CreatedPart = createdPart, FirstSave = firstSave };
                _running = running;
                running.Completion = CompleteAsync(running);
                return (running, null);
            }
            catch (Exception error) when (IsLedgerFailure(error)) { return (null, PersistenceFailure(error, admittedId)); }
            catch (ArgumentException error)
            {
                return (null, ToolResult.Failure(ErrorCode.StaleChange, error.Message));
            }
            catch (ObjectDisposedException)
            {
                var shuttingDown = ToolResult.Failure(ErrorCode.Cancelled, "SW-Agent shut down before an export could be dispatched.");
                if (admittedId is null)
                    return (null, shuttingDown);
                try { return (null, changes.Finish(admittedId, ChangeStage.Preflight, "cancelled", undoAvailable: false, shuttingDown).ToResult()); }
                catch (Exception error) when (IsLedgerFailure(error)) { return (null, PersistenceFailure(error, admittedId)); }
            }
        }
    }

    private async Task<ToolResult> CompleteAsync(RunningWrite running)
    {
        try
        {
            var check = await JobResultAsync(running.Job).ConfigureAwait(false);
            if (running.Cancellation.IsCancellationRequested)
                return Finish(running, ChangeStage.Preflight, Cancelled());
            if (!check.Ok)
                return Finish(running, ChangeStage.Preflight, check);
            if (running.Job.Request.Tool == DocumentWriteInspection.Tool)
                return Finish(running, ChangeStage.Preflight, ToolResult.Failure(ErrorCode.PreflightFailed,
                    "The document inspection returned without a supported write route."));
            var capability = running.FirstSave is not null ? FirstSaveWriteScope.Capability :
                running.CreatedPart is { } createdCapability ? createdCapability.RequiredCapability :
                running.LivePart is not null ? LivePartWriteScope.Capability :
                running.Package is not null ? WriteCapabilities.PackageStepDryRun :
                running.Export?.NativeBatch == true || running.PreviousOutput?.NativeBatch is not null ? WriteCapabilities.NativeClosedPartBatch :
                running.Export?.NativeEdit is not null || running.PreviousOutput?.NativePart == true ? WriteCapabilities.NativeClosedPart :
                running.PreviousOutput is null ? WriteCapabilities.ClosedStep : WriteCapabilities.ClosedStepRestore;
            if (!HasCurrentCapability())
                return Finish(running, ChangeStage.Preflight, ToolResult.Failure(ErrorCode.BridgeUnavailable,
                    "Preflight finished, but the guarded write executor is unavailable.")
                    .WithField("preflight", check.ToJson()));
            PreparedWrite prepared;
            try
            {
                var observed = check.ToJson();
                if (running.PackagedExport is { Scope.NativeEdit.UpgradeVersion: true } upgrade &&
                    observed["closedStepInputs"] is { } upgradeEvidence && ClosedStepInputs.Read(upgradeEvidence) is { Version: { } version } upgradeInputs &&
                    PathIdentity.Comparer.Equals(upgradeInputs.Source, upgrade.Scope.Targets.Single()) &&
                    version.Saved > 0 && version.Latest >= version.Saved && (upgrade.DryRun || version.IsCurrent))
                    return Finish(running, ChangeStage.Preflight, ToolResult.Success(version.IsCurrent
                        ? "The closed part already uses the current file version." : "Planned the closed part file-version upgrade.",
                        ("source", upgradeInputs.Source), ("savedVersion", version.Saved), ("writerVersion", version.Latest),
                        ("dryRun", upgrade.DryRun), ("skipped", version.IsCurrent)));
                prepared = running.FirstSave is { } firstSave ? PrepareFirstSave(running, firstSave, observed) :
                    running.CreatedPart is { } created ? PrepareCreatedPart(running, created, observed) :
                    running.LivePart is { } livePart ? PrepareLivePart(running, livePart, observed) :
                    running.Package is { } package ? PreparePackage(running, package, observed) :
                    running.PreviousOutput is { } previous ? PrepareRestore(running, previous, observed) : PrepareExport(running, observed);
            }
            catch (Exception error) when (error is ArgumentException or JsonException)
            {
                return Finish(running, ChangeStage.Preflight, ToolResult.Failure(ErrorCode.PreflightFailed, error.Message));
            }
            if (!HasCurrentCapability())
                return Finish(running, ChangeStage.Preflight,
                    ToolResult.Failure(ErrorCode.BridgeUnavailable, "The attached worker cannot safely execute the observed write scope."));
            var expected = ChangeStage.Preflight;
            if (prepared.Display is { } display)
            {
                if (presenter is null)
                    return Finish(running, expected, ToolResult.Failure(ErrorCode.BridgeUnavailable, "The required write approval could not be displayed."));
                lock (_gate)
                {
                    if (running.Cancellation.IsCancellationRequested)
                        return Finish(running, expected, Cancelled());
                    changes.Advance(running.Id, expected, ChangeStage.Confirming, prepared.Payload);
                    expected = ChangeStage.Confirming;
                }
#if DEBUG
                display = display with
                {
                    TestBinding = (prepared.Nonce, running.Instance),
                    TestCreatedDocument = running.CreatedPart is { Kind: { } type, PriorChangeId: { } prior } createdScope
                        ? new(type, prior, createdScope.PriorLease?.ToString("D") ?? createdScope.PriorManifestHash!) : null,
                };
#endif
                if (await RequestApprovalAsync(running, display).ConfigureAwait(false) is { } dismissed)
                    return Finish(running, expected, dismissed);
            }

            Job actJob;
            lock (_gate)
            {
                if (running.Cancellation.IsCancellationRequested)
                    return Finish(running, expected, Cancelled());
                if (!HasCurrentCapability())
                    return Finish(running, expected,
                        ToolResult.Failure(ErrorCode.SwLost, "The bound SolidWorks generation or executable capability changed after preflight."));
                changes.Advance(running.Id, expected, ChangeStage.Backup,
                    approval: expected == ChangeStage.Preflight ? prepared.Payload : null);
                try
                {
                    var minutes = running.LoadedAssembly is not null ? 10 :
                        running.LivePart is not null || running.CreatedPart is not null || running.FirstSave is not null
                        ? (running.LivePart?.PriorChangeId ?? running.CreatedPart?.PriorChangeId ?? running.FirstSave?.PriorChangeId) is null &&
                            running.Original.TryGetProperty("timeoutMinutes", out var timeoutMinutes)
                            ? timeoutMinutes.GetInt32()
                            : 10
                        : running.Package?.TimeoutMinutes ?? running.PackagedExport?.TimeoutMinutes;
                    var deadlines = minutes is { } timeout
                        ? new JobDeadlines(checked(timeout * 60_000), ToolDispatcher.ReadToolDeadlines.OpenMs)
                        : ToolDispatcher.ReadToolDeadlines;
                    actJob = slot.Scheduler.Submit(new JobRequest(running.Session.SessionId, prepared.Tool, JobKind.Tool,
                        prepared.Payload, running.Session.Caller, deadlines));
                }
                catch (ObjectDisposedException)
                {
                    return Finish(running, ChangeStage.Backup, ToolResult.Failure(ErrorCode.Cancelled,
                        "SW-Agent shut down before the export was dispatched."));
                }
                running.Boundary = new WriteBoundaryIdentity(actJob.Id, running.Id, running.Session.SessionId, running.Instance,
                    prepared.Nonce, prepared.PlanHash);
                running.Job = actJob;
            }
            return FinishAct(running, await JobResultAsync(actJob).ConfigureAwait(false));

            bool HasCurrentCapability()
            {
                var state = slot.Supervisor.Snapshot();
                return HasCapability(state, running.Instance, running.WorkerGeneration, capability) &&
                    (running.LoadedAssembly is null || HasCapability(state, running.Instance, running.WorkerGeneration,
                        WriteCapabilities.LoadedAssemblyRestore)) &&
                    (running.LivePart?.Edit.SaveToCurrentPath != true || HasCapability(state, running.Instance,
                        running.WorkerGeneration, LivePartWriteScope.SaveCapability)) &&
                    (running.NativeClosure is null || HasCapability(state, running.Instance, running.WorkerGeneration, WriteCapabilities.NativePartClosure)) &&
                    (running.Export?.ScriptRoles is null || HasCapability(state, running.Instance, running.WorkerGeneration, WriteCapabilities.ScopedFileScripts)) &&
                    (running.Provenance is not { } provenance || HasCapability(state, running.Instance, running.WorkerGeneration,
                        PackagedCapability(provenance))) &&
                    (running.Export?.AllowLiveSource != true || HasCapability(state, running.Instance, running.WorkerGeneration, WriteCapabilities.OpenStepSource)) &&
                    (!running.UsesPreferences || HasCapability(state, running.Instance, running.WorkerGeneration, WriteCapabilities.ClosedStepPreferences));
            }
        }
        catch (Exception error) when (IsLedgerFailure(error)) { return PersistenceFailure(error, running.Id); }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_running, running))
                    _running = null;
                running.Cancellation.Dispose();
            }
            WorkerChanged();
        }
    }

    public string? CommitBoundary(WriteBoundaryRequest transition)
    {
        lock (_gate)
        {
            if (_running is not { Boundary: { } bound } running || running.Job.IsDone ||
                running.WorkerGeneration != transition.WorkerGeneration || bound != transition.Identity)
                return "The worker request does not match the reserved approved change.";
            if (transition.Next == WriteBoundaryStage.Acting && running.Export?.AllowLiveSource == true &&
                !HasCapability(slot.Supervisor.Snapshot(), running.Instance, running.WorkerGeneration, WriteCapabilities.OpenStepSource))
                return "The worker no longer supports the bound STEP source scope.";
            if (transition.Next == WriteBoundaryStage.Acting && running.Cancellation.IsCancellationRequested)
                return "The owner cancelled before the act began.";
            var from = transition.Expected == WriteBoundaryStage.Backup ? ChangeStage.Backup : ChangeStage.Acting;
            var to = transition.Next == WriteBoundaryStage.Acting ? ChangeStage.Acting : ChangeStage.Verifying;
            if (changes.Find(bound.ChangeId)?.Stage != from)
                return "The durable change stage has already advanced or no longer matches.";
            changes.Advance(bound.ChangeId, from, to);
            return null;
        }
    }

    private PreparedWrite PrepareExport(RunningWrite running, JsonObject observed)
    {
        var allowsLiveSource = running.Export?.AllowLiveSource == true;
        var sourceOpen = false;
        var reportsSourceMode = observed.TryGetPropertyValue("sourceOpen", out var sourceKind);
        if ((reportsSourceMode && (sourceKind is not JsonValue value || !value.TryGetValue(out sourceOpen))) ||
            (!reportsSourceMode && allowsLiveSource) || (sourceOpen && !allowsLiveSource))
            throw new ArgumentException("The observed STEP source mode and its evidence do not match the requested scope.");
        if (running.Export?.NativeBatch == true)
            return PrepareNativeBatch(running, observed);
        if (running.Export?.StepFileName is not { } leaf || observed["closedStepInputs"] is not { } node ||
            ClosedStepInputs.Read(node) is not { } inputs || !string.Equals(inputs.FileName, leaf, StringComparison.Ordinal))
            throw new ArgumentException("This executor supports only the guarded compiled single-part STEP route with complete file evidence.");
        if (sourceOpen != (inputs.LiveSourceToken is not null))
            throw new ArgumentException("The observed STEP source mode and its evidence do not match the requested scope.");
        var package = running.PackagedExport;
        var code = package?.Code ?? running.Original.GetProperty("code").GetString()!;
        var plan = new ClosedStepPlan(running.Instance, code, inputs.Source, inputs.SourceState, inputs.OutputFolder,
            inputs.OutputIdentity, leaf, inputs.ExistingOutput, "Default", inputs.OutputTree, package?.Provenance,
            running.Export?.NativeEdit, NativeClosure: inputs.NativeClosure, ScriptRoles: running.Export?.ScriptRoles,
            LiveSourceToken: inputs.LiveSourceToken, Version: inputs.Version);
        var requestedSource = running.Export?.NeutralSource ?? running.Export?.Targets.SingleOrDefault();
        if (!PathIdentity.Comparer.Equals(plan.Source, requestedSource) ||
            !PathIdentity.Comparer.Equals(plan.OutputFolder, running.Export?.OutputFolder))
            throw new ArgumentException("The observed file scope differs from the requested paths.");
        var linkedPackage = package?.Provenance.Id == PackagedFileProvenance.LinkedDimensionScriptId;
        if (package is not null && linkedPackage != (plan.NativeClosure is not null))
            throw new ArgumentException("The observed native dependency scope differs from the reviewed package profile.");
        if (plan.ImportsPart != (running.Export?.NeutralSource is not null))
            throw new ArgumentException("The observed source differs from the approved file profile.");
        var nonce = Guid.NewGuid();
        var intent = new WriteActRequest(running.Id, running.Session.SessionId, nonce.ToString("N"), plan.ComputeHash(), plan);
        var payload = intent.ToPayload();
        _ = WriteActRequest.Parse(payload);
        running.NativeClosure = plan.NativeClosure;
        // The package identity binds the verified input profile, including whether linked parts are supported.
        var revision = slot.Supervisor.Snapshot().Connection?.Revision;
        if ((plan.NativeClosure?.Members.Count ?? 1) <= 20 && package is { Provenance.Irreversible: false } &&
            Version.TryParse(revision, out var version) &&
            package.Provenance.IsVerifiedOn(version.Major))
            return new(WriteActRequest.Tool, payload, nonce, intent.PlanHash, Display: null);
        var destination = Path.Combine(plan.OutputFolder, leaf);
        if (plan.NativeEdit is { } native)
        {
            var nativePurpose = package is null ? running.Original.GetProperty("purpose").GetString()! :
                $"{package.Title} · {package.Provenance.Id} ({package.Provenance.PackageVersion})";
            if (package?.Provenance.Irreversible == true)
                nativePurpose += " The package declares irreversible effects.";
            nativePurpose += native.UpgradeVersion ? $" · Upgrade file version {plan.Version!.Value.Saved} to {plan.Version.Value.Latest}." : native.Feature switch
            {
                { Operation: ClosedPartFeatureEdit.Rename } feature => $" · Rename {feature.Name} to {feature.Destination}.",
                { } feature => $" · Put {feature.Name} into new folder {feature.Destination}.",
                _ => FormattableString.Invariant($" · {native.Dimension} → {native.Metres:G17} m."),
            };
            var nativePaths = new List<WriteApprovalPath>
            {
                new("Closed part to back up and replace", destination, plan.SourceState.Sha256),
            };
            if (plan.NativeClosure is { } closure)
                nativePaths.AddRange(closure.Members.Skip(1).Select(member =>
                    new WriteApprovalPath("Referenced part to back up and preserve", member.Path, member.State.Sha256)));
            var nativeReview = Approval(running, "modifies-models", nativePurpose, native.UpgradeVersion ? "Upgrade" : "Edit", destination, code,
                nativePaths, plan.OutputFolder, intent.PlanHash, plan.NativeClosure?.Members.Count ?? 1);
            return new(WriteActRequest.Tool, payload, nonce, intent.PlanHash, nativeReview);
        }
        var paths = new List<WriteApprovalPath>
        {
            new(plan.ImportsPart ? "STEP input to back up and preserve" :
                sourceOpen ? "Open source (current geometry, including unsaved changes)" : "Closed source", plan.Source,
                sourceOpen ? null : plan.SourceState.Sha256),
            new(plan.ImportsPart ? "Create native part" : plan.ExistingOutput is null ? "Create STEP" : "Replace STEP", destination, plan.ExistingOutput?.Sha256),
        };
        if (sourceOpen)
            paths.Insert(1, new("Saved source file to back up and preserve", plan.Source, plan.SourceState.Sha256));
        AddSiblingApprovalPaths(paths, plan.OutputFolder, leaf, plan.OutputTree);
        var purpose = package is null ? running.Original.GetProperty("purpose").GetString()! :
            $"{package.Title} · {package.Provenance.Id} ({package.Provenance.PackageVersion})";
        if (package?.Provenance.Irreversible == true)
            purpose += " The package declares irreversible effects.";
        if (plan.StepProtocol is { } protocol)
            purpose += FormattableString.Invariant($" · STEP protocol AP{protocol}.");
        var review = Approval(running, "writes-new-files", purpose,
            plan.ExistingOutput is null ? "Create" : "Replace", destination, code, paths, plan.OutputFolder, intent.PlanHash)
            with { LiveSourceToken = plan.LiveSourceToken };
        return new(WriteActRequest.Tool, payload, nonce, intent.PlanHash, review);
    }

    private PreparedWrite PrepareLivePart(RunningWrite running, LivePartWriteScope scope, JsonObject observed)
    {
        if (observed[LivePartWriteRequest.ApprovalField] is not { } evidence ||
            LivePartWritePlan.Read(evidence) is not { } plan || plan.Scope != scope)
            throw new ArgumentException("The observed live target differs from the requested scope.");
        var nonce = Guid.NewGuid();
        var intent = new LivePartWriteRequest(running.Id, running.Session.SessionId, nonce.ToString("N"), plan.ComputeHash(), plan);
        var payload = intent.ToPayload();
        _ = LivePartWriteRequest.Parse(payload);
        if (scope.PriorChangeId is not { } previous)
        {
            var save = scope.Edit.SaveToCurrentPath ? Approval(running, "modifies-models",
                $"Save the current in-memory part to its existing path. The approved driving length is {DescribeRestoreLength(plan.LiveMetres)}.",
                "Save", scope.Edit.Target, LivePartDimensionEdit.SaveCode,
                [new("Save this open part in place", scope.Edit.Target, plan.Disk.Sha256),
                 new("Separate saved and live archives", Path.Combine(backupsDirectory, running.Id), null)],
                Path.GetDirectoryName(scope.Edit.Target)!, intent.PlanHash, 1) : null;
            return new(LivePartWriteRequest.Tool, payload, nonce, intent.PlanHash, save);
        }

        var target = scope.Edit.Target;
        var history = Path.Combine(backupsDirectory, previous);
        var current = Path.Combine(backupsDirectory, running.Id);
        var restoreLive = Path.Combine(history, "live-baseline.SLDPRT");
        var restoreDisk = plan.RestoreLive == plan.RestoreDisk ? restoreLive : Path.Combine(history, "backup.SLDPRT");
        var restoreLength = DescribeRestoreLength(plan.RestoreMetres!.Value);
        var purpose = plan.LiveMetres == plan.RestoreMetres
            ? $"Close and reopen the part at its current path and replace its saved file with the archived version. " +
              $"The visible part will show {scope.Edit.Dimension} at {restoreLength}" +
              (plan.RestoreDirty ? " with unsaved changes." : ".")
            : $"Close and reopen the part at its current path. Replace its saved file and restore {scope.Edit.Dimension} " +
              $"from {DescribeRestoreLength(plan.LiveMetres)} to {restoreLength}.";
        if (plan.Dirty)
            purpose += " Unsaved content in the current window will be displaced and backed up.";
        if (plan.RestoreDirty)
            purpose += " Reapply the archived dimension in memory after reopening the saved file.";
        var review = Approval(running, "restore live part from backup", purpose, "Restore", target, null,
        [
            new("Close and reopen", target, plan.Disk.Sha256),
            new("Saved file to publish", restoreDisk, plan.RestoreDisk!.Sha256),
            new("Live state to restore", restoreLive, plan.RestoreLive!.Sha256),
            new("Recoverable saved file before restore", Path.Combine(current, "backup.SLDPRT"), plan.Disk.Sha256),
            new("Recoverable live copy before restore", Path.Combine(current, "live-baseline.SLDPRT"), null),
        ], Path.GetDirectoryName(target)!, intent.PlanHash, 1);
        return new(LivePartWriteRequest.Tool, payload, nonce, intent.PlanHash, review);
    }

    private PreparedWrite PrepareCreatedPart(RunningWrite running, CreatedPartWriteScope scope, JsonObject observed)
    {
        if (observed[CreatedPartWriteRequest.ApprovalField] is not { } evidence)
            throw new ArgumentException("The attached worker did not return an untitled part plan.");
        var plan = CreatedPartWritePlan.Read(evidence);
        if (plan.Scope != scope)
            throw new ArgumentException("The observed untitled part differs from the requested scope.");
        var nonce = Guid.NewGuid();
        var intent = new CreatedPartWriteRequest(running.Id, running.Session.SessionId, nonce.ToString("N"), plan.ComputeHash(), plan);
        var payload = intent.ToPayload();
        if (scope.PriorChangeId is null)
            return new(CreatedPartWriteRequest.Tool, payload, nonce, intent.PlanHash, null);
        var folder = Path.Combine(backupsDirectory, scope.PriorLease is null ? scope.PriorChangeId : running.Id);
        var closing = scope.PriorLease is not null;
        var kind = scope.DocumentKind;
        var purpose = closing
            ? $"Close the exact untitled {kind}. Capture and verify its current content first so the close can be undone."
            : $"Recover the captured content into a new visible untitled {kind}. SOLIDWORKS will assign its title.";
        var review = Approval(running, $"restore untitled {kind} from backup", purpose, closing ? "Close" : "Recover",
            plan.Title, null, [new(closing ? $"{char.ToUpperInvariant(kind[0])}{kind[1..]} to close" : $"Previously closed {kind}", plan.Title, null),
                new("Private native capture", Path.Combine(folder, scope.NativeLeaf), null)], folder, intent.PlanHash, 1);
        return new(CreatedPartWriteRequest.Tool, payload, nonce, intent.PlanHash, review);
    }

    private PreparedWrite PrepareFirstSave(RunningWrite running, FirstSaveWriteScope scope, JsonObject observed)
    {
        if (observed[FirstSaveWriteRequest.ApprovalField] is not { } evidence)
            throw new ArgumentException("The worker did not return a first-save plan.");
        var plan = FirstSaveWritePlan.Read(evidence);
        if (plan.Scope != scope)
            throw new ArgumentException("The observed first-save scope differs from the requested scope.");
        var nonce = Guid.NewGuid();
        var intent = new FirstSaveWriteRequest(running.Id, running.Session.SessionId, nonce.ToString("N"), plan.ComputeHash(), plan);
        var (action, purpose) = scope.Direction switch
        {
            FirstSaveDirection.Save => ("First save",
                $"Save {plan.Title} in its existing window at {scope.Edit.Destination}. The approved destination is vacant. Existing files are protected from replacement."),
            FirstSaveDirection.RestoreUntitled => ("Restore untitled",
                $"Close {plan.Title}, move the exact saved file into backup, and recover the original content in a new visible untitled window. The current live content will be archived first."),
            _ => ("Restore saved",
                $"Close {plan.Title} and reopen a new saved window at {scope.Edit.Destination}. Restore the retained native file at the vacant destination and replay its verified later live edit if present."),
        };
        var review = Approval(running, scope.Direction == FirstSaveDirection.Save ? "writes-new-files" : "first-save inverse",
            purpose, action, scope.Edit.Destination,
            scope.Direction == FirstSaveDirection.Save ? UntitledPartFirstSave.Code : null,
            [new("Exact visible source", plan.Title, null), new("Native destination", scope.Edit.Destination, plan.CurrentDisk?.Sha256)],
            scope.Edit.OutputFolder, intent.PlanHash, 1);
        return new(FirstSaveWriteRequest.Tool, intent.ToPayload(), nonce, intent.PlanHash, review);
    }

    internal static string DescribeRestoreLength(double metres)
    {
        const decimal millimetresPerMetre = 1000;
        var culture = CultureInfo.InvariantCulture;
        var exact = metres.ToString("R", culture);
        // Shift the shortest round-tripping decimal without introducing a binary rounding artifact.
        if (decimal.TryParse(exact, NumberStyles.Float, culture, out var decimalMetres) &&
            Math.Abs(decimalMetres) <= decimal.MaxValue / millimetresPerMetre &&
            double.Parse(decimalMetres.ToString(culture), culture) == metres)
            return (decimalMetres * millimetresPerMetre).ToString("G29", culture) + " mm";
        return exact + " m";
    }

    private PreparedWrite PrepareNativeBatch(RunningWrite running, JsonObject observed)
    {
        if (observed["nativeBatchInputs"] is not JsonArray rows || observed["truncated"] is not null)
            throw new ArgumentException("The worker did not establish the complete closed native batch.");
        var files = rows.Select(row => ClosedStepInputs.Read(row ?? throw new ArgumentException("A native target is missing.")) ??
            throw new ArgumentException("The worker's native target is invalid.")).ToArray();
        if (!files.Select(file => file.Source).SequenceEqual(running.Export!.Targets, PathIdentity.Comparer))
            throw new ArgumentException("The observed native batch differs from the requested targets.");
        var code = running.Original.GetProperty("code").GetString()!;
        var first = files[0];
        var edit = running.Export.NativeEdit!;
        var plan = new ClosedStepPlan(running.Instance, code, first.Source, first.SourceState, first.OutputFolder,
            first.OutputIdentity, first.FileName, first.ExistingOutput, "Default", NativeEdit: edit, NativeBatch: files,
            ScriptRoles: running.Export.ScriptRoles);
        var nonce = Guid.NewGuid();
        var intent = new WriteActRequest(running.Id, running.Session.SessionId, nonce.ToString("N"), plan.ComputeHash(), plan);
        var payload = intent.ToPayload();
        _ = WriteActRequest.Parse(payload);
        var purpose = running.Original.GetProperty("purpose").GetString()! +
            FormattableString.Invariant($" · {edit.Dimension} → {edit.Metres:G17} m in each part.");
        var paths = files.Select(file => new WriteApprovalPath("Closed part to back up and replace", file.Source, file.SourceState.Sha256));
        var review = Approval(running, "modifies-models", purpose, "Edit", first.Source, code, paths,
            DescribeFolders(files.Select(file => file.OutputFolder)), intent.PlanHash, files.Length);
        return new(WriteActRequest.Tool, payload, nonce, intent.PlanHash, review);
    }

    private static PreparedWrite PreparePackage(RunningWrite running, PackageSubmission package, JsonObject observed)
    {
        if (observed["packageDryRunScope"] is not JsonObject scope || observed["truncated"] is not null)
            throw new ArgumentException("The worker did not establish a complete convert-step dry-run scope.");
        var plan = new PackageDryRunPlan(running.Instance, package.Binding, JsonSerializer.SerializeToElement(scope));
        var nonce = Guid.NewGuid();
        var request = new PackageDryRunActRequest(running.Id, running.Session.SessionId, nonce.ToString("N"), plan.ComputeHash(), plan);
        return new(PackageDryRunActRequest.Tool, request.ToPayload(), nonce, request.PlanHash, Display: null);
    }

    private PreparedWrite PrepareRestore(RunningWrite running, WriteRecoveryRequest previous, JsonObject observed)
    {
        if (observed["stepRestoreInputs"] is not { } node)
            throw new ArgumentException("The worker did not establish the current STEP and the archived state.");
        var inputs = StepRestoreInputs.Read(node);
        var plan = inputs.Plan with { Package = running.Provenance };
        if (plan.PriorChangeId != previous.ChangeId || plan.Instance != running.Instance ||
            plan.OutputFolder != previous.OutputFolder || plan.OutputIdentity != previous.OutputIdentity ||
            plan.FileName != previous.FileName || plan.NativePart != previous.NativePart ||
            plan.NativeOutput != previous.NativeOutput ||
            !WriteNativeClosure.Matches(plan.NativeClosure, previous.NativeClosure) ||
            plan.LoadedPrior != previous.LoadedPrior)
            throw new ArgumentException("The observed restore scope differs from the previous approved output.");
        if (previous.NativeBatch is { } earlier)
        {
            if (plan.NativeBatch is not { } batch || batch.PriorPlanHash != earlier.PlanHash ||
                !batch.Files.Select(file => file.Scope).SequenceEqual(earlier.Files))
                throw new ArgumentException("The observed restore set differs from the approved native paths.");
            return PrepareNativeBatchRestore(running, plan, observed);
        }
        if (plan.NativeBatch is not null)
            throw new ArgumentException("The worker returned an unexpected native restore set.");
        var nonce = Guid.NewGuid();
        var intent = new WriteRestoreRequest(running.Id, running.Session.SessionId, nonce.ToString("N"), plan.ComputeHash(), plan);
        var payload = intent.ToPayload();
        _ = WriteRestoreRequest.Parse(payload);
        running.NativeClosure = plan.NativeClosure;
        var target = Path.Combine(plan.OutputFolder, plan.FileName);
        var paths = new List<WriteApprovalPath>
        {
            new(plan.NativePart ? "Closed part to back up and restore" :
                plan.Current is null ? "Current STEP absent" : "Current STEP to back up", target, plan.Current?.Sha256),
        };
        if (inputs.ArchivePath is { } archive)
            paths.Add(new("Restore from backup", archive, plan.Archived?.Sha256));
        if (plan.NativeClosure is { } closure)
            paths.AddRange(closure.Members.Skip(1).Select(member =>
                new WriteApprovalPath("Referenced part to back up and preserve", member.Path, member.State.Sha256)));
        AddSiblingApprovalPaths(paths, plan.OutputFolder, plan.FileName, plan.OutputTree);
        var purpose = plan.NativePart ? $"Restore the closed native part from change {plan.PriorChangeId}." :
            $"Restore the STEP output from change {plan.PriorChangeId}.";
        if (plan.Package is { } package)
            purpose += $" Original script {package.Id} ({package.PackageVersion}).";
        if (inputs.CurrentChanged)
            purpose += " The current destination differs from the published receipt. This change takes a separate backup of the observed current state before restoring.";
        var review = Approval(running, "restore from backup", purpose,
            plan.Archived is null ? "Remove" : "Restore",
            target, null, paths, plan.OutputFolder, intent.PlanHash, plan.NativeClosure?.Members.Count ?? 1);
        return new(WriteRestoreRequest.Tool, payload, nonce, intent.PlanHash, review);
    }

    private PreparedWrite PrepareNativeBatchRestore(RunningWrite running, StepRestorePlan plan, JsonObject observed)
    {
        var files = plan.NativeBatch!.Files;
        if (observed["nativeRestoreItems"] is not JsonArray records || records.Count != files.Count || observed["truncated"] is not null)
            throw new ArgumentException("The worker did not establish every closed native restore destination.");
        var nonce = Guid.NewGuid();
        var intent = new WriteRestoreRequest(running.Id, running.Session.SessionId, nonce.ToString("N"), plan.ComputeHash(), plan);
        var payload = intent.ToPayload();
        _ = WriteRestoreRequest.Parse(payload);
        var paths = new List<WriteApprovalPath>();
        for (var i = 0; i < files.Count; i++)
        {
            var item = files[i];
            if (records[i] is not JsonObject row || row["destination"]?.GetValue<string>() != item.Scope.Destination)
                throw new ArgumentException("A displayed restore path differs from the approved native scope.");
            var changed = row["hasLaterWrite"]?.GetValue<bool>() == true;
            paths.Add(new(changed ? "Later state to back up" : "Current state to back up", item.Scope.Destination, item.Current?.Sha256));
            if (item.Archived is { } archived && row["archive"]?.GetValue<string>() is { } source)
                paths.Add(new("Restore from backup", source, archived.Sha256));
            else if (item.Archived is null)
                paths.Add(new(item.Current is null ? "Keep this path absent" : "Remove this path on restore", item.Scope.Destination, null));
            else
                throw new ArgumentException("The worker did not identify the retained archive.");
        }
        var purpose = $"Restore the closed parts from change {plan.PriorChangeId}.";
        if (plan.LoadedAssembly is { } loaded)
        {
            running.LoadedAssembly = loaded;
            paths.Add(new("Parent assembly stays open", loaded.Path, loaded.Disk.Sha256));
            purpose = $"Restore both loaded parts in place from change {plan.PriorChangeId}. " +
                $"The exact parent {Path.GetFileName(loaded.Path)} will stay open. The current native states will be retained first.";
        }
        var review = Approval(running, "restore from backup", purpose,
            "Restore", files[0].Scope.Destination, null, paths, DescribeFolders(files.Select(file => file.Scope.OutputFolder)),
            intent.PlanHash, files.Count) with { LoadedParts = running.LoadedAssembly is not null };
        return new(WriteRestoreRequest.Tool, payload, nonce, intent.PlanHash, review);
    }

    private JsonArray UnobservedLoadedItems(string change, string[] paths, bool retained)
    {
        var result = new JsonArray();
        for (var index = 0; index < paths.Length; index++)
        {
            var path = paths[index];
            result.Add(new JsonObject
            {
                ["destination"] = path,
                ["diskOutcome"] = "unobserved",
                ["liveOutcome"] = "unobserved",
                ["backup"] = retained ? Path.Combine(backupsDirectory, change, $"original-{index}{Path.GetExtension(path)}") : null,
                ["detail"] = "The worker returned no verified disk or live state for this child.",
            });
        }
        return result;
    }

    private static string DescribeFolders(IEnumerable<string> folders) => string.Join(Environment.NewLine, folders.Distinct(PathIdentity.Comparer));

    private static void AddSiblingApprovalPaths(List<WriteApprovalPath> paths, string root, string leaf,
        IReadOnlyList<WriteOutputEntry>? tree)
    {
        if (tree is null)
            return;
        foreach (var entry in tree)
        {
            if (!PathIdentity.Comparer.Equals(entry.RelativePath, leaf))
                paths.Add(new(entry.IsDirectory ? "Record existing directory" : "Back up existing sibling",
                    Path.Combine(root, entry.RelativePath), entry.Sha256));
        }
    }

    private static ApprovedStepOutput ApprovedOutput(ChangeRecord previous, InstanceRef attached)
    {
        if (previous.Approval is not { } approval)
            throw new ArgumentException("The durable change does not contain an approved output locator.");
        if (previous.Tool is SnippetRequest.Tool or VerifiedScriptRequest.PackageTool && !IsPackagedDryRun(previous))
        {
            var export = WriteActRequest.Parse(approval);
            if (export.ChangeId == previous.Id && export.OwnerSessionId == previous.Owner.SessionId &&
                export.Plan.Instance == new InstanceRef(previous.Instance.Pid, previous.Instance.Started) &&
                (export.Plan.Package is not null) == (previous.Tool == VerifiedScriptRequest.PackageTool))
                return new(new(previous.Id, attached, export.Plan.OutputFolder, export.Plan.OutputIdentity, export.Plan.FileName,
                    NativePart: export.Plan.NativeEdit is not null, NativeBatch: export.Plan.NativeBatch is { } batch
                        ? new(export.PlanHash, batch.Select(item => new WriteNativeFile(item.OutputFolder, item.OutputIdentity, item.FileName)).ToArray())
                        : null, NativeClosure: export.Plan.NativeClosure, NativeOutput: export.Plan.ImportsPart), export.Plan.Package);
        }
        else if (previous.Tool == UndoTool)
        {
            var restore = WriteRestoreRequest.Parse(approval);
            if (restore.ChangeId == previous.Id && restore.OwnerSessionId == previous.Owner.SessionId &&
                restore.Plan.Instance == new InstanceRef(previous.Instance.Pid, previous.Instance.Started))
                return new(new(previous.Id, attached, restore.Plan.OutputFolder, restore.Plan.OutputIdentity, restore.Plan.FileName,
                    restore.Plan.NativePart, NativeBatch: restore.Plan.NativeBatch is { } batch
                        ? new(restore.PlanHash, batch.Files.Select(item => item.Scope).ToArray()) : null,
                    NativeClosure: restore.Plan.NativeClosure, NativeOutput: restore.Plan.NativeOutput,
                    LoadedPrior: restore.Plan.LoadedAssembly is { } assembly && restore.Plan.NativeBatch?.Files is [var first, var second]
                        ? new(assembly.Path, first, second, previous.Outcome == "partial", assembly.Disk, assembly.LiveContentSha256) : null), restore.Plan.Package);
        }
        throw new ArgumentException("The retained approval does not match the published file change.");
    }

    private WriteApproval Approval(RunningWrite running, string effect, string purpose, string action, string destination,
        string? code, IEnumerable<WriteApprovalPath> paths, string outputFolder, string planHash, int partCount = 0)
    {
        var caller = running.Session.Caller.Kind == CallerPlatform.Wsl ? $"WSL · {running.Session.Caller.Distro}" : "Windows";
        return new(running.Id, running.Session.DisplayClient, caller, effect, purpose, action, destination,
            code, [.. paths], outputFolder, Path.Combine(backupsDirectory, running.Id), planHash, partCount);
    }

    private async Task<ToolResult?> RequestApprovalAsync(RunningWrite running, WriteApproval review)
    {
        var operation = running.FirstSave is not null ? "first-save operation" :
            running.CreatedPart is not null ? "untitled part restore" :
            running.LoadedAssembly is not null ? "loaded assembly restore" :
            running.LivePart is null ? "STEP change" : "live part restore";
        using var expires = new CancellationTokenSource(approvalTimeout ?? TimeSpan.FromMinutes(10), time);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(expires.Token, running.Cancellation.Token);
        try
        {
            var accepted = await presenter!.PresentAsync(review, cancellation.Token).ConfigureAwait(false);
            cancellation.Token.ThrowIfCancellationRequested();
            return accepted ? null : ToolResult.Failure(ErrorCode.NotConfirmed, $"The {operation} was declined.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return running.Cancellation.IsCancellationRequested ? Cancelled() :
                ToolResult.Failure(ErrorCode.NotConfirmed, $"The {operation} confirmation expired.");
        }
        catch (InvalidOperationException error)
        {
            log.Event("write.confirmationFailed", $"{running.Id}: {error.Message}");
            return ToolResult.Failure(ErrorCode.BridgeUnavailable, $"The {operation} confirmation could not be displayed.");
        }
    }

    private ToolResult FinishAct(RunningWrite running, ToolResult result)
    {
        var stage = changes.Find(running.Id)?.Stage ?? throw new IOException("The approved change record disappeared.");
        if (running.FirstSave is { } firstSave)
            return FinishFirstSave(running, firstSave, stage, result);
        if (running.LoadedAssembly is { } loaded)
        {
            if (stage == ChangeStage.Backup)
                return Finish(running, stage, result.Ok
                    ? ToolResult.Failure(ErrorCode.VerifyIncomplete, "The loaded assembly restore did not acknowledge the act boundary.")
                    : result);
            var receipt = result.ToJson();
            var paths = running.PreviousOutput!.NativeBatch!.Files.Select(file => file.Destination).ToArray();
            if (result.Ok && stage == ChangeStage.Verifying && ReceiptText(receipt, "stage") == "verified" &&
                ReceiptText(receipt, "parent") == loaded.Path && ReceiptText(receipt, "planHash") == running.Boundary?.PlanSha256 &&
                MatchesItemPaths(receipt, running.Id, paths, "verified"))
            {
                var canUndo = running.PreviousOutput.LoadedPrior?.Interrupted != true;
                return changes.Finish(running.Id, stage, "restored", canUndo,
                    canUndo ? WithUndoRoute(result, running.Id) : WithBackupDirectory(result, running.Id)).ToResult();
            }
            var compensated = result.Ok && ReceiptText(receipt, "stage") == "compensated" &&
                ReceiptText(receipt, "planHash") == running.Boundary?.PlanSha256 &&
                MatchesItemPaths(receipt, running.Id, paths, "compensated");
            var report = WithBackupDirectory(ToolResult.Failure(ErrorCode.VerifyIncomplete,
                compensated ? "The loaded assembly restore failed and was compensated." :
                    "The loaded assembly restore has an unresolved state. Review the observed state and retained copies for each item.")
                .WithField("observed", receipt), running.Id);
            var canRetry = !compensated && running.PreviousOutput.LoadedPrior?.Interrupted != true &&
                result.Ok && ReceiptText(receipt, "stage") == "partial" && ReceiptText(receipt, "parent") == loaded.Path &&
                ReceiptText(receipt, "planHash") == running.Boundary?.PlanSha256 &&
                receipt["parentStillMatches"]?.GetValue<bool>() == true &&
                MatchesItemPaths(receipt, running.Id, paths, "partial") && receipt["items"] is JsonArray partialItems &&
                partialItems.OfType<JsonObject>().All(item => ReceiptText(item, "diskOutcome") is "untouched" or "put_back" or "replaced");
            canRetry |= running.PreviousOutput.LoadedPrior?.Interrupted != true &&
                result.Error is ErrorCode.Cancelled or ErrorCode.Timeout &&
                File.Exists(Path.Combine(backupsDirectory, running.Id, "in-place-intent.json"));
            if (!result.Ok)
                report = report.WithField("parent", loaded.Path)
                    .WithField("items", UnobservedLoadedItems(running.Id, paths,
                        retained: File.Exists(Path.Combine(backupsDirectory, running.Id, "in-place-intent.json"))));
            return changes.Finish(running.Id, stage, compensated ? "failed" :
                result.Error == ErrorCode.SwLost ? "sw_lost" : "partial", canRetry,
                canRetry ? WithUndoRoute(report, running.Id) : report).ToResult();
        }
        if (running.CreatedPart is { } created)
        {
            if (stage == ChangeStage.Backup)
                return Finish(running, stage, result.Ok
                    ? ToolResult.Failure(ErrorCode.VerifyIncomplete, "The worker did not acknowledge the untitled part act boundary.")
                    : result);
            var receipt = result.ToJson();
            if (!result.Ok || stage != ChangeStage.Verifying || ReceiptText(receipt, "stage") != "verified" ||
                ReceiptText(receipt, "changeId") != running.Id || ReceiptText(receipt, "planHash") != running.Boundary?.PlanSha256 ||
                (created.Kind is not null && ReceiptText(receipt, "documentKind") != created.Kind) ||
                string.IsNullOrWhiteSpace(ReceiptText(receipt, "title")) ||
                (created.PriorLease is null
                    ? !Guid.TryParse(ReceiptText(receipt, "lease"), out var lease) || lease == Guid.Empty
                    : !IsSha256(ReceiptText(receipt, "manifestSha256"))))
                return FinishInterruptedCreatedPart(running.Id, stage, result.Ok
                    ? ToolResult.Failure(ErrorCode.VerifyIncomplete, "The worker receipt does not verify the approved untitled part.")
                    : result);
            return changes.Finish(running.Id, stage, created.PriorChangeId is null ? "ok" : "restored",
                undoAvailable: true, WithUndoRoute(result, running.Id)).ToResult();
        }
        if (running.LivePart is { } part)
        {
            if (stage == ChangeStage.Backup)
                return Finish(running, stage, result.Ok
                    ? ToolResult.Failure(ErrorCode.VerifyIncomplete, "The worker did not acknowledge the live part act boundary.")
                    : result);
            var receipt = result.ToJson();
            if (!result.Ok || stage != ChangeStage.Verifying || ReceiptText(receipt, "stage") != "verified" ||
                ReceiptText(receipt, "planHash") != running.Boundary?.PlanSha256 ||
                ReceiptText(receipt, "changeId") != running.Id ||
                !IsSha256(ReceiptText(receipt, "manifestSha256")) ||
                !PathIdentity.Comparer.Equals(ReceiptText(receipt, "target"), part.Edit.Target))
                return FinishInterruptedLive(running.Id, stage, result.Ok
                    ? ToolResult.Failure(ErrorCode.VerifyIncomplete, "The worker receipt does not verify the approved live part.")
                    : result);
            return changes.Finish(running.Id, stage, part.PriorChangeId is null ? "ok" : "restored",
                undoAvailable: true, WithUndoRoute(result, running.Id)).ToResult();
        }
        if (running.Package is { Binding: { DryRun: true } binding })
            return FinishDryRun(running, stage, result, binding);
        if (stage == ChangeStage.Acting)
        {
            return changes.Advance(running.Id, stage, ChangeStage.NeedsRecovery, interruption: result).ToResult();
        }
        if (stage == ChangeStage.Backup && result.Ok)
            result = ToolResult.Failure(ErrorCode.VerifyIncomplete, "The worker did not acknowledge the required act and verification boundaries.");
        if (stage == ChangeStage.Verifying && !result.Ok)
        {
            if (result.Error != ErrorCode.VerifyFailed)
                result = ToolResult.Failure(ErrorCode.VerifyIncomplete, "The act ended, but verification was interrupted. Outputs and backups were retained.")
                    .WithField("interruption", result.ToJson());
            result = WithBackupDirectory(result, running.Id);
        }
        if (stage == ChangeStage.Verifying)
        {
            if (result.Ok && running.Provenance is { } package &&
                !MatchesPackagedReceipt(result.ToJson(), package, running.Boundary?.PlanSha256))
                result = ToolResult.Failure(ErrorCode.VerifyIncomplete, "The worker receipt does not verify the bound packaged STEP plan.")
                    .WithField("interruption", result.ToJson());
            var batchPaths = running.Export?.NativeBatch == true ? running.Export.Targets :
                running.PreviousOutput?.NativeBatch?.Files.Select(file => file.Destination).ToArray();
            if (result.Ok && batchPaths is not null)
            {
                var receipt = result.ToJson();
                if (ReceiptText(receipt, "stage") != "verified" ||
                    ReceiptText(receipt, "planHash") != running.Boundary?.PlanSha256 ||
                    !MatchesItemPaths(receipt, running.Id, batchPaths, "verified"))
                    result = ToolResult.Failure(ErrorCode.VerifyIncomplete, "The worker receipt does not verify all approved native files.")
                        .WithField("interruption", receipt);
            }
            if (result.Ok && running.NativeClosure is { } closure &&
                !MatchesClosureReceipt(result.ToJson(), closure, running.PreviousOutput is not null, running.Boundary?.PlanSha256))
                result = ToolResult.Failure(ErrorCode.VerifyIncomplete, "The worker receipt does not verify the approved native dependency closure.")
                    .WithField("interruption", result.ToJson());
            var report = WithPackage(WithUndoRoute(result, running.Id), running.Provenance);
            return changes.Finish(running.Id, stage, report.Error?.ToWire() ?? (running.PreviousOutput is null ? "ok" : "restored"),
                undoAvailable: true, report).ToResult();
        }
        return Finish(running, stage, result);
    }

    private static bool HasLiveApproval(ChangeRecord change) => change.Approval is { } approval &&
        approval.ValueKind == JsonValueKind.Object && approval.TryGetProperty(LivePartWriteRequest.ApprovalField, out _);

    private static bool HasCreatedPartApproval(ChangeRecord change) => change.Approval is { } approval &&
        approval.ValueKind == JsonValueKind.Object && approval.TryGetProperty(CreatedPartWriteRequest.ApprovalField, out _);

    private static bool HasFirstSaveApproval(ChangeRecord change) => change.Approval is { } approval &&
        approval.ValueKind == JsonValueKind.Object && approval.TryGetProperty(FirstSaveWriteRequest.ApprovalField, out _);

    private static bool HasLoadedAssemblyApproval(ChangeRecord change) => change.Tool == UndoTool &&
        change.Approval is { ValueKind: JsonValueKind.Object } approval &&
        approval.TryGetProperty("plan", out var plan) && plan.ValueKind == JsonValueKind.Object &&
        plan.TryGetProperty("loadedAssembly", out var loaded) && loaded.ValueKind == JsonValueKind.Object;

    private ToolResult FinishFirstSave(RunningWrite running, FirstSaveWriteScope scope, ChangeStage stage, ToolResult result)
    {
        if (stage == ChangeStage.Backup)
            return Finish(running, stage, result.Ok
                ? ToolResult.Failure(ErrorCode.VerifyIncomplete, "The worker did not acknowledge first-save act.")
                : result);
        var report = result.ToJson();
        var expectedPath = scope.Direction == FirstSaveDirection.RestoreUntitled ? "" : scope.Edit.Destination;
        if (!result.Ok || stage != ChangeStage.Verifying || ReceiptText(report, "stage") != "verified" ||
            ReceiptText(report, "changeId") != running.Id || ReceiptText(report, "planHash") != running.Boundary?.PlanSha256 ||
            !PathIdentity.Comparer.Equals(ReceiptText(report, "path"), expectedPath) ||
            !PathIdentity.Comparer.Equals(ReceiptText(report, "destination"), scope.Edit.Destination) ||
            !IsSha256(ReceiptText(report, "manifestSha256")) ||
            !Guid.TryParse(ReceiptText(report, "lease"), out var lease) || lease == Guid.Empty ||
            report["sameWindow"] is not JsonValue flag || !flag.TryGetValue<bool>(out var sameWindow) ||
            sameWindow != (scope.Direction == FirstSaveDirection.Save))
            return FinishInterruptedFirstSave(running.Id, stage, scope, result.Ok
                ? ToolResult.Failure(ErrorCode.VerifyIncomplete, "The worker did not verify the approved first-save identity transition.")
                : result);
        var canUndo = scope.Direction != FirstSaveDirection.RestoreSaved;
        return changes.Finish(running.Id, stage, scope.Direction == FirstSaveDirection.Save ? "ok" : "restored",
            canUndo, canUndo ? WithUndoRoute(result, running.Id) : WithBackupDirectory(result, running.Id)).ToResult();
    }

    private ToolResult FinishInterruptedFirstSave(string id, ChangeStage stage, FirstSaveWriteScope scope, ToolResult result)
    {
        var report = result.WithField("destination", JsonValue.Create(scope.Edit.Destination)!);
        if (scope.Direction != FirstSaveDirection.Save)
        {
            var group = scope.Direction == FirstSaveDirection.RestoreSaved ? scope.PriorChangeId! : id;
            report = report.WithField("expectedEscrow", JsonValue.Create(Path.Combine(backupsDirectory, group, "saved-escrow.SLDPRT"))!);
        }
        return FinishInterruptedCreatedPart(id, stage, report);
    }

    private ToolResult FinishInterruptedCreatedPart(string id, ChangeStage stage, ToolResult result) =>
        changes.Finish(id, stage, result.Error == ErrorCode.SwLost ? "sw_lost" : "partial",
            undoAvailable: false, WithBackupDirectory(result, id)).ToResult();

    private ToolResult FinishInterruptedLive(string id, ChangeStage stage, ToolResult result)
    {
        var lost = result.Error == ErrorCode.SwLost;
        var report = WithBackupDirectory(result, id)
            .WithField("liveBackup", JsonValue.Create(Path.Combine(backupsDirectory, id, "live-baseline.SLDPRT"))!)
            .WithField("diskBackup", JsonValue.Create(Path.Combine(backupsDirectory, id, "backup.SLDPRT"))!);
        return changes.Finish(id, stage, lost ? "sw_lost" : "partial", undoAvailable: false, report).ToResult();
    }

    private static bool IsSha256(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    private ToolResult FinishDryRun(RunningWrite running, ChangeStage stage, ToolResult result, PackageWriteBinding binding)
    {
        var body = result.ToJson();
        if (stage == ChangeStage.Acting || (result.Ok && (stage != ChangeStage.Verifying ||
            !HasDryRunSeal(body, binding, running.Boundary?.PlanSha256))))
        {
            var report = ToolResult.Failure(ErrorCode.VerifyIncomplete, "The packaged dry run did not complete verification.")
                .WithField("interruption", result.ToJson())
                .WithField("dryRun", JsonValue.Create(true)!);
            return Finish(running, stage, WithBackupDirectory(report, running.Id));
        }
        if (stage == ChangeStage.Verifying)
        {
            if (!result.Ok && result.Error != ErrorCode.VerifyFailed &&
                !(result.Error == ErrorCode.Cancelled && HasVerifiedCancellation(body)))
                result = ToolResult.Failure(ErrorCode.VerifyIncomplete, "Verification of the packaged dry run was interrupted.")
                    .WithField("interruption", result.ToJson());
            result = WithBackupDirectory(result, running.Id);
        }
        return Finish(running, stage, result.ToJson()["dryRun"] is null
            ? result.WithField("dryRun", JsonValue.Create(true)!) : result);
    }

    private static bool HasDryRunSeal(JsonObject receipt, PackageWriteBinding binding, string? planHash) =>
        receipt["dryRun"] is JsonValue dry && dry.TryGetValue<bool>(out var isDry) && isDry &&
        receipt["verification"] is JsonObject verification && ReceiptText(verification, "expectedDiff") == "empty" &&
        MatchesPackage(receipt, PackageWriteBinding.SupportedId, binding.PackageVersion,
            binding.ManifestSha256, binding.ScriptSha256, planHash);

    private static bool HasVerifiedCancellation(JsonObject receipt) => receipt["findings"] is JsonArray findings &&
        findings.OfType<JsonObject>().Any(finding =>
            finding["kind"] is JsonValue kind && kind.TryGetValue<string>(out var value) && value == "dryRunVerified");

    private static string PackagedCapability(PackagedFileProvenance package) => package.Id switch
    {
        PackagedFileProvenance.ImportPartScriptId => WriteCapabilities.PackagedStepImport,
        PackagedFileProvenance.NativeDimensionScriptId => WriteCapabilities.PackagedNativeClosedPart,
        PackagedFileProvenance.UpgradePartScriptId => WriteCapabilities.PackagedNativeUpgrade,
        PackagedFileProvenance.LinkedDimensionScriptId => WriteCapabilities.NativePartClosure,
        PackagedFileProvenance.RenameScriptId or PackagedFileProvenance.GroupScriptId => WriteCapabilities.PackagedNativeFeature,
        PackagedFileProvenance.ScriptId or PackagedFileProvenance.PreferenceScriptId => WriteCapabilities.PackagedStepExport,
        _ => WriteCapabilities.ScopedFileScripts,
    };

    private static bool MatchesPackagedReceipt(JsonObject receipt, PackagedFileProvenance package, string? planHash)
        => MatchesPackage(receipt, package.Id, package.PackageVersion,
            package.ManifestSha256, package.ScriptSha256, planHash);

    private static bool MatchesPackage(JsonObject receipt, string id, string version, string manifestSha256, string scriptSha256, string? planHash)
        => planHash is not null && ReceiptText(receipt, "stage") == "verified" && ReceiptText(receipt, "planHash") == planHash &&
            ReceiptText(receipt, "scriptId") == id && ReceiptText(receipt, "packageVersion") == version &&
            ReceiptText(receipt, "manifestSha256") == manifestSha256 && ReceiptText(receipt, "scriptSha256") == scriptSha256;

    private static string? ReceiptText(JsonObject receipt, string key) =>
        receipt[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool MatchesClosureReceipt(JsonObject receipt, WriteNativeClosure scope, bool restore, string? planHash)
    {
        if (planHash is null || ReceiptText(receipt, "stage") != "verified" ||
            ReceiptText(receipt, "planHash") != planHash || receipt["nativeClosure"] is not JsonArray files)
            return false;
        var members = restore ? scope.Members.Skip(1).ToArray() : scope.Members;
        return files.Count == members.Count && files.Zip(members).All(pair =>
            pair.First is JsonObject node && PathIdentity.Comparer.Equals(ReceiptText(node, "path"), pair.Second.Path) &&
            node["state"] is JsonObject state && ReceiptText(state, "sha256") == pair.Second.State.Sha256);
    }

    private static bool MatchesItemPaths(JsonObject receipt, string changeId, IEnumerable<string> paths, string? expectedStage)
    {
        if (ReceiptText(receipt, "changeId") != changeId || receipt["items"] is not JsonArray items)
            return false;
        var rows = items.OfType<JsonObject>().ToArray();
        return rows.Length == items.Count && (expectedStage is null || rows.All(row => ReceiptText(row, "stage") == expectedStage)) &&
            rows.Select(row => ReceiptText(row, "destination")).SequenceEqual(paths, PathIdentity.Comparer);
    }

    private static bool IsPackagedDryRun(ChangeRecord record) => record.Tool == VerifiedScriptRequest.PackageTool &&
        record.Approval is { ValueKind: JsonValueKind.Object } approval && approval.TryGetProperty("plan", out var plan) && plan.ValueKind == JsonValueKind.Object &&
        plan.TryGetProperty("package", out var package) && package.ValueKind == JsonValueKind.Object &&
        package.TryGetProperty("dryRun", out var dryRun) && dryRun.ValueKind == JsonValueKind.True;

    private ToolResult Finish(RunningWrite running, ChangeStage stage, ToolResult report) =>
        changes.Finish(running.Id, stage, report.Error?.ToWire() ?? "ok", undoAvailable: false, WithPackage(report, running.Provenance)).ToResult();

    private static ToolResult WithPackage(ToolResult result, PackagedFileProvenance? package)
    {
        if (package is null)
            return result;
        var body = result.ToJson();
        body["scriptId"] = package.Id;
        body["packageVersion"] = package.PackageVersion;
        body["manifestSha256"] = package.ManifestSha256;
        body["scriptSha256"] = package.ScriptSha256;
        return ToolResult.FromPersisted(body, result.Error);
    }

    private ToolResult WithBackupDirectory(ToolResult report, string changeId) => report.ToJson()["backupDir"] is null
        ? report.WithField("backupDir", JsonValue.Create(Path.Combine(backupsDirectory, changeId))!) : report;

    private ToolResult WithUndoRoute(ToolResult report, string changeId)
    {
        report = WithBackupDirectory(report, changeId);
        return report.ToJson()["undo"] is null ? report.WithField("undo", JsonValue.Create("backup")!) : report;
    }

    private static bool HasCapability(SupervisorSnapshot supervisor, InstanceRef instance, string? generation, string capability) => supervisor.Attached == instance &&
        generation is not null && supervisor.WorkerGeneration == generation &&
        supervisor.Connection?.Revision == "34.0.0" &&
        supervisor.State == BridgeState.Ready && !supervisor.SelectionPending &&
        supervisor.WriteCapabilities?.Contains(capability, StringComparer.Ordinal) == true;

    private static ToolResult Cancelled() => ToolResult.Failure(ErrorCode.Cancelled, "The owner cancelled before the export ran.");

    private static async Task<ToolResult> JobResultAsync(Job job)
    {
        while (!job.IsDone)
        {
            var changed = job.ChangedAsync();
            if (!job.IsDone)
                await changed.ConfigureAwait(false);
        }
        return job.Result!;
    }

    private static ToolResult Busy(HeldWrite change) => ToolResult.Failure(ErrorCode.WriteBusy, "Another change holds the write slot.")
        .WithField("busy", change.ToJson());

    private static bool IsLedgerFailure(Exception error) => error is IOException or UnauthorizedAccessException or JsonException;

    private ToolResult PersistenceFailure(Exception error, string? id = null)
    {
        log.Event("changes.write_failed", $"{id}: {error.Message}");
        var result = ToolResult.Failure(ErrorCode.BridgeUnavailable, "The durable write state could not be accessed.");
        return id is null ? result : result.WithField("changeId", JsonValue.Create(id)!);
    }

    private sealed record PreparedWrite(string Tool, JsonElement Payload, Guid Nonce, string PlanHash, WriteApproval? Display);
    private sealed record ApprovedStepOutput(WriteRecoveryRequest Request, PackagedFileProvenance? Package);

    private abstract record Submission(JsonElement Original);
    private sealed record ExportSubmission(JsonElement Original, WritePreflightRequest Scope, ResolvedPackagedFileWrite? Package = null) : Submission(Original);
    private sealed record DocumentSubmission(JsonElement Original, DocumentWriteInspection Scope, LivePartDimensionEdit? Edit,
        UntitledPartFirstSave? FirstSave) : Submission(Original);
    private sealed record RestoreSubmission(JsonElement Original, string PriorChangeId) : Submission(Original);
    private sealed record PackageSubmission(JsonElement Original, PackageWriteBinding Binding, int TimeoutMinutes) : Submission(Original);

    private sealed class RunningWrite(string id, Job job, AgentSession session, InstanceRef instance, WritePreflightRequest? export,
        WriteRecoveryRequest? previousOutput, PackageSubmission? package, ResolvedPackagedFileWrite? packagedExport,
        PackagedFileProvenance? provenance, JsonElement original, string? workerGeneration)
    {
        public string Id { get; } = id;
        public Job Job { get; set; } = job;
        public AgentSession Session { get; } = session;
        public InstanceRef Instance { get; } = instance;
        public WritePreflightRequest? Export { get; } = export;
        public WriteRecoveryRequest? PreviousOutput { get; } = previousOutput;
        public PackageSubmission? Package { get; } = package;
        public ResolvedPackagedFileWrite? PackagedExport { get; } = packagedExport;
        public PackagedFileProvenance? Provenance { get; } = provenance;
        public JsonElement Original { get; } = original;
        public bool UsesPreferences => Export?.ScriptRoles?.StepProtocol is not null ||
            Provenance?.Id == PackagedFileProvenance.PreferenceScriptId ||
            (Export is not null && Original.TryGetProperty("code", out var code) && code.GetString()?.Trim() == ClosedStepPlan.PreferenceCode);
        public string? WorkerGeneration { get; } = workerGeneration;
        public CancellationTokenSource Cancellation { get; } = new();
        public WriteBoundaryIdentity? Boundary { get; set; }
        public WriteNativeClosure? NativeClosure { get; set; }
        public WriteLoadedAssembly? LoadedAssembly { get; set; }
        public LivePartWriteScope? LivePart { get; init; }
        public CreatedPartWriteScope? CreatedPart { get; init; }
        public FirstSaveWriteScope? FirstSave { get; init; }
        public Task<ToolResult> Completion { get; set; } = null!;
    }
}
