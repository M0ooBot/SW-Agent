using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Knowledge;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Safety;
using SwAgent.Bridge.Slots;
using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Worker;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;

namespace SwAgent.Bridge.Jobs;

/// <summary>Owns the user slot from admission through approval, the reserved worker item and durable reporting.</summary>
internal sealed partial class WriteAdmission(ChangeHistory changes, InstanceSlot slot, IBridgeLog log, TimeProvider time,
    string backupsDirectory, IWriteApprovalPresenter? presenter, Func<int, DateTimeOffset, bool?> isRunning,
    TimeSpan? approvalTimeout = null, InstanceRef? openStepProbeTarget = null)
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
    private ITimer? _recoveryAttachmentTimer;
    private bool _stopping;
    private int _checkingRecovery;

    internal UpdateAdmission? UpdateAdmission { get; set; }

    /// <summary>The user's safety mode, frozen into each change at admission (SPEC/11 §5.2); Guarded unless the bridge sets it.</summary>
    internal ISafetyModeSource SafetyModes { get; init; } = GuardedSafetyModeSource.Instance;

    /// <summary>Ask mode's override review and session allowances (SPEC/11 §8); without it, Ask cannot ask and refuses.</summary>
    internal OverrideReviewGate? Reviews { get; init; }

    // Reads the mode and admits under it; the tray's setting holds a mode change until admissions under way finish.
    private void FreezeMode(Action<SafetyMode> admit)
    {
        if (SafetyModes is SafetyModeSetting setting)
            setting.Admit(admit);
        else
            admit(SafetyModes.Current);
    }

    public Task<ToolResult> RunAsync(AgentSession session, WritePreflightRequest request, JsonElement original,
        TimeSpan inlineWindow, CancellationToken clientCancel) =>
        RunSubmissionAsync(session, new ExportSubmission(original, request), inlineWindow, clientCancel);

    public ToolResult? StartServiceExport(JobId serviceJobId, string changeId, ClientJobRequest request,
        WritePreflightRequest scope, JsonElement serverSnippet)
    {
        var attribution = new ServiceJobAttribution(request.ServiceName, request.InitiatingSessionId, request.StudyId,
            serviceJobId.Value);
        var session = new AgentSession("service:" + serviceJobId.Value, CallerInfo.Windows, "", request.ServiceName);
        return Start(session, new ExportSubmission(serverSnippet, scope), new ServiceWrite(serviceJobId, changeId, attribution, FixedOpenStep: true)).Refusal;
    }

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
        TimeSpan inlineWindow, CancellationToken clientCancel, bool openUpgrade = false) =>
        RunSubmissionAsync(session, openUpgrade ? new OpenUpgradeSubmission(original, package) :
            new ExportSubmission(original, package.Scope, package), inlineWindow, clientCancel);

    public Task<ToolResult> RunConfigurationSplitAsync(AgentSession session, ResolvedConfigurationSplit split, JsonElement original,
        TimeSpan inlineWindow, CancellationToken clientCancel) =>
        RunSubmissionAsync(session, new SplitSubmission(original, split), inlineWindow, clientCancel);

    private async Task<ToolResult> RunSubmissionAsync(AgentSession session, Submission request,
        TimeSpan inlineWindow, CancellationToken clientCancel)
    {
        if (session.IsExpired)
            return ExpiredSession();
        if (RequestBinding(request) is null && changes.SlotStatus is { } held)
            return Busy(held);
        var started = session.ServiceDispatch is { ChangeId: { } id } delegated
            ? Start(session, request, new ServiceWrite(delegated.JobId, id, delegated.Attribution))
            : await Task.Run(() => Start(session, request), clientCancel).ConfigureAwait(false);
        if (started.Refusal is { } refusal)
            return refusal;
        var active = started.Active!;
        using var serviceCancel = session.ServiceDispatch is { } service
            ? service.Cancellation.Register(() => CancelService(active.Id, service.JobId)) : default;
        try { return await active.Completion.WaitAsync(inlineWindow, time, clientCancel).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            try { return (changes.Find(active.Id) ?? throw new IOException("The admitted change record disappeared.")).ToResult(); }
            catch (Exception error) when (IsLedgerFailure(error)) { return PersistenceFailure(error, active.Id); }
        }
    }

    public ToolResult Cancel(string id, string sessionId) => Cancel(id, sessionId, null);

    internal ToolResult CancelService(string id, JobId serviceJobId) => Cancel(id, null, serviceJobId);

    private ToolResult Cancel(string id, string? sessionId, JobId? serviceJobId)
    {
        lock (_gate)
        {
            try
            {
                if (changes.Find(id) is not { } record)
                    return ToolResult.Failure(ErrorCode.NotFound, $"No durable change has the id {id}.");
                if (serviceJobId is not null ? record.Owner.ServiceJobId != serviceJobId :
                    record.Owner.Service is { SessionOwned: false } || record.Owner.SessionId != sessionId)
                    return ToolResult.Failure(ErrorCode.NotOwner, $"Only the owning session can cancel change {id}.");
                if (record.Stage == ChangeStage.Done)
                    return record.WithQueueReceipt(ToolResult.Failure(ErrorCode.InvalidArgument, $"Change {id} has already completed."));
                if (_running is not { } running || running.Id != id)
                    return record.WithQueueReceipt(ToolResult.Failure(ErrorCode.SwBusy, $"Change {id} has no running preflight to cancel. Poll sw_change for its state."));
                if (record.Stage == ChangeStage.Verifying)
                    return record.WithQueueReceipt(ToolResult.Success($"Verification of change {id} will finish before it reports.", ("id", id)));
                RequestCancellation(running);
                return (changes.Find(id) ?? record).WithQueueReceipt(ToolResult.Success($"Cancellation requested for change {id}.", ("id", id)));
            }
            catch (Exception error) when (IsLedgerFailure(error)) { return PersistenceFailure(error, id); }
        }
    }

    public void SessionExpired(string sessionId)
    {
        lock (_gate)
        {
            if (_running is { } running && running.Service?.Attribution.SessionOwned != false && running.Session.SessionId == sessionId &&
                (running.Session.Lifetime is null || running.Session.IsExpired) &&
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
            _ = running.Service is null ? slot.Scheduler.Cancel(running.Job.Id, running.Session.SessionId) :
                slot.Scheduler.CancelService(running.Job.Id);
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
            EndRecoveryAttachmentWait();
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
            if (_stopping || _running is not null)
                return;
            var supervisor = slot.Supervisor.Snapshot();
            ChangeRecord? record;
            try { record = changes.Find(held.ChangeId); }
            catch (Exception error) when (IsLedgerFailure(error))
            {
                _ = PersistenceFailure(error, held.ChangeId);
                return;
            }
            if (record is null || record.Stage is not (ChangeStage.NeedsRecovery or ChangeStage.RestorePending))
                return;
            var capture = record.Tool == ServiceProtocol.CaptureStudy;
            if (capture && !HasCaptureRecoveryCapability(supervisor, supervisor.WorkerGeneration))
            {
                if (_recoveryAttempt?.ChangeId == held.ChangeId)
                    _recoveryAttempt = null;
                return;
            }
            if (_recoveryTask is { IsCompleted: false })
                return;
            if (IsScopedChange(record) && (supervisor.State is BridgeState.LeftOpen or BridgeState.StartFailed ||
                supervisor is { State: BridgeState.Ready, SelectionPending: false } && !CanReconcileAgentWrite(record)))
            {
                FinishInterruptedScoped(record, ToolResult.Failure(ErrorCode.VerifyIncomplete,
                    "The current attachment cannot verify recovery ownership. Retained state requires inspection."));
                return;
            }
            if (!capture && supervisor is { State: BridgeState.Ready, SelectionPending: false })
            {
                var missingOriginal = HasServiceStepProvenance(record) &&
                    supervisor.Attached != new InstanceRef(record.Instance.Pid, record.Instance.Started);
                if (supervisor.Attached is null || missingOriginal)
                {
                    FinishRecoveryWithoutInstance(held.ChangeId, missingOriginal);
                    return;
                }
            }
            if (supervisor.WorkerGeneration is not { } generation ||
                (!capture && (supervisor.Attached is not { } instance ||
                    !HasRecoveryCapability(supervisor, instance, generation, record))) ||
                _recoveryAttempt == (held.ChangeId, generation))
                return;
            EndRecoveryAttachmentWait();
            _recoveryAttempt = (held.ChangeId, generation);
            _recoveryRetries = 0;
            _recoveryTask = Task.Run(() => ReconcileAsync(held.ChangeId, supervisor.Attached, generation));
            _ = _recoveryTask.ContinueWith(_ => WorkerChanged(), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private void FinishRecoveryWithoutInstance(string id, bool watchOriginalExit)
    {
        try
        {
            if (changes.Find(id) is not { Stage: ChangeStage.NeedsRecovery or ChangeStage.RestorePending } record ||
                !record.Stages.Any(step => step.Stage == ChangeStage.Acting) ||
                record.Stages.Any(step => step.Stage == ChangeStage.Verifying))
                return;
            if (isRunning(record.Instance.Pid, record.Instance.Started) != false)
            {
                if (watchOriginalExit)
                {
                    if (_waitingForRecoveryAttachment is not null)
                        EndRecoveryAttachmentWait();
                    // A different attached instance can stay ready while the original later exits.
                    _recoveryAttachmentTimer ??= time.CreateTimer(_ => WorkerChanged(), null, RecoveryAttachGrace, RecoveryAttachGrace);
                }
                return;
            }
            if (_waitingForRecoveryAttachment is not { } waiting || waiting.ChangeId != id)
            {
                EndRecoveryAttachmentWait();
                _waitingForRecoveryAttachment = (id, time.GetTimestamp());
                _recoveryAttachmentTimer = time.CreateTimer(_ => WorkerChanged(), null, RecoveryAttachGrace, Timeout.InfiniteTimeSpan);
                return;
            }
            var remaining = RecoveryAttachGrace - time.GetElapsedTime(waiting.Started);
            if (remaining > TimeSpan.Zero)
            {
                // A timer can wake just before the monotonic grace deadline. Do not lose that final recheck.
                var delay = remaining < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : remaining;
                _recoveryAttachmentTimer!.Change(delay, Timeout.InfiniteTimeSpan);
                return;
            }
            EndRecoveryAttachmentWait();
            if (HasSplitApproval(record))
            {
                var split = SplitRecoveryScope(record, new InstanceRef(record.Instance.Pid, record.Instance.Started));
                FinishSplitRecovery(record, split, ToolResult.Failure(ErrorCode.SwLost,
                    "No SolidWorks instance could verify recovery ownership."));
                return;
            }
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
                    "The original SolidWorks process exited before recovery ownership could be verified.")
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

    private void EndRecoveryAttachmentWait()
    {
        _waitingForRecoveryAttachment = null;
        _recoveryAttachmentTimer?.Dispose();
        _recoveryAttachmentTimer = null;
    }

    private async Task ReconcileAsync(string id, InstanceRef? attached, string generation)
    {
        try
        {
            if (changes.Find(id) is { } candidate)
            {
                if (candidate.Tool == ServiceProtocol.CaptureStudy)
                {
                    await ReconcileCaptureAsync(candidate, generation).ConfigureAwait(false);
                    return;
                }
                if (attached is { } splitInstance && HasSplitApproval(candidate))
                {
                    await ReconcileSplitAsync(candidate, splitInstance, generation).ConfigureAwait(false);
                    return;
                }
            }
            if (attached is null)
                return;
            ChangeRecord record;
            ApprovedStepOutput target;
            Job job;
            lock (_gate)
            {
                if (_stopping || changes.Find(id) is not { Stage: ChangeStage.NeedsRecovery or ChangeStage.RestorePending } active ||
                    !HasRecoveryCapability(slot.Supervisor.Snapshot(), attached, generation, active))
                    return;
                record = active;
                if (record.Approval is null || !record.Stages.Any(step => step.Stage == ChangeStage.Acting) ||
                    record.Stages.Any(step => step.Stage == ChangeStage.Verifying))
                    return;
                target = ApprovedOutput(record, attached);
                if (target.Request.NativePart && !UsesAgentFileRestore(record) &&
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
                    record = changes.Advance(id, ChangeStage.NeedsRecovery, ChangeStage.RestorePending);
                var supervisor = slot.Supervisor.Snapshot();
                var request = BindLegacyServiceProbe(target, record, supervisor);
                if (record.Tool == UndoTool && ServiceStepRecovery(record, attached, supervisor) is { } linked)
                    request = request with { ServiceOpenStep = linked.Origin, ServiceRestorePriorChangeId = linked.RestoreOf };
                job = SubmitChangeJob(id, "recovery", new JobRequest(record.Owner.SessionId, WriteRecoveryRequest.Tool, JobKind.Tool,
                    request.ToPayload(), CallerInfo.Windows, ToolDispatcher.ReadToolDeadlines, JobResultReader.Bridge, Service: record.Owner.Service,
                    Durable: new(record.Id, record.Tool), Origin: new(record.Owner.Client, null)));
            }
            var recovery = await JobResultAsync(job).ConfigureAwait(false);
            var result = recovery.ToJson();
            var state = ReceiptText(result, "stage");
            // Quitting, only a recovery that finished is recorded: cancelled, never run, refused or lost with its worker, the
            // record keeps its stage for the next start to recover.
            if (_stopping && (!recovery.Ok || state is not ("restored" or "conflict" or "verified")))
                return;
            if (UsesAgentFileRestore(record) && recovery.Ok &&
                (!PathIdentity.Comparer.Equals(ReceiptText(result, "destination"), Path.Combine(target.Request.OutputFolder, target.Request.FileName)) ||
                    state is ("restored" or "verified") && ReceiptText(result, "changeId") != id))
            {
                FinishInterruptedScoped(record, ToolResult.Failure(ErrorCode.VerifyIncomplete,
                    "Recovery returned evidence for a different change or destination. Retained state requires inspection.")
                    .WithField("recovery", result));
                return;
            }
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
                else if (IsScopedChange(record))
                    FinishInterruptedScoped(record, ToolResult.Failure(ErrorCode.VerifyIncomplete,
                        "Recovery could not verify ownership within its bounded attempts. Retained state requires inspection.")
                        .WithField("recovery", result));
                return;
            }
            if (!recovery.Ok || state is not ("restored" or "conflict" or "verified"))
            {
                changes.RecordRecoveryAttempt(id, recovery);
                if (IsScopedChange(record))
                    FinishInterruptedScoped(record, ToolResult.Failure(ErrorCode.VerifyIncomplete,
                        "Recovery could not verify the interrupted scope. Retained state requires inspection.")
                        .WithField("recovery", result));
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
            var recoveredNote = state switch
            {
                // The worker found the destination untouched: there was nothing to recover, so recovery is not mentioned.
                "restored" when result["nothingPublished"] is JsonValue untouched && untouched.TryGetValue<bool>(out var nothing) && nothing =>
                    // The change the comparison found may still be unsaved in the user's document.
                    selectedRestoredOnly
                        ? "Nothing was published. Other watched state remains unresolved: inspect the changed document first."
                        : "Nothing was published.",
                "restored" when selectedRestoredOnly =>
                    "The approved destinations were reconciled. Other watched state remains unresolved.",
                "restored" => "The requested file change did not complete. Recovery restored and verified its original baseline.",
                "conflict" => "Recovery preserved paths whose ownership or expected content could not be established. See the affected files in the recovery report.",
                _ => "A completed publication receipt was found and its output was retained.",
            };
            // Why the change failed leads; what recovery found follows.
            var failure = record.Interruption?["error"]?["message"]?.GetValue<string>()?.TrimEnd();
            var message = string.IsNullOrEmpty(failure) ? recoveredNote :
                $"{failure}{(failure[^1] is '.' or '!' or '?' ? "" : ".")} {recoveredNote}";
            var report = ToolResult.Failure(cause, message).WithField("recovery", result);
            if (record.Interruption is { } interruption)
                report = report.WithField("interruption", interruption.DeepClone());
            if (unreconciled.Length > 0)
                report = report.WithField("unreconciledFindings", new JsonArray([.. unreconciled.Select(finding => finding.DeepClone())]));
            if (selectedRestoredOnly)
                report = report.WithField("restoreScope", JsonValue.Create("approved destinations"));
            if (IsScopedChange(record))
            {
                FinishInterruptedScoped(record, report, outcome);
                return;
            }
            var canRestore = state == "conflict" && target.Request.NativeBatch is not null;
            changes.Finish(id, ChangeStage.RestorePending, outcome, undoAvailable: canRestore,
                WithPackage(canRestore ? WithUndoRoute(report, id) : WithBackupDirectory(report, id), target.Package));
        }
        catch (Exception error) when (IsLedgerFailure(error) || error is ArgumentException or ObjectDisposedException)
        {
            _ = PersistenceFailure(error, id);
        }
    }

    private async Task ReconcileSplitAsync(ChangeRecord record, InstanceRef attached, string generation)
    {
        var scope = SplitRecoveryScope(record, attached);
        Job job;
        lock (_gate)
        {
            if (_stopping || changes.Find(record.Id) is not { Stage: ChangeStage.NeedsRecovery or ChangeStage.RestorePending } active ||
                active.Stages.Any(step => step.Stage == ChangeStage.Verifying))
                return;
            var snapshot = slot.Supervisor.Snapshot();
            if (!HasCapability(snapshot, attached, generation, ConfigurationSplitInspection.WriteCapability))
            {
                var revision = snapshot.Connection?.Revision;
                var capability = ConfigurationSplitInspection.WriteCapability;
                FinishSplitRecovery(active, scope, SafetyRefusals.WithRule(ToolResult.Failure(ErrorCode.PreflightFailed,
                    StepRevisionQualification.Refusal(revision, capability) ??
                    StepRevisionQualification.DescribeRefusal(revision, capability,
                        "The attached worker cannot verify configuration split recovery.")),
                    SafetyRefusals.CapabilityRule(revision, capability)));
                return;
            }
            if (active.Stage == ChangeStage.NeedsRecovery)
                active = changes.Advance(active.Id, active.Stage, ChangeStage.RestorePending);
            record = active;
            job = SubmitChangeJob(record.Id, "recovery", new JobRequest(record.Owner.SessionId, ConfigurationSplitRecovery.Tool, JobKind.Tool,
                scope.ToPayload(), CallerInfo.Windows, ToolDispatcher.ReadToolDeadlines, JobResultReader.Bridge, Durable: new(record.Id, record.Tool),
                Origin: new(record.Owner.Client, null)));
        }
        var recovered = await JobResultAsync(job).ConfigureAwait(false);
        // As in ReconcileAsync: quitting, only a recovery that finished is recorded.
        if (_stopping && (!recovered.Ok || ReceiptText(recovered.ToJson(), "stage") == "retryable"))
            return;
        if (ReceiptText(recovered.ToJson(), "stage") == "retryable" && ++_recoveryRetries <= 2)
        {
            changes.RecordRecoveryAttempt(record.Id, recovered);
            await Task.Delay(TimeSpan.FromSeconds(1), time, CancellationToken.None).ConfigureAwait(false);
            await ReconcileSplitAsync(record, attached, generation).ConfigureAwait(false);
            return;
        }
        FinishSplitRecovery(record, scope, recovered);
    }

    private void FinishSplitRecovery(ChangeRecord record, ConfigurationSplitRecovery scope, ToolResult recovered)
    {
        var observed = recovered.ToJson();
        var state = ReceiptText(observed, "stage");
        var items = scope.Leaves.Select(leaf => Path.Combine(scope.OutputFolder, leaf)).ToArray();
        var restored = state == "restored" && MatchesItemPaths(observed, record.Id, items, "restored");
        var verified = recovered.Ok && ReceiptText(observed, "planHash") == scope.PlanHash && restored;
        if (observed["items"] is null)
            observed["items"] = new JsonArray([.. items.Select(path => new JsonObject
            {
                ["destination"] = path,
                ["stage"] = "unobserved",
            })]);
        var wire = record.Interruption?["error"]?["code"]?.GetValue<string>();
        var cause = ErrorCodes.TryParse(wire, out var code) ? code : recovered.Error ?? ErrorCode.BridgeRestarted;
        var result = ToolResult.Failure(cause, verified
            ? "The interrupted configuration change finished with its prior file states preserved."
            : "The interrupted configuration change has unresolved paths. Recovery preserved current owners and retained verified artifacts.")
            .WithField("recovery", observed);
        changes.Finish(record.Id, record.Stage, verified ? "restored" : "partial", undoAvailable: false,
            WithBackupDirectory(result, record.Id));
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
                ClearSaveSetPreflights();
                var active = changes.Active();
                if (active is { Stage: ChangeStage.Backup or ChangeStage.Acting or ChangeStage.Verifying } interruptedSnippet && IsUnrestricted(interruptedSnippet))
                    FinishInterruptedUnrestricted(interruptedSnippet.Id, interruptedSnippet.Stage, ToolResult.Failure(ErrorCode.BridgeRestarted,
                        "The bridge restarted before the unrestricted snippet's outcome was recorded."));
                else if (active is not null && IsScopedChange(active))
                {
                    if (active is { Stage: ChangeStage.Acting } && UsesAgentFileRestore(active))
                        changes.Advance(active.Id, active.Stage, ChangeStage.NeedsRecovery,
                            interruption: ToolResult.Failure(ErrorCode.BridgeRestarted,
                                "The bridge restarted before the requested file change completed."));
                    else if (active.Stage is not (ChangeStage.NeedsRecovery or ChangeStage.RestorePending))
                        FinishInterruptedScoped(active, ToolResult.Failure(ErrorCode.BridgeRestarted,
                            "The bridge restarted before the change outcome was recorded. Inspect the retained state and change evidence."));
                }
                else if (active is { Stage: ChangeStage.Queued or ChangeStage.Preflight or ChangeStage.Confirming or ChangeStage.Backup } change)
                    changes.Finish(change.Id, change.Stage, "cancelled", undoAvailable: false,
                        ToolResult.Failure(ErrorCode.Cancelled, "The bridge restarted before any write was dispatched."));
                else if (active is { Stage: ChangeStage.Acting or ChangeStage.Verifying, Tool: ServiceProtocol.CaptureStudy } capture)
                    changes.Advance(capture.Id, capture.Stage, ChangeStage.NeedsRecovery,
                        interruption: ToolResult.Failure(ErrorCode.BridgeRestarted,
                            "The bridge restarted before the study capture outcome was recorded."));
                else if (active is { Stage: ChangeStage.Acting or ChangeStage.Verifying or ChangeStage.NeedsRecovery or ChangeStage.RestorePending }
                    live && HasLiveApproval(live))
                    FinishInterruptedLive(live.Id, live.Stage, LivePartWriteRequest.Parse(live.Approval!.Value).Plan.Scope,
                        ToolResult.Failure(ErrorCode.BridgeRestarted, "The bridge restarted before the live part operation could be verified."));
                else if (active is { Stage: ChangeStage.Acting or ChangeStage.Verifying or ChangeStage.NeedsRecovery or ChangeStage.RestorePending }
                    paired && HasPairedApproval(paired))
                    FinishInterruptedPaired(paired.Id, paired.Stage, PairedStandaloneWriteRequest.Parse(paired.Approval!.Value).Plan.Scope,
                        ToolResult.Failure(ErrorCode.BridgeRestarted,
                            "The bridge restarted before the paired live edit could be verified. Inspect the exact open parts and both retained archives."));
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
                    var report = WithBackupDirectory(WithLoadedParentArchives(ToolResult.Failure(ErrorCode.BridgeRestarted,
                        "The loaded assembly restore was interrupted. The current files and windows need a fresh inspection and approval.")
                        .WithField("parent", plan.LoadedAssembly!.Path)
                        .WithField("items", UnobservedLoadedItems(group.Id, plan.NativeBatch!.Files.Select(file => file.Scope.Destination).ToArray(),
                            retained)), group.Id, Path.GetExtension(plan.LoadedAssembly.Path), retained), group.Id);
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
                    var canUndo = verifying.Approval is not null && !(verifying.Tool == UndoTool && HasServiceStepProvenance(verifying)) &&
                        (!HasSplitApproval(verifying) || HasSplitRecoveryManifest(verifying.Id));
                    changes.Finish(verifying.Id, ChangeStage.Verifying, "verify_incomplete", undoAvailable: canUndo,
                        canUndo ? WithUndoRoute(interrupted, verifying.Id) : interrupted);
                }
            }
            catch (Exception error) when (IsLedgerFailure(error)) { _ = PersistenceFailure(error); }
        }
    }

    private (RunningWrite? Active, ToolResult? Refusal) Start(AgentSession session, Submission request, ServiceWrite? service = null)
    {
        using var admission = UpdateAdmission?.Enter();
        if (UpdateAdmission is not null && admission is null)
            return (null, ToolResult.Failure(ErrorCode.BridgeUnavailable, "SW-Agent is restarting to install an update."));
        lock (_gate)
        {
            string? admittedId = null;
            try
            {
                var binding = RequestBinding(request);
                if (binding is not null && changes.FindByRequestKey(binding) is { } original)
                    return (null, original.RequestBinding?.Sha256 == binding.Sha256 ? original.ToResult() :
                        ToolResult.Failure(ErrorCode.InvalidArgument, "requestKey already identifies a different request."));
                if (session.IsExpired)
                    return (null, ExpiredSession());
                if (_stopping)
                    return (null, ToolResult.Failure(ErrorCode.BridgeUnavailable, "SW-Agent is shutting down."));
                if (changes.SlotStatus is { } held)
                    return (null, Busy(held));
                var supervisor = slot.Supervisor.Snapshot();
                if (_pinChanges != 0 || supervisor.SelectionPending || supervisor.State != BridgeState.Ready)
                    return (null, ToolResult.Failure(ErrorCode.SwBusy, "Wait for the current SolidWorks attachment to settle.")
                        .WithField(QueueJobReceipt.Field, QueueJobReceipt.ForRefusal(slot.Id.Value, ErrorCode.SwBusy.ToWire(),
                            QueueHolder.ForWorker(supervisor.State == BridgeState.Ready
                                ? "the SolidWorks instance selection is changing" : supervisor.What, supervisor.Since, time.GetUtcNow()))));
                if (supervisor.Attached is not { } instance)
                    return (null, ToolResult.Failure(ErrorCode.SwNotRunning, "No SolidWorks process is attached for write preflight."));

                WritePreflightRequest? export = null;
                WriteRecoveryRequest? previous = null;
                LivePartWriteScope? livePart = null;
                PairedStandaloneScope? paired = null;
                CreatedPartWriteScope? createdPart = null;
                FirstSaveWriteScope? firstSave = null;
                PackageSubmission? package = null;
                ResolvedPackagedFileWrite? packagedExport = null;
                PackagedFileProvenance? provenance = null;
                var split = (request as SplitSubmission)?.Split;
                StudyCapturePreflightRequest? capture = null;
                ConfigurationSplitRestoreScope? splitRestore = null;
                ConfigurationSplitRecovery? splitIncomplete = null;
                var serviceOpenStep = false;
                var agentFileRestore = false;
                AgentWriteRequest? agent = null;
                SafetyWaiver[]? carriedWaivers = null;
                string? carriedFrom = null;
                AgentCleanupRequest? cleanup = null;
                AgentDiskRestoreRequest? diskRestore = null;
                UnrestrictedSnippetRequest? unrestricted = null;
                var ownedCleanupPreflight = false;
                OwnedStagePlan? ownedPreflightStages = null;
                var measureOwnedDocuments = MeasureOwnedDocuments;
                var attachedRevision = supervisor.Connection?.Revision;
                RevisionDisclosure? preflightQualification = null;
                string preflightTool, publicTool, summary;
                JsonElement preflight;
                if (request is AgentSubmission negotiated)
                {
                    if (!WriteCapabilityStatus.Supports(supervisor, AgentWriteRequest.Capability))
                        return (null, WriteDiagnostic(supervisor.Connection?.Revision, IntendedRoute(negotiated.Arguments),
                            negotiated.Arguments.Targets, "capability", "The attached worker does not advertise agent-v1.",
                            "Check sw_status.writeCapabilities for supported routes.", negotiated.Arguments.OutputFolder,
                            ruleId: SafetyRules.PlumbingWorkerCapability));
                    if (negotiated.Arguments.ExpectedState is not null &&
                        !WriteCapabilityStatus.Supports(supervisor, AgentWriteRequest.StatePreconditionCapability))
                        return (null, WriteDiagnostic(supervisor.Connection?.Revision, IntendedRoute(negotiated.Arguments),
                            negotiated.Arguments.Targets, "capability", "The attached worker cannot enforce expectedState.",
                            "Check sw_status.writeCapabilities and obtain a fresh sw_query observation on a supported attachment.",
                            negotiated.Arguments.OutputFolder, ruleId: SafetyRules.PlumbingWorkerCapability));
                    agent = negotiated.Arguments.ForWorker(instance, supervisor.WorkerGeneration!) with
                    {
                        Extension = negotiated.Extension,
                        OwnerSessionId = session.SessionId,
                    };
                    if (negotiated.Arguments.PriorChangeId is { } stoppedChange)
                    {
                        carriedWaivers = CarriedActWaivers(stoppedChange, session, agent, out var carryRefusal);
                        if (carriedWaivers is null)
                            return (null, ToolResult.Failure(ErrorCode.StaleChange, carryRefusal));
                        carriedFrom = stoppedChange;
                    }
                    var intended = IntendedRoute(negotiated.Arguments);
                    if (MissingInMemoryEditCapability(supervisor, agent) is { } missingFeature)
                        return (null, CapabilityBlock(intended, agent.Targets, missingFeature.Reason, agent.OutputFolder,
                            missingFeature.Capability));
                    // A saved path can resolve to a live save or a closed edit. The worker must classify it.
                    if (agent.Effect != "modifies-models" &&
                        StepRevisionQualification.Refusal(attachedRevision, intended) is { } agentRefusal)
                        return (null, CapabilityBlock(intended, agent.Targets, agentRefusal, agent.OutputFolder, intended));
                    if (intended == AgentWritePlan.FirstSaveSet && AgentProtectionFailure(supervisor, intended) is { } blockedSet)
                        return (null, CapabilityBlock(intended, agent.Targets, blockedSet.Reason, agent.OutputFolder, blockedSet.Capability));
                    if (intended == AgentWritePlan.FirstSaveSet)
                        ownedPreflightStages = FirstSaveSetStages(agent, supervisor.WorkerGeneration, measureOwnedDocuments);
                    if (intended == AgentWritePlan.Export)
                    {
                        var missing = MissingAgentProtection(WriteCapabilities.ClosedStepRestore, WriteCapabilities.ClosedStepRecovery);
                        if (missing is not null)
                            return (null, CapabilityBlock(intended, agent.Targets,
                                $"The attached worker lacks the required {missing} protection.", agent.OutputFolder, intended));
                    }
                    if (intended is AgentWritePlan.CreatePart or AgentWritePlan.CreateAssembly or AgentWritePlan.LiveEdit or AgentWritePlan.FirstSave &&
                        !WriteCapabilityStatus.Supports(supervisor, AgentDocumentTools.Capability))
                        return (null, CapabilityBlock(intended, agent.Targets,
                            "The attached worker lacks scoped document tools for this route.", agent.OutputFolder, intended));
                    if (agent.Effect != "modifies-models")
                        preflightQualification = UnverifiedDisclosure(attachedRevision, intended);
                    preflight = agent.ToPayload();
                    (preflightTool, publicTool, summary) = (AgentWriteRequest.Tool, SnippetRequest.Tool, "Inspect agent-directed write");
                }
                else if (request is UnrestrictedSubmission requestedUnrestricted)
                {
                    var arguments = requestedUnrestricted.Arguments;
                    // SPEC/11 §7.1: refused before admission in a mode that does not run it; the frozen mode is checked again below.
                    if (UnrestrictedModeRefusal(SafetyModePolicy.Effective(SafetyModes.Current, service is not null), attachedRevision,
                            arguments.Targets, arguments.OutputFolder) is { } modeGate)
                        return (null, modeGate);
                    if (!WriteCapabilityStatus.Supports(supervisor, UnrestrictedSnippetRequest.Capability) ||
                        !WriteCapabilityStatus.Supports(supervisor, AgentWriteRequest.Capability))
                        return (null, WriteDiagnostic(attachedRevision, UnrestrictedSnippetRequest.Route, arguments.Targets, "capability",
                            "The attached worker does not advertise unrestricted snippets.", "Check sw_status.safetyMode and the attached worker version.",
                            arguments.OutputFolder, ruleId: SafetyRules.PlumbingWorkerCapability));
                    unrestricted = arguments.ForWorker(instance, supervisor.WorkerGeneration!, session.SessionId);
                    preflight = unrestricted.ToPayload();
                    (preflightTool, publicTool, summary) = (UnrestrictedSnippetRequest.Tool, SnippetRequest.Tool, "Inspect unrestricted snippet scope");
                }
                else if (request is CleanupSubmission requestedCleanup)
                {
                    string[] cleanupScope = [.. requestedCleanup.PriorChangeId is { } named ? [named] : Array.Empty<string>(), .. requestedCleanup.Artifacts];
                    if (!WriteCapabilityStatus.Supports(supervisor, AgentDocumentTools.Capability))
                        return (null, WriteDiagnostic(supervisor.Connection?.Revision, "owned-untitled-part-close",
                            cleanupScope, "capability", "The attached worker lacks artifact cleanup.",
                            "Check sw_status.writeCapabilities for supported routes.", ruleId: SafetyRules.PlumbingWorkerCapability));
                    // SPEC/11 §6.6 item 4: without a named change, each artifact's own change is checked against this session once the
                    // worker has resolved it (PrepareCleanup).
                    var origin = requestedCleanup.PriorChangeId is { } priorChange ? changes.Find(priorChange) : null;
                    if (requestedCleanup.PriorChangeId is not null &&
                        (origin is not { Stage: ChangeStage.Done } || origin.Instance != new ChangeInstance(instance.Pid, instance.Start) ||
                        !origin.Stages.Any(stage => stage.Stage == ChangeStage.Acting)))
                        return (null, WriteDiagnostic(supervisor.Connection?.Revision, "owned-untitled-part-close",
                            cleanupScope, "identity",
                            "The originating change has no completed act on the attached SolidWorks process generation.",
                            "Inspect the originating change with sw_change and identify the current live document with sw_describe_document. Cleanup requires current artifact ownership evidence.",
                            code: ErrorCode.StaleChange));
                    cleanup = new AgentCleanupRequest(instance, origin?.Id, requestedCleanup.Artifacts,
                        origin is null ? null : CurrentAssemblyLifetime(origin.Id, instance, session.SessionId));
                    ownedCleanupPreflight = cleanup.AssemblyLifetime is null &&
                        !(origin?.Approval is { ValueKind: JsonValueKind.Object } approved &&
                          approved.TryGetProperty("plan", out var originPlan) &&
                          ElementText(originPlan, "route") == AgentWritePlan.LiveAssemblyEdit) &&
                        !(origin is not null && File.Exists(Path.Combine(backupsDirectory, origin.Id, AgentDocumentTools.AssemblyEditReceiptName)));
                    preflight = cleanup.ToPayload();
                    _ = AgentCleanupRequest.Parse(preflight);
                    if (ownedCleanupPreflight)
                        ownedPreflightStages = CleanupStages(cleanup, supervisor.WorkerGeneration, measureOwnedDocuments);
                    (preflightTool, publicTool, summary) = (AgentDocumentTools.CleanupPreflight, AgentWriteArguments.CleanupTool, "Inspect owned write artifacts");
                }
                else if (request is CheckpointSubmission checkpoint)
                {
                    if (!WriteCapabilityStatus.Supports(supervisor, AgentDocumentTools.Capability))
                        return (null, WriteDiagnostic(supervisor.Connection?.Revision, "live-document-checkpoint",
                            [checkpoint.DocumentRef], "capability", "The attached worker lacks live checkpoint capture.",
                            "Check sw_status.writeCapabilities for supported routes.", ruleId: SafetyRules.PlumbingWorkerCapability));
                    preflight = checkpoint.Original;
                    (preflightTool, publicTool, summary) = (AgentDocumentTools.Checkpoint, AgentWriteArguments.CheckpointTool, "Capture checked live baseline");
                }
                else if (request is OpenUpgradeSubmission open)
                {
                    if (!open.Package.AllowOpenUpgrade || !HasCapability(supervisor, instance, supervisor.WorkerGeneration, OpenPartVersionUpgrade.Capability))
                        return (null, CapabilityBlock("legacy-open-native-upgrade", open.Package.Scope.Targets,
                            "The attached worker lacks the reviewed open native upgrade boundary.", capability: OpenPartVersionUpgrade.Capability));
                    var packageIdentity = open.Package.Provenance;
                    livePart = new(instance, new(open.Package.Scope.Targets.Single(), "", 0, true),
                        OpenUpgrade: new(packageIdentity.PackageVersion, packageIdentity.ManifestSha256, packageIdentity.ScriptSha256, open.Package.DryRun));
                    preflight = livePart.ToPayload();
                    (preflightTool, publicTool, summary) = (LivePartWriteScope.Tool, VerifiedScriptRequest.PackageTool, "Inspect open part version upgrade");
                }
                else if (request is ExportSubmission snippet)
                {
                    packagedExport = snippet.Package;
                    provenance = packagedExport?.Provenance;
                    if (snippet.Scope.NativeEdit is not null &&
                        !HasCapability(supervisor, instance, supervisor.WorkerGeneration, WriteCapabilities.NativeClosedPart))
                        return (null, CapabilityBlock("legacy-closed-native-edit", snippet.Scope.Targets,
                            "The attached worker lacks the legacy closed native edit boundary.", capability: WriteCapabilities.NativeClosedPart));
                    if (snippet.Scope.NativeBatch &&
                        !HasCapability(supervisor, instance, supervisor.WorkerGeneration, WriteCapabilities.NativeClosedPartBatch))
                        return (null, CapabilityBlock("legacy-closed-native-batch", snippet.Scope.Targets,
                            "The attached worker lacks the legacy closed native batch backup boundary.", capability: WriteCapabilities.NativeClosedPartBatch));
                    if (packagedExport is not null &&
                        !HasCapability(supervisor, instance, supervisor.WorkerGeneration,
                            StepRevisionQualification.PackagedCapability(packagedExport.Provenance)))
                        return (null, CapabilityBlock(StepRevisionQualification.PackagedCapability(packagedExport.Provenance), snippet.Scope.Targets,
                            "The attached worker lacks the execution and evidence boundary for this reviewed package.", snippet.Scope.OutputFolder));
                    serviceOpenStep = service?.FixedOpenStep == true;
                    if (snippet.Scope.StepFileName is not null)
                    {
                        var required = new List<string> { WriteCapabilities.ClosedStepRestore, WriteCapabilities.ClosedStepRecovery };
                        if (snippet.Scope is { NativeEdit: null, NeutralSource: null })
                            required.Insert(0, WriteCapabilities.ClosedStep);
                        var usesPreferences = snippet.Scope.ScriptRoles?.StepProtocol is not null ||
                            provenance?.Id == PackagedFileProvenance.PreferenceScriptId ||
                            snippet.Original.TryGetProperty("code", out var body) && body.GetString()?.Trim() == ClosedStepPlan.PreferenceCode;
                        if (usesPreferences)
                            required.Add(WriteCapabilities.ClosedStepPreferences);
                        if (snippet.Scope.ScriptRoles is not null)
                            required.Add(WriteCapabilities.ScopedFileScripts);
                        if (required.FirstOrDefault(capability =>
                            !HasCapability(supervisor, instance, supervisor.WorkerGeneration, capability, serviceOpenStep)) is { } missing)
                            return (null, CapabilityBlock(snippet.Scope.NativeEdit is not null ? "legacy-closed-native-edit" :
                                    snippet.Scope.NeutralSource is not null ? "step-import" : "closed-part-step-export",
                                snippet.Scope.Targets, "The attached worker lacks the required guarded file write and restore protection.",
                                snippet.Scope.OutputFolder, missing));
                        if (!serviceOpenStep && packagedExport is null && snippet.Scope.NativeEdit is null)
                            preflightQualification = UnverifiedDisclosure(attachedRevision,
                                usesPreferences ? WriteCapabilities.ClosedStepPreferences : WriteCapabilities.ClosedStep);
                    }
                    export = snippet.Scope with
                    {
                        Instance = instance,
                        ServiceOpenStep = service is { FixedOpenStep: true } && supervisor.Connection?.Revision is { } revision
                            ? new ServiceOpenStepProvenance(service.JobId, revision) : null,
                        ClosedTargetsOnly = packagedExport is not null &&
                            HasCapability(supervisor, instance, supervisor.WorkerGeneration, WriteCapabilities.DocumentWriteInspection),
                        AllowLiveSource = packagedExport is null && snippet.Scope.SupportsLiveSource &&
                            request.Original.GetProperty("code").GetString()?.Trim() == ClosedStepPlan.SupportedCode &&
                            HasCapability(supervisor, instance, supervisor.WorkerGeneration, WriteCapabilities.OpenStepSource, serviceOpenStep),
                    };
                    if (serviceOpenStep && !export.AllowLiveSource)
                        return (null, CapabilityBlock("service-open-step", export.Targets,
                            "The attached worker cannot export a STEP file from an open part.", export.OutputFolder,
                            StepRevisionQualification.ServiceOpenStep));
                    preflight = export.ToPayload();
                    (preflightTool, publicTool, summary) = packagedExport is null
                        ? (WritePreflightRequest.Tool, SnippetRequest.Tool, "Inspect file export scope")
                        : (WritePreflightRequest.Tool, VerifiedScriptRequest.PackageTool, "Inspect packaged file write scope");
                }
                else if (request is CaptureSubmission study)
                {
                    if (!HasCaptureCapability(supervisor, instance, supervisor.WorkerGeneration))
                        return (null, CapabilityBlock("study-capture", [study.Source],
                            "The attached worker cannot capture the measured native assembly profile.", study.RunFolder,
                            StudyCaptureActRequest.Capability));
                    capture = new StudyCapturePreflightRequest(instance, study.Source, study.RunFolder);
                    preflight = capture.ToPayload();
                    (preflightTool, publicTool, summary) = (StudyCapturePreflightRequest.Tool, ServiceProtocol.CaptureStudy,
                        "Inspect live native assembly capture");
                }
                else if (split is not null)
                {
                    if (!HasCapability(supervisor, instance, supervisor.WorkerGeneration, ConfigurationSplitInspection.WriteCapability))
                        return (null, CapabilityBlock("configuration-split", [],
                            "The attached worker cannot publish a reviewed configuration split.", capability: ConfigurationSplitInspection.WriteCapability));
                    preflight = split.Scope.ToPayload();
                    (preflightTool, publicTool, summary) = (ConfigurationSplitInspection.Tool,
                        VerifiedScriptRequest.PackageTool, "Inspect closed configuration split");
                }
                else if (request is DocumentSubmission document)
                {
                    var creation = document.Scope.NewDocument is { } kind ? CreationScope(supervisor, instance, kind) : null;
                    if (document.FirstSave is { } save)
                    {
                        firstSave = new(instance, save, FirstSaveDirection.Save);
                        if (!HasCapability(supervisor, instance, supervisor.WorkerGeneration, firstSave.RequiredCapability))
                            return (null, CapabilityBlock("legacy-first-native-save", ["doc:" + save.Title],
                                "The attached worker lacks the requested first-save destination and recovery boundary.", save.OutputFolder,
                                firstSave.RequiredCapability));
                        preflight = firstSave.ToPayload();
                        (preflightTool, publicTool, summary) = (FirstSaveWriteScope.Tool, SnippetRequest.Tool, "Inspect untitled first save");
                    }
                    else if (creation is not null &&
                        CreatedPartWriteScope.Accepts(document.Original, document.Scope, allowOtherTypes: true))
                    {
                        createdPart = creation;
                        preflight = createdPart.ToPayload();
                        (preflightTool, publicTool, summary) = (CreatedPartWriteScope.Tool, SnippetRequest.Tool,
                            $"Inspect untitled {createdPart.DocumentKind} creation");
                    }
                    else if (creation is null && document.Scope.NewDocument is { } unavailableKind)
                    {
                        return (null, LegacyCreationDiagnostic(supervisor, unavailableKind, document.Scope.Targets));
                    }
                    else if (document.Edit is { } edit)
                    {
                        var capability = edit.SaveToCurrentPath ? LivePartWriteScope.SaveCapability : LivePartWriteScope.Capability;
                        if (!HasCapability(supervisor, instance, supervisor.WorkerGeneration, LivePartWriteScope.Capability) ||
                            !HasCapability(supervisor, instance, supervisor.WorkerGeneration, capability))
                            return (null, CapabilityBlock("legacy-live-write", document.Scope.Targets,
                                "The attached worker lacks live edit or save protection.", capability: capability));
                        livePart = new(instance, edit);
                        preflight = livePart.ToPayload();
                        (preflightTool, publicTool, summary) = (LivePartWriteScope.Tool, SnippetRequest.Tool,
                            edit.SaveToCurrentPath ? "Inspect explicit open-part save" : "Inspect in-memory part edit");
                    }
                    else if (PairedStandaloneEdit.Bind(document.Original, document.Scope) is { } pair)
                    {
                        if (!HasCapability(supervisor, instance, supervisor.WorkerGeneration, PairedStandaloneScope.Capability))
                            return (null, CapabilityBlock("legacy-paired-edit", document.Scope.Targets,
                                "The attached worker lacks paired standalone edit protection.", capability: PairedStandaloneScope.Capability));
                        paired = new(instance, pair);
                        preflight = paired.ToPayload();
                        (preflightTool, publicTool, summary) = (PairedStandaloneScope.Tool, SnippetRequest.Tool, "Inspect two in-memory part edits");
                    }
                    else
                    {
                        if (!HasCapability(supervisor, instance, supervisor.WorkerGeneration, WriteCapabilities.DocumentWriteInspection))
                            return (null, CapabilityBlock("legacy-live-write-inspection", document.Scope.Targets,
                                "The attached worker lacks live document write inspection.", capability: WriteCapabilities.DocumentWriteInspection));
                        preflight = (document.Scope with { Instance = instance }).ToPayload();
                        (preflightTool, publicTool, summary) = (DocumentWriteInspection.Tool, SnippetRequest.Tool,
                            "Inspect live document write scope");
                    }
                }
                else if (request is PackageSubmission script)
                {
                    if (!HasCapability(supervisor, instance, supervisor.WorkerGeneration, WriteCapabilities.PackageStepDryRun))
                        return (null, CapabilityBlock("package-step-dry-run", [],
                            "The attached worker lacks the verified packaged STEP dry-run boundary.", capability: WriteCapabilities.PackageStepDryRun));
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
                    if (prior.Stage != ChangeStage.Done || prior.Approval is null)
                        return (null, ToolResult.Failure(ErrorCode.StaleChange, "This change does not identify an eligible retained backup."));
                    var interruptedPairSeal = prior.UndoAvailable ? null : RetainedPairedPrefix(prior, instance);
                    var loadedReleaseHash = prior.UndoAvailable ? null : RetainedLoadedRelease(prior, instance);
                    if (!prior.UndoAvailable && interruptedPairSeal is null && loadedReleaseHash is null)
                        return (null, ToolResult.Failure(ErrorCode.StaleChange, "This change does not identify an eligible retained backup."));
                    if (DiskRestoreScope(prior, instance) is { } disk)
                    {
                        // SPEC/11 §6.5: undo of a live edit kept at recovery level disk-backup, while the part is closed.
                        if (!WriteCapabilityStatus.Supports(supervisor, AgentDiskRestoreRequest.Capability))
                            return (null, RestoreBlock(AgentDiskRestoreRequest.Capability, "The attached worker cannot restore a live edit's disk backup."));
                        diskRestore = disk;
                        preflight = disk.ToPayload();
                        (preflightTool, publicTool, summary) = (AgentDiskRestoreRequest.Tool, UndoTool, "Inspect disk backup restore");
                    }
                    else if (HasSplitApproval(prior))
                    {
                        if (!CanConfirm() || !HasCapability(supervisor, instance, supervisor.WorkerGeneration, ConfigurationSplitInspection.WriteCapability))
                            return (null, RestoreBlock(ConfigurationSplitInspection.WriteCapability, "A confirmed configuration split restore is unavailable."));
                        if (prior.Outcome == "verify_incomplete" && prior.Stages.Any(step => step.Stage == ChangeStage.Verifying))
                        {
                            splitIncomplete = SplitRecoveryScope(prior, instance);
                            preflight = splitIncomplete.ToPayload();
                            (preflightTool, publicTool, summary) = (ConfigurationSplitRecovery.InspectCompletedTool, UndoTool,
                                "Re-establish completed configuration outputs");
                        }
                        else
                        {
                            splitRestore = SplitRestoreScope(prior, instance);
                            preflight = splitRestore.ToPayload();
                            (preflightTool, publicTool, summary) = (ConfigurationSplitRestoreScope.Tool, UndoTool, "Inspect configuration split restore");
                        }
                    }
                    else if (HasFirstSaveApproval(prior))
                    {
                        var approved = FirstSaveWriteRequest.Parse(prior.Approval.Value);
                        if (approved.ChangeId != prior.Id || approved.OwnerSessionId != prior.Owner.SessionId ||
                            approved.Plan.Scope.Instance != instance || prior.Report is not { } receipt ||
                            approved.Plan.Scope.Direction == FirstSaveDirection.RestoreSaved)
                            throw new ArgumentException("The retained first-save approval does not match the applicable exact receipt.");
                        if (prior.Outcome == "partial" && approved.Plan.Scope is { Direction: FirstSaveDirection.RestoreUntitled, Edit.Overwrite: true } &&
                            ReceiptText(receipt, "resumeReleaseSha256") is { } releaseSeal && IsSha256(releaseSeal))
                        {
                            firstSave = approved.Plan.Scope with { Direction = FirstSaveDirection.ResumeUntitled,
                                Resume = new(prior.Id, approved.PlanHash, releaseSeal) };
                        }
                        else
                        {
                            if (!Guid.TryParse(ReceiptText(receipt, "lease"), out var lease) || lease == Guid.Empty ||
                                ReceiptText(receipt, "manifestSha256") is not { } seal || !IsSha256(seal))
                                throw new ArgumentException("The retained first-save work has no exact live lease.");
                            var direction = approved.Plan.Scope.Direction == FirstSaveDirection.Save
                                ? FirstSaveDirection.RestoreUntitled : FirstSaveDirection.RestoreSaved;
                            firstSave = new(instance, approved.Plan.Scope.Edit, direction, prior.Id, lease, seal);
                        }
                        if (!CanConfirm() || !HasCapability(supervisor, instance, supervisor.WorkerGeneration, firstSave.RequiredCapability))
                            return (null, RestoreBlock(firstSave.RequiredCapability, "A confirmed untitled first-save inverse is unavailable."));
                        preflight = firstSave.ToPayload();
                        (preflightTool, publicTool, summary) = (FirstSaveWriteScope.Tool, UndoTool, "Inspect first-save inverse");
                    }
                    else if (HasCreatedPartApproval(prior))
                    {
                        var approved = CreatedPartWriteRequest.Parse(prior.Approval.Value);
                        if (!CanConfirm() || !HasCapability(supervisor, instance, supervisor.WorkerGeneration, approved.Plan.Scope.RequiredCapability))
                            return (null, RestoreBlock(approved.Plan.Scope.RequiredCapability, $"A confirmed untitled {approved.Plan.Scope.DocumentKind} restore is unavailable."));
                        if (approved.ChangeId != prior.Id || approved.OwnerSessionId != prior.Owner.SessionId ||
                            approved.Plan.Scope.Instance != instance || prior.Report is not { } receipt)
                            throw new ArgumentException("The retained untitled part approval does not match the attached generation.");
                        var lease = Guid.TryParse(ReceiptText(receipt, "lease"), out var token) && token != Guid.Empty ? token : (Guid?)null;
                        var seal = ReceiptText(receipt, "manifestSha256");
                        createdPart = new(instance, prior.Id, lease, seal, approved.Plan.Scope.Kind,
                            approved.Plan.Scope.QualifiedAssembly, approved.Plan.Scope.QualifiedPart, approved.Plan.Scope.QualifiedDrawing);
                        _ = CreatedPartWriteScope.Parse(createdPart.ToPayload());
                        preflight = createdPart.ToPayload();
                        (preflightTool, publicTool, summary) = (CreatedPartWriteScope.Tool, UndoTool, $"Inspect untitled {createdPart.DocumentKind} restore");
                    }
                    else if (HasLiveApproval(prior))
                    {
                        if (!CanConfirm() || !HasCapability(supervisor, instance, supervisor.WorkerGeneration, LivePartWriteScope.Capability))
                            return (null, RestoreBlock(LivePartWriteScope.Capability, "A confirmed live part restore is unavailable on the attached worker."));
                        var approved = LivePartWriteRequest.Parse(prior.Approval.Value);
                        if (approved.Plan.Scope.Edit.SaveToCurrentPath &&
                            !HasCapability(supervisor, instance, supervisor.WorkerGeneration, LivePartWriteScope.SaveCapability))
                            return (null, RestoreBlock(LivePartWriteScope.SaveCapability, "The worker cannot restore an explicitly saved live part."));
                        if (approved.ChangeId != prior.Id || approved.OwnerSessionId != prior.Owner.SessionId ||
                            approved.Plan.Scope.Instance != new InstanceRef(prior.Instance.Pid, prior.Instance.Started) ||
                            prior.Report is not { } receipt || ReceiptText(receipt, "manifestSha256") is not { } manifestHash ||
                            !IsSha256(manifestHash))
                            throw new ArgumentException("The retained approval does not identify the original live part change.");
                        if (approved.Plan.LoadedParent is not null &&
                            (approved.Plan.Scope.Instance != instance ||
                             !HasCapability(supervisor, instance, supervisor.WorkerGeneration, LivePartWriteScope.LoadedChildCapability)))
                            return (null, RestoreBlock(LivePartWriteScope.LoadedChildCapability, "The original loaded parent and worker capability are required for this child restore."));
                        if (prior.Outcome == "partial" && approved.Plan.LoadedParent is not null && loadedReleaseHash is null)
                            return (null, ToolResult.Failure(ErrorCode.StaleChange,
                                "The interrupted loaded operation does not contain an exact retained release checkpoint."));
                        var interruptedRecovery = prior.Outcome == "partial" && loadedReleaseHash is null;
                        if (interruptedRecovery && (approved.Plan.Scope.Instance != instance ||
                            approved.Plan.Scope.PriorChangeId is not null || approved.Plan.Scope.Edit.SaveToCurrentPath ||
                            approved.Plan.LoadedParent is not null || approved.Plan.Scope.OpenUpgrade is not null))
                            return (null, RestoreBlock(LivePartWriteScope.Capability, "The original SolidWorks instance and standalone in-memory edit are required for fresh recovery."));
                        livePart = new(instance, approved.Plan.Scope.Edit, prior.Id, approved.PlanHash, manifestHash,
                            approved.Plan.LoadedParent?.Path, approved.Plan.Scope.OpenUpgrade,
                            InterruptedOriginalDisk: interruptedRecovery ? approved.Plan.Disk : null, LoadedReleaseHash: loadedReleaseHash);
                        preflight = livePart.ToPayload();
                        (preflightTool, publicTool, summary) = (LivePartWriteScope.Tool, UndoTool, "Inspect live part backup restore");
                    }
                    else if (HasPairedApproval(prior))
                    {
                        if (!CanConfirm() || !HasCapability(supervisor, instance, supervisor.WorkerGeneration, PairedStandaloneScope.Capability))
                            return (null, RestoreBlock(PairedStandaloneScope.Capability, "A confirmed paired standalone restore is unavailable."));
                        var approved = PairedStandaloneWriteRequest.Parse(prior.Approval.Value);
                        if (approved.ChangeId != prior.Id || approved.OwnerSessionId != prior.Owner.SessionId ||
                            approved.Plan.Scope.Instance != instance || prior.Report is not { } receipt)
                            throw new ArgumentException("The retained paired restore does not match the exact approval and verified two-part state.");
                        var seal = interruptedPairSeal ?? ReceiptText(receipt, "manifestSha256");
                        if (!IsSha256(seal) || interruptedPairSeal is null &&
                            !VerifiedPairedReceipt(prior.Id, approved.PlanHash, approved.Plan, receipt))
                            throw new ArgumentException("The retained paired restore does not match the exact approval and verified two-part state.");
                        paired = new(instance, approved.Plan.Scope.Edit, prior.Id, approved.PlanHash, seal,
                            InterruptedFirstMember: interruptedPairSeal is null ? null : true);
                        preflight = paired.ToPayload();
                        (preflightTool, publicTool, summary) = (PairedStandaloneScope.Tool, UndoTool,
                            interruptedPairSeal is null ? "Inspect paired open part restore" : "Inspect the interrupted first part");
                    }
                    else
                    {
                        var target = ApprovedOutput(prior, instance);
                        agentFileRestore = UsesAgentFileRestore(prior);
                        previous = BindLegacyServiceProbe(target, prior, supervisor);
                        serviceOpenStep = StepRevisionQualification.AllowsCapability(supervisor.Connection?.Revision, StepRevisionQualification.ServiceOpenStep) &&
                            previous.ServiceOpenStep is { } origin &&
                            ServiceStepRecovery(prior, instance, supervisor)?.Origin == origin;
                        // A typed service export's inverse requires its authenticated original change chain.
                        if (!CanConfirm() || (previous.ServiceOpenStep is not null && !serviceOpenStep) ||
                            !(agentFileRestore ?
                                HasAgentFileCapability(supervisor, instance, supervisor.WorkerGeneration, WriteCapabilities.ClosedStepRestore) :
                                HasCapability(supervisor, instance, supervisor.WorkerGeneration, WriteCapabilities.ClosedStepRestore, serviceOpenStep)))
                            return (null, RestoreBlock(agentFileRestore ? StepRevisionQualification.AgentFileRestore : WriteCapabilities.ClosedStepRestore, "A confirmed file restore is unavailable on the attached worker."));
                        var verified = prior.Stages.Any(step => step.Stage == ChangeStage.Verifying) &&
                            (prior.Outcome is "ok" or "success" or "restored" or "verify_failed" or "verify_incomplete" ||
                                agentFileRestore && prior.Outcome == "partial");
                        var partialBatch = target.Request.NativeBatch is not null && prior.Outcome == "partial" &&
                            prior.Stages.Any(step => step.Stage == ChangeStage.Acting);
                        if (!verified && !partialBatch)
                            return (null, ToolResult.Failure(ErrorCode.StaleChange, "This change does not identify an eligible retained backup."));
                        provenance = target.Package;
                        if (previous.LoadedPrior is not null &&
                            !HasCapability(supervisor, instance, supervisor.WorkerGeneration, WriteCapabilities.LoadedAssemblyRestore))
                            return (null, RestoreBlock(WriteCapabilities.LoadedAssemblyRestore, "The attached worker cannot restore the retained loaded assembly pair."));
                        if (previous.LoadedPrior is { Interrupted: true } &&
                            instance != new InstanceRef(prior.Instance.Pid, prior.Instance.Started))
                            return (null, ToolResult.Failure(ErrorCode.StaleChange, "The interrupted loaded restore requires the original SolidWorks generation."));
                        if (previous.NativePart && !agentFileRestore &&
                            !HasCapability(supervisor, instance, supervisor.WorkerGeneration, WriteCapabilities.NativeClosedPart))
                            return (null, RestoreBlock(WriteCapabilities.NativeClosedPart, "The attached worker cannot restore a closed native part."));
                        if (previous.NativeBatch is not null &&
                            !HasCapability(supervisor, instance, supervisor.WorkerGeneration, WriteCapabilities.NativeClosedPartBatch))
                            return (null, RestoreBlock(WriteCapabilities.NativeClosedPartBatch, "The attached worker cannot restore a batch of closed native parts."));
                        if (previous.NativeClosure is not null &&
                            !HasCapability(supervisor, instance, supervisor.WorkerGeneration, WriteCapabilities.NativePartClosure))
                            return (null, RestoreBlock(WriteCapabilities.NativePartClosure, "The attached worker cannot restore a linked native part."));
                        if (previous.NativeOutput &&
                            !HasCapability(supervisor, instance, supervisor.WorkerGeneration, WriteCapabilities.PackagedStepImport))
                            return (null, RestoreBlock(WriteCapabilities.PackagedStepImport, "The attached worker cannot restore a created native part."));
                        if (provenance is not null &&
                            !HasCapability(supervisor, instance, supervisor.WorkerGeneration, StepRevisionQualification.PackagedCapability(provenance)))
                            return (null, RestoreBlock(StepRevisionQualification.PackagedCapability(provenance), "The attached worker cannot restore this packaged file write."));
                        preflight = previous.ToPayload();
                        (preflightTool, publicTool, summary) = (WriteRecoveryRequest.RestorePreviewTool, UndoTool, "Inspect backup restore scope");
                    }
                }
                var owner = new ChangeOwner(session.SessionId, session.DisplayClient, service?.Attribution, service?.JobId);
                // SPEC/11 §5.2: the change runs under the mode it was admitted with; a tray change mid-job does not affect it, and no
                // change is admitted under a mode the tray has already left (FreezeMode).
                ChangeRecord admitted = null!;
                var admittedOk = false;
                var frozenMode = SafetyMode.Guarded;
                var admittedTightenings = 0;
                ToolResult? frozenRefusal = null;
                FreezeMode(current =>
                {
                    var safetyMode = SafetyModePolicy.Effective(current, service is not null || agent?.Extension is not null);
                    frozenMode = safetyMode;
                    // Read under the same admission lock as the mode: a stricter mode set after this withdraws the change's review (§5.2 item 5).
                    admittedTightenings = Reviews?.Tightenings ?? 0;
                    if (unrestricted is not null &&
                        (frozenRefusal = UnrestrictedModeRefusal(safetyMode, attachedRevision, unrestricted.Targets, unrestricted.OutputFolder)) is not null)
                        return;
                    // SPEC/11 §5.2 item 2: the worker gets the waivable classes the frozen mode allows, never the mode. They are in the
                    // plan hash through the request, and outside the request key, which binds the public arguments.
                    if (SafetyWaivers.For(safetyMode) is { } waivable)
                    {
                        if (agent is not null)
                        {
                            agent = agent with
                            {
                                Waivable = waivable,
                                CarriedWaivers = carriedWaivers?.Where(waiver => SafetyWaivers.Allows(waivable, waiver.RuleId)).ToArray() is { Length: > 0 } carried
                                    ? carried : null,
                            };
                            preflight = agent.ToPayload();
                        }
                        else if (cleanup is not null)
                        {
                            cleanup = cleanup with
                            {
                                Waivable = waivable,
                                Inherited = InheritedArtifacts(cleanup, supervisor.WorkerGeneration, instance, session.SessionId),
                            };
                            if (cleanup.Inherited is not null)
                                cleanup = cleanup with { InheritedOwnerSessionId = session.SessionId };
                            preflight = cleanup.ToPayload();
                        }
                    }
                    var frozen = JsonSerializer.SerializeToElement(new
                    {
                        original = request.Original,
                        scope = agent?.Extension is null ? preflight : agent.ForPlan().ToPayload(),
                        extension = agent?.Extension is { } invocation ? new
                        {
                            id = invocation.Id, version = invocation.Version, digest = invocation.Digest, entry = invocation.Entry,
                            development = invocation.Development, jobHash = invocation.JobHash,
                        } : null,
                        package = provenance,
                        code = packagedExport?.Code,
                        agentFileRestore,
                        revision = supervisor.Connection?.Revision,
                        safetyMode = SafetyModeText.ToWire(safetyMode),
                        carriedFrom,
                    });
                    admittedOk = changes.TryAdmit(owner, new ChangeInstance(instance.Pid, instance.Start), publicTool,
                        summary, frozen, out var record,
                        unrestricted is not null ? UnrestrictedPolicy(safetyMode, unrestricted.Targets) : ChangePolicy.Admitted(safetyMode),
                        service?.ChangeId, binding, queueSlot: slot.Id);
                    admitted = record;
                });
                if (frozenRefusal is not null)
                    return (null, frozenRefusal);
                if (!admittedOk)
                    return (null, Busy(HeldWrite.From(admitted)));
                admittedId = admitted.Id;
                if (agent is not null && AgentFirstSaveSetScope.IsRequested(agent.Effect, agent.Params))
                    preflight = BindSaveSetPreflight(preflight, admitted.Id);
                changes.Advance(admitted.Id, ChangeStage.Queued, ChangeStage.Preflight, qualification: preflightQualification);
                var preflightDeadlines = WritePreflightDeadlines(paired is not null || capture is not null, ownedPreflightStages?.ComputeMs);
                var job = SubmitChangeJob(admitted.Id, "preflight", new JobRequest(session.SessionId, preflightTool, JobKind.Tool,
                    preflight, session.Caller, preflightDeadlines, JobResultReader.Bridge, Service: service?.Attribution, Durable: new(admitted.Id, admitted.Tool),
                    Origin: new(session.DisplayClient, session.Caller.Kind),
                    StopMode: ownedPreflightStages is not null ? TrayStopMode.OwnedDocumentAct : TrayStopMode.Legacy,
                    OwnedStagePlan: ownedPreflightStages));
                var running = new RunningWrite(admitted.Id, job, session, instance, export, previous, package,
                    packagedExport, provenance, request.Original, supervisor.WorkerGeneration)
                { Service = service, ServiceOpenStep = serviceOpenStep, LivePart = livePart, Paired = paired, CreatedPart = createdPart, FirstSave = firstSave, Split = split,
                    SplitRestore = splitRestore, SplitIncomplete = splitIncomplete, Capture = capture,
                    AuthorizeStudyVariants = (request as CaptureSubmission)?.AuthorizeVariants == true,
                    OpenUpgradeTimeoutMinutes = (request as OpenUpgradeSubmission)?.Package.TimeoutMinutes,
                    Agent = agent, Cleanup = cleanup, CheckpointRef = (request as CheckpointSubmission)?.DocumentRef,
                    AgentFileRestore = agentFileRestore, Revision = supervisor.Connection?.Revision,
                    AgentTimeoutMinutes = (request as AgentSubmission)?.Arguments.TimeoutMinutes ?? unrestricted?.TimeoutMinutes,
                    Unrestricted = unrestricted, Mode = frozenMode, DiskRestore = diskRestore, AdmittedTightenings = admittedTightenings };
                _running = running;
                running.Completion = CompleteAsync(running);
                return (running, null);

                string? MissingAgentProtection(params string[] capabilities) => capabilities.FirstOrDefault(capability =>
                    !HasAgentFileCapability(supervisor, instance, supervisor.WorkerGeneration, capability));

                ToolResult CapabilityBlock(string route, IEnumerable<string> targets, string reason, string? outputFolder = null,
                    string? capability = null, string? nextStep = null)
                {
                    capability ??= route;
                    var explanation = StepRevisionQualification.Table.ContainsKey(capability)
                        ? StepRevisionQualification.Refusal(attachedRevision, capability, serviceOpenStep) : null;
                    var rule = SafetyRefusals.CapabilityRule(attachedRevision, capability, serviceOpenStep);
                    return WriteDiagnostic(attachedRevision, route, [.. targets], "capability",
                        explanation ?? StepRevisionQualification.DescribeRefusal(attachedRevision, capability, reason),
                        nextStep ?? WriteCapabilityStatus.CapabilityNextStep, outputFolder, capability: capability, ruleId: rule,
                        ruleNextStep: rule == SafetyRules.RevisionUnverified ? SafetyRefusals.AgentV1Equivalent(capability) : null);
                }

                ToolResult RestoreBlock(string capability, string reason) =>
                    CapabilityBlock("backup-restore", [], reason, capability: capability);

                // SPEC/11 §6.2 item 4: a restore needs the tray only where its approval is shown; Auto skips it, except for a restore
                // that reverts unsaved work (floor-ask), which CompleteAsync still refuses without a presenter.
                bool CanConfirm() => presenter is not null ||
                    SafetyModePolicy.Effective(SafetyModes.Current, service is not null) == SafetyMode.Auto;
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
            // A preflight and a checkpoint write no model or output, so one a quit lost has a known outcome.
            var lostAtQuit = !check.Ok && running.Job.EndedWorker is { Quitting: true };
            if (lostAtQuit)
                check = CancelledByQuit(check, running.CheckpointRef is null
                    ? "SW-Agent quit before this change started to write, so nothing was written. Submit it again once SW-Agent runs."
                    : "SW-Agent quit before the checkpoint was finished, so none was recorded and nothing was written to the model.");
            if (running.CheckpointRef is { } checkpoint)
                return FinishCheckpoint(running, checkpoint, check);
            if (running.Job.Request.OwnedStagePlan is not null)
            {
                check = ClassifyOwnedStop(running.Job, WithOwnedWorkerExit(running, check));
                if (Flag(check.ToJson(), "workerTerminated"))
                {
                    var durable = changes.Find(running.Id) ?? throw new IOException("The admitted change record disappeared.");
                    ReconcileLostOwnership(running, durable, check, preflightEnded: true);
                    return Finish(running, ChangeStage.Preflight, check);
                }
            }
            if (running.Cancellation.IsCancellationRequested)
                return Finish(running, ChangeStage.Preflight, lostAtQuit ? check : Cancelled());
            if (lostAtQuit)
                return Finish(running, ChangeStage.Preflight, check);
            if (!check.Ok)
                return Finish(running, ChangeStage.Preflight, running.Unrestricted is { } refusedUnrestricted
                    ? AddWriteDiagnostic(check, running.Revision, UnrestrictedSnippetRequest.Route, refusedUnrestricted.Targets, "request",
                        check.ToJson()["error"]?["message"]?.GetValue<string>() ?? "The unrestricted snippet preflight failed.",
                        "Fix the declared targets or output folder and resubmit. Nothing ran.", refusedUnrestricted.OutputFolder)
                    : AgentRefusedCapability(running, check) ?? LegacyPreflightDiagnostic(running, check));
            if (check.Has("truncated"))
                return Finish(running, ChangeStage.Preflight, ToolResult.Failure(ErrorCode.PreflightFailed, CutPreflight(check)));
            if (running.Job.Request.Tool == DocumentWriteInspection.Tool)
                return Finish(running, ChangeStage.Preflight, ToolResult.Failure(ErrorCode.PreflightFailed,
                    "The document inspection returned without a supported write route."));
            var capability = running.Unrestricted is not null ? UnrestrictedSnippetRequest.Capability :
                running.Agent is not null ? AgentWriteRequest.Capability :
                running.Cleanup is not null ? AgentDocumentTools.Capability :
                running.DiskRestore is not null ? AgentDiskRestoreRequest.Capability :
                running.Split is not null || running.SplitRestore is not null || running.SplitIncomplete is not null
                ? check.ToJson()["masterOpen"]?.GetValue<bool>() == true
                    ? ConfigurationSplitInspection.OpenWriteCapability : ConfigurationSplitInspection.WriteCapability :
                running.FirstSave is { } firstSaveCapability ? firstSaveCapability.RequiredCapability :
                running.CreatedPart is { } createdCapability ? createdCapability.RequiredCapability :
                running.LivePart is not null ? LivePartWriteScope.Capability :
                running.Paired is not null ? PairedStandaloneScope.Capability :
                running.Package is not null ? WriteCapabilities.PackageStepDryRun :
                running.Export?.NativeBatch == true || running.PreviousOutput?.NativeBatch is not null ? WriteCapabilities.NativeClosedPartBatch :
                running.Export?.NativeEdit is not null || running.PreviousOutput?.NativePart == true ? WriteCapabilities.NativeClosedPart :
                running.PreviousOutput is null ? WriteCapabilities.ClosedStep : WriteCapabilities.ClosedStepRestore;
            if (!HasCurrentCapability())
                return Finish(running, ChangeStage.Preflight, WriteDiagnostic(running.Revision,
                    running.Agent is { } pending ? IntendedRoute(pending.Effect, pending.NewDocument, pending.Params["fileName"]) :
                        running.Cleanup is not null ? "owned-untitled-part-close" : "guarded-write",
                    running.Agent?.Targets ?? running.Cleanup?.ArtifactRefs ?? running.Export?.Targets.ToArray() ?? [],
                    "capability", "The guarded executor is unavailable for this observed route.",
                    "Check the attached worker and revision in sw_status.", ruleId: SafetyRules.PlumbingAttachmentChanged)
                    .WithField("preflight", check.ToJson()));
            PreparedWrite prepared;
            try
            {
                var observed = check.ToJson();
                if (running.LivePart is { OpenUpgrade: { } openUpgrade, PriorChangeId: null } openPart &&
                    observed.ContainsKey("openTarget"))
                {
                    if (!VerifiedOpenVersionInspection(observed, openPart.Edit.Target, openUpgrade.DryRun))
                        throw new ArgumentException("The open-part version inspection did not match the package request.");
                    return Finish(running, ChangeStage.Preflight, WithOpenUpgradePackage(check, openUpgrade));
                }
                if (running.PackagedExport is { Scope.NativeEdit.UpgradeVersion: true } upgrade &&
                    observed["closedStepInputs"] is { } upgradeEvidence && ClosedStepInputs.Read(upgradeEvidence) is { Version: { } version } upgradeInputs &&
                    PathIdentity.Comparer.Equals(upgradeInputs.Source, upgrade.Scope.Targets.Single()) &&
                    version.Saved > 0 && version.Latest >= version.Saved && (upgrade.DryRun || version.IsCurrent))
                    return Finish(running, ChangeStage.Preflight, ToolResult.Success(version.IsCurrent
                        ? "The closed part already uses the current file version." : "Planned the closed part file-version upgrade.",
                        ("source", upgradeInputs.Source), ("savedVersion", version.Saved), ("writerVersion", version.Latest),
                        ("dryRun", upgrade.DryRun), ("skipped", version.IsCurrent)));
                if (running.Split is not null && observed["skipped"]?.GetValue<bool>() == true &&
                    observed["outputs"] is JsonArray { Count: 1 })
                    return Finish(running, ChangeStage.Preflight, check.WithField("dryRun", JsonValue.Create(false)!));
                if (running.SplitIncomplete is { } incomplete)
                    running.SplitRestore = ReestablishSplitRestore(incomplete, observed);
                prepared = running.DiskRestore is { } diskRestore ? PrepareDiskRestore(running, diskRestore, observed) :
                    running.Unrestricted is { } unrestricted ? PrepareUnrestricted(running, unrestricted, observed) :
                    running.Agent is { } agent ? PrepareAgentWrite(running, agent, observed) :
                    running.Cleanup is { } cleanup ? PrepareCleanup(running, cleanup, observed) :
                    running.Capture is { } capture ? PrepareCapture(running, capture, observed) :
                    running.Split is { } split ? PrepareConfigurationSplit(running, split, observed) :
                    running.SplitRestore is { } splitRestore ? PrepareConfigurationSplitRestore(running, splitRestore, observed) :
                    running.FirstSave is { } firstSave ? PrepareFirstSave(running, firstSave, observed) :
                    running.CreatedPart is { } created ? PrepareCreatedPart(running, created, observed) :
                    running.LivePart is { } livePart ? PrepareLivePart(running, livePart, observed) :
                    running.Paired is { } pair ? PreparePairedStandalone(running, pair, observed) :
                    running.Package is { } package ? PreparePackage(running, package, observed) :
                    running.PreviousOutput is { } previous ? PrepareRestore(running, previous, observed) : PrepareExport(running, observed);
            }
            catch (AgentCapabilityException refused)
            {
                return Finish(running, ChangeStage.Preflight, CapabilityDiagnostic(running,
                    ToolResult.Failure(ErrorCode.PreflightFailed, refused.Message), refused.Refusal));
            }
            catch (Exception error) when (error is ArgumentException or JsonException)
            {
                return Finish(running, ChangeStage.Preflight,
                    SafetyRefusals.WithRule(ToolResult.Failure(ErrorCode.PreflightFailed, error.Message), SafetyRules.RuleOf(error),
                        noRelaxedPath: SafetyRules.HasNoRelaxedPath(error)));
            }
            if (!HasCurrentCapability())
                return Finish(running, ChangeStage.Preflight,
                    WriteDiagnostic(running.Revision, running.AgentPlan?.Route ?? "guarded-write",
                        running.Agent?.Targets ?? running.Cleanup?.ArtifactRefs ?? running.Export?.Targets.ToArray() ?? [],
                        "capability", "The attached worker cannot safely execute the observed scope.",
                        "Check sw_status and submit fresh preflight on a supported attachment.", ruleId: SafetyRules.PlumbingAttachmentChanged));
            var qualification = Disclosure(running, capability);
            var expected = ChangeStage.Preflight;
            string? consent = running.Unrestricted is not null && running.Mode == SafetyMode.Auto ? ChangePolicy.ConsentModeSkipped : null;
            // SPEC/11 §8: Ask asks once for the change's waivers, in one window with its write review, unless an allowance covers them.
            if (running.AskWaivers is { Length: > 0 } asked)
            {
                var reviewed = await ReviewOverridesAsync(running, prepared, asked, qualification).ConfigureAwait(false);
                if (reviewed.Ended is { } ended)
                    return FinishUnreviewed(running, reviewed.Stage, ended);
                (expected, consent) = (reviewed.Stage, reviewed.Consent);
            }
            // SPEC/11 §6.2: Auto binds the plan without showing the dialog, unless the change would discard unsaved work (floor-ask).
            else if (prepared.Display is not null && SkipsApproval(running))
            {
                consent = ChangePolicy.ConsentModeSkipped;
                log.Event("write.approvalSkipped", $"{running.Id}: Auto mode skipped the tray confirmation.");
            }
            else if (prepared.Display is { } display)
            {
                if (presenter is null)
                    return Finish(running, expected, DiscardsUnsaved(running)
                        ? SafetyRefusals.WithRule(ToolResult.Failure(ErrorCode.PreflightFailed,
                            "This change would discard unsaved changes, which always needs the user's answer in the SW-Agent tray, and no tray is available to ask."),
                            SafetyRules.FloorAskDiscardUnsaved)
                        : ToolResult.Failure(ErrorCode.PreflightFailed, "The required tray approval is unavailable."));
                lock (_gate)
                {
                    if (running.Cancellation.IsCancellationRequested)
                        return Finish(running, expected, Cancelled());
                    changes.Advance(running.Id, expected, ChangeStage.Confirming, prepared.Payload, qualification: qualification);
                    expected = ChangeStage.Confirming;
                }
                display = ForReview(running, prepared, display, qualification);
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
                    approval: expected == ChangeStage.Preflight ? prepared.Payload : null, qualification: qualification, consent: consent);
                try
                {
                    var minutes = running.AgentTimeoutMinutes ?? running.OpenUpgradeTimeoutMinutes ?? (running.LoadedAssembly is not null || running.SplitRestore is not null ||
                        running.Paired is not null ? 10 :
                        running.LivePart is not null || running.CreatedPart is not null || running.FirstSave is not null
                        ? (running.LivePart?.PriorChangeId ?? running.CreatedPart?.PriorChangeId ?? running.FirstSave?.PriorChangeId) is null &&
                            running.Original.TryGetProperty("timeoutMinutes", out var timeoutMinutes)
                            ? timeoutMinutes.GetInt32()
                            : 10
                        : running.Split?.TimeoutMinutes ?? running.Package?.TimeoutMinutes ?? running.PackagedExport?.TimeoutMinutes);
                    var ownedActStages = running.CleanupPlan is { AssemblyEditEvidence: null } ownedCleanup
                        ? CleanupStages(ownedCleanup.Request, running.WorkerGeneration, MeasureOwnedDocuments, ownedCleanup)
                        : running.AgentPlan is { Route: AgentWritePlan.FirstSaveSet } saveSet
                            ? FirstSaveSetStages(saveSet.Request, running.WorkerGeneration, MeasureOwnedDocuments, AgentFirstSaveSetScope.Read(saveSet))
                            : null;
                    var deadlines = WriteActDeadlines(running.CleanupPlan, running.Capture is not null,
                        running.Export?.ServiceOpenStep is not null, minutes, ownedActStages?.ComputeMs);
                    actJob = SubmitChangeJob(running.Id, "act", new JobRequest(running.Session.SessionId, prepared.Tool, JobKind.Tool,
                        prepared.Payload, running.Session.Caller, deadlines, JobResultReader.Bridge, Service: running.Service?.Attribution,
                        Durable: running.Job.Request.Durable, Origin: new(running.Session.DisplayClient, running.Session.Caller.Kind),
                        StopMode: ownedActStages is not null ? TrayStopMode.OwnedDocumentAct : TrayStopMode.WriteAct, OwnedStagePlan: ownedActStages));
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
            var acted = await JobResultAsync(actJob).ConfigureAwait(false);
            try { return FinishAct(running, acted); }
            catch (Exception error) when (running.LivePart is not null && error is ArgumentException or JsonException)
            {
                if (changes.Find(running.Id) is not { Stage: ChangeStage.Acting or ChangeStage.Verifying } interrupted)
                    throw;
                return FinishInterruptedLive(running.Id, interrupted.Stage, running.LivePart,
                    ToolResult.Failure(ErrorCode.VerifyIncomplete, "The live part receipt could not be recorded. The retained archives require inspection.")
                        .WithField("observation", acted.ToJson()));
            }
            catch (Exception error) when (running.Paired is not null && error is ArgumentException or JsonException)
            {
                if (changes.Find(running.Id) is not { Stage: ChangeStage.Acting or ChangeStage.Verifying } interrupted)
                    throw;
                return FinishInterruptedPaired(running.Id, interrupted.Stage, running.Paired,
                    ToolResult.Failure(ErrorCode.VerifyIncomplete, "The paired receipt could not be verified. Both archives were retained.")
                        .WithField("observation", acted.ToJson()));
            }

            bool HasCurrentCapability()
            {
                var state = slot.Supervisor.Snapshot();
                if (running.AgentFileRestore)
                    return HasAgentFileCapability(state, running.Instance, running.WorkerGeneration, WriteCapabilities.ClosedStepRestore);
                if (running.DiskRestore is not null)
                    return state.Attached == running.Instance && state.WorkerGeneration == running.WorkerGeneration &&
                        WriteCapabilityStatus.Supports(state, capability);
                if (running.Agent is not null || running.Cleanup is not null || running.Unrestricted is not null)
                    return state.Attached == running.Instance && state.WorkerGeneration == running.WorkerGeneration &&
                        state.Connection?.Revision == running.Revision &&
                        WriteCapabilityStatus.Supports(state, capability) &&
                        (running.AgentPlan is not { } plan || AgentProtectionFailure(state, plan.Route) is null) &&
                        (running.Agent?.ExpectedState is null || WriteCapabilityStatus.Supports(state, AgentWriteRequest.StatePreconditionCapability)) &&
                        MissingInMemoryEditCapability(state, running.Agent) is null;
                if (running.Capture is not null)
                    return HasCaptureCapability(state, running.Instance, running.WorkerGeneration);
                return state.Connection?.Revision == running.Revision &&
                    HasCapability(state, running.Instance, running.WorkerGeneration, capability, running.ServiceOpenStep) &&
                    (running.Export?.StepFileName is null ||
                        HasCapability(state, running.Instance, running.WorkerGeneration, WriteCapabilities.ClosedStepRestore, running.ServiceOpenStep) &&
                        HasCapability(state, running.Instance, running.WorkerGeneration, WriteCapabilities.ClosedStepRecovery, running.ServiceOpenStep)) &&
                    (running.LoadedAssembly is null || HasCapability(state, running.Instance, running.WorkerGeneration,
                        WriteCapabilities.LoadedAssemblyRestore)) &&
                    (running.LivePart?.OpenUpgrade is null || HasCapability(state, running.Instance, running.WorkerGeneration, OpenPartVersionUpgrade.Capability)) &&
                    (running.LivePart?.Edit.SaveToCurrentPath != true || HasCapability(state, running.Instance,
                        running.WorkerGeneration, LivePartWriteScope.SaveCapability)) &&
                    (running.LoadedChildParent is null || HasCapability(state, running.Instance,
                        running.WorkerGeneration, LivePartWriteScope.LoadedChildCapability)) &&
                    (running.NativeClosure is null || HasCapability(state, running.Instance, running.WorkerGeneration, WriteCapabilities.NativePartClosure)) &&
                    (running.Export?.ScriptRoles is null || HasCapability(state, running.Instance, running.WorkerGeneration, WriteCapabilities.ScopedFileScripts)) &&
                    (running.Provenance is not { } provenance || HasCapability(state, running.Instance, running.WorkerGeneration,
                        StepRevisionQualification.PackagedCapability(provenance))) &&
                    (running.Export?.AllowLiveSource != true || HasCapability(state, running.Instance, running.WorkerGeneration,
                        WriteCapabilities.OpenStepSource, running.ServiceOpenStep)) &&
                    (!running.UsesPreferences || HasCapability(state, running.Instance, running.WorkerGeneration, WriteCapabilities.ClosedStepPreferences));
            }
        }
        catch (Exception error) when (IsLedgerFailure(error)) { return PersistenceFailure(error, running.Id); }
        finally
        {
            lock (_gate)
            {
                if (running.Agent is { } agent && AgentFirstSaveSetScope.IsRequested(agent.Effect, agent.Params))
                    ClearSaveSetPreflight(running.Id);
                if (ReferenceEquals(_running, running))
                    _running = null;
                running.Cancellation.Dispose();
            }
            WorkerChanged();
        }
    }

    private static ConfigurationSplitRestoreScope ReestablishSplitRestore(ConfigurationSplitRecovery expected, JsonObject observed)
    {
        if (observed["restoreScope"] is not JsonObject scope)
            throw new ArgumentException("The exact completed configuration outputs could not be re-established.");
        var selected = ConfigurationSplitRestoreScope.Parse(JsonSerializer.SerializeToElement(scope));
        if (selected.Instance != expected.Instance || selected.PriorChangeId != expected.ChangeId ||
            selected.PriorPlanHash != expected.PlanHash || selected.OutputFolder != expected.OutputFolder ||
            selected.OutputParent != expected.OutputParent || expected.KnownOutput is { } output && selected.OutputIdentity != output ||
            !selected.Items.Select(item => item.Leaf).SequenceEqual(expected.Leaves) ||
            selected.Items.Where((item, index) => item.Archive != expected.OriginalRestore?[index].Current).Any())
            throw new ArgumentException("The observed restore does not match the earlier approved configuration set.");
        return selected;
    }

    /// <summary>
    /// Decides one write boundary (DESIGN.md §12.3). An acting deadline is checked last, immediately before the durable write:
    /// past it the request is refused and the record stays at the expected stage. A decision to commit is completed however long
    /// the write takes, and the worker waits for it. Once the stage is durable the answer is committed: nothing after the write
    /// can turn it into a refusal.
    /// </summary>
    public string? CommitBoundary(WriteBoundaryRequest transition, WriteBoundaryDeadline deadline)
    {
        if (!_gate.TryEnter(deadline.LockWait))
            return deadline.Refusal(transition.Next);
        try
        {
            if (_running is not { Boundary: { } bound } running || running.Job.IsDone ||
                running.WorkerGeneration != transition.WorkerGeneration || bound != transition.Identity)
                return "The worker request does not match the reserved approved change.";
            if (transition.Next == WriteBoundaryStage.Acting && running.AgentFileRestore &&
                !HasAgentFileCapability(slot.Supervisor.Snapshot(), running.Instance, running.WorkerGeneration, WriteCapabilities.ClosedStepRestore))
                return "The negotiated file recovery boundary is no longer available.";
            if (transition.Next == WriteBoundaryStage.Acting && running is { Agent: not null } or { Cleanup: not null } or { Unrestricted: not null } or { DiskRestore: not null })
            {
                var state = slot.Supervisor.Snapshot();
                var capability = running.Unrestricted is not null ? UnrestrictedSnippetRequest.Capability :
                    running.Agent is not null ? AgentWriteRequest.Capability :
                    running.DiskRestore is not null ? AgentDiskRestoreRequest.Capability : AgentDocumentTools.Capability;
                if (state.Attached != running.Instance || state.WorkerGeneration != running.WorkerGeneration ||
                    !WriteCapabilityStatus.Supports(state, capability) ||
                    running.Agent?.ExpectedState is not null && !WriteCapabilityStatus.Supports(state, AgentWriteRequest.StatePreconditionCapability) ||
                    MissingInMemoryEditCapability(state, running.Agent) is not null)
                    return "The negotiated write attachment changed before act.";
            }
            if (transition.Next == WriteBoundaryStage.Acting && running.Capture is not null &&
                !HasCaptureCapability(slot.Supervisor.Snapshot(), running.Instance, running.WorkerGeneration))
                return "The worker no longer supports the bound native capture.";
            if (transition.Next == WriteBoundaryStage.Acting && running.Export?.AllowLiveSource == true &&
                !HasCapability(slot.Supervisor.Snapshot(), running.Instance, running.WorkerGeneration,
                    WriteCapabilities.OpenStepSource, running.ServiceOpenStep))
                return "The worker no longer supports the bound STEP source scope.";
            if (transition.Next == WriteBoundaryStage.Acting && running.ServiceOpenStep && running.PreviousOutput is not null &&
                !HasCapability(slot.Supervisor.Snapshot(), running.Instance, running.WorkerGeneration,
                    WriteCapabilities.ClosedStepRestore, serviceOpenStep: true))
                return "The worker no longer supports the bound STEP restore scope.";
            if (transition.Next == WriteBoundaryStage.Acting && running.Cancellation.IsCancellationRequested)
                return "The owner cancelled before the act began.";
            var from = transition.Expected == WriteBoundaryStage.Backup ? ChangeStage.Backup : ChangeStage.Acting;
            var to = transition.Next == WriteBoundaryStage.Acting ? ChangeStage.Acting : ChangeStage.Verifying;
            if (changes.Find(bound.ChangeId)?.Stage != from)
                return "The durable change stage has already advanced or no longer matches.";
            if (to == ChangeStage.Acting && running.Cleanup is { AssemblyLifetime: { } cleanupProof, PriorChangeId: { } cleanupOrigin } &&
                cleanupProof != CurrentAssemblyLifetime(cleanupOrigin, running.Instance, running.Session.SessionId))
                return "The original assembly lock lifetime ended before cleanup. All created objects were retained.";
            if (deadline.HasPassed)
                return deadline.Refusal(transition.Next);
            try
            {
                changes.Advance(bound.ChangeId, from, to);
            }
            catch (Exception error) when (changes.Find(bound.ChangeId)?.Stage == to)
            {
                // Durable before the failure (a status listener, say): the stage is crossed, and the reply must say so.
                log.Event("write.boundaryAfterCommit", $"{bound.ChangeId} {to}: {error.Message}");
            }
            if (to == ChangeStage.Acting)
            {
                try
                {
                    RememberAssemblyLifetime(running);
                }
#pragma warning disable CA1031 // Acting is durable; a missing lease only makes a later cleanup refuse, which is the safe side.
                catch (Exception error)
#pragma warning restore CA1031
                {
                    log.Event("write.boundaryAfterCommit", $"{bound.ChangeId} {to}: the assembly lease was not recorded: {error.Message}");
                }
            }
            return null;
        }
        finally
        {
            _gate.Exit();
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
        if (running.ServiceOpenStep && !sourceOpen)
            throw new ArgumentException("The requested STEP source must still be open in the user's SolidWorks session.");
        if (running.Export?.NativeBatch == true)
            return PrepareNativeBatch(running, observed);
        if (running.Export?.StepFileName is not { } leaf || observed["closedStepInputs"] is not { } node ||
            ClosedStepInputs.Read(node) is not { } inputs || !string.Equals(inputs.FileName, leaf, StringComparison.Ordinal))
            throw new ArgumentException("This executor supports only the guarded compiled single-part STEP route with complete file evidence.");
        if (sourceOpen != (inputs.LiveSourceToken is not null))
            throw new ArgumentException("The observed STEP source mode and its evidence do not match the requested scope.");
        if (inputs.ServiceOpenStep != running.Export.ServiceOpenStep)
            throw new ArgumentException("The observed service STEP provenance does not match the requested scope.");
        var package = running.PackagedExport;
        var code = package?.Code ?? running.Original.GetProperty("code").GetString()!;
        var plan = new ClosedStepPlan(running.Instance, code, inputs.Source, inputs.SourceState, inputs.OutputFolder,
            inputs.OutputIdentity, leaf, inputs.ExistingOutput, "Default", inputs.OutputTree, package?.Provenance,
            running.Export?.NativeEdit, NativeClosure: inputs.NativeClosure, ScriptRoles: running.Export?.ScriptRoles,
            LiveSourceToken: inputs.LiveSourceToken, Version: inputs.Version, ServiceOpenStep: inputs.ServiceOpenStep);
        var supervisor = slot.Supervisor.Snapshot();
        foreach (var required in StepRevisionQualification.ExportCapabilities(plan))
        {
            var advertised = required == StepRevisionQualification.ServiceOpenStep ? WriteCapabilities.OpenStepSource : required;
            if (!HasCapability(supervisor, running.Instance, running.WorkerGeneration, advertised, running.ServiceOpenStep))
                throw SafetyRules.Attach(new ArgumentException(StepRevisionQualification.Refusal(running.Revision, required, running.ServiceOpenStep) ??
                    StepRevisionQualification.DescribeRefusal(running.Revision, required,
                        "The attached worker lacks the required protection for the observed file scope.")),
                    SafetyRefusals.CapabilityRule(running.Revision, required, running.ServiceOpenStep));
        }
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
        if (scope.OpenUpgrade is not null)
            running.OpenUpgradePlan = plan;
        var nonce = Guid.NewGuid();
        var intent = new LivePartWriteRequest(running.Id, running.Session.SessionId, nonce.ToString("N"), plan.ComputeHash(), plan);
        var payload = intent.ToPayload();
        _ = LivePartWriteRequest.Parse(payload);
        running.LoadedChildParent = plan.LoadedParent;
        if (plan.LoadedParent is { } parent)
        {
            if (scope.PriorChangeId is not { } prior)
                return new(LivePartWriteRequest.Tool, payload, nonce, intent.PlanHash, null);
            running.RevertsUnsaved = plan.Dirty;
            var description = $"Restore {scope.Edit.Dimension} from {DescribeRestoreLength(plan.LiveMetres)} to " +
                $"{DescribeRestoreLength(plan.RestoreMetres!.Value)} in the loaded part and solve its existing mate. " +
                $"The parent stays open and dirty after the mate solve. The three saved files remain unchanged.";
            if (scope.LoadedReleaseHash is not null)
                description = $"Put back the live state from before the interrupted loaded part restore. " +
                    $"Return {scope.Edit.Dimension} to {DescribeRestoreLength(plan.RestoreMetres!.Value)} and solve its existing mate. " +
                    "The dirty parent stays open, its saved files stay unchanged, and the displaced split mate is archived. " +
                    "This recovery has no direct inverse.";
            if (plan.RestoreDirty)
                description += " The restored child will show unsaved changes.";
            if (plan.Dirty)
                description += " The displaced unsaved child state will be independently backed up.";
            var loadedReview = Approval(running, "restore live part from backup", description, "Restore", scope.Edit.Target, null,
                [new("Restore loaded part in memory", scope.Edit.Target, plan.Disk.Sha256),
                 new("Keep referencing assembly open", parent.Path, parent.Disk.Sha256),
                 new("Preserve other component", parent.SiblingPath, parent.SiblingDisk.Sha256),
                 new("Retained native copy", Path.Combine(backupsDirectory, prior, "live-baseline.SLDPRT"), plan.RestoreLive!.Sha256)],
                Path.GetDirectoryName(scope.Edit.Target)!, intent.PlanHash, 1);
            return new(LivePartWriteRequest.Tool, payload, nonce, intent.PlanHash, loadedReview);
        }
        if (scope.PriorChangeId is not { } previous)
        {
            var save = scope.OpenUpgrade is not null ? Approval(running, "upgrade native file version",
                $"Upgrade the saved version from {plan.DiskVersion!.Value.Saved} to {plan.DiskVersion.Value.Latest}, keeping the exact part open.",
                "Upgrade", scope.Edit.Target, OpenPartVersionUpgrade.Code,
                [new("Save the open part in place", scope.Edit.Target, plan.Disk.Sha256),
                 new("Separate saved and live archives", Path.Combine(backupsDirectory, running.Id), null)],
                Path.GetDirectoryName(scope.Edit.Target)!, intent.PlanHash, 1) : scope.Edit.SaveToCurrentPath ? Approval(running, "modifies-models",
                $"Save the current in-memory part to its existing path. The approved driving length is {DescribeRestoreLength(plan.LiveMetres)}.",
                "Save", scope.Edit.Target, LivePartDimensionEdit.SaveCode,
                [new("Save this open part in place", scope.Edit.Target, plan.Disk.Sha256),
                 new("Separate saved and live archives", Path.Combine(backupsDirectory, running.Id), null)],
                Path.GetDirectoryName(scope.Edit.Target)!, intent.PlanHash, 1) : null;
            return new(LivePartWriteRequest.Tool, payload, nonce, intent.PlanHash, save);
        }

        var target = scope.Edit.Target;
        running.RevertsUnsaved = plan.Dirty;
        var history = Path.Combine(backupsDirectory, previous);
        var current = Path.Combine(backupsDirectory, running.Id);
        var restoreLive = Path.Combine(history, "live-baseline.SLDPRT");
        var restoreDisk = plan.RestoreLive == plan.RestoreDisk ? restoreLive : Path.Combine(history, "backup.SLDPRT");
        var restoreLength = DescribeRestoreLength(plan.RestoreMetres!.Value);
        var purpose = scope.OpenUpgrade is not null
            ? $"Close and reopen the exact part and restore saved version {plan.RestoreSavedVersion} from the verified archive."
            : plan.LiveMetres == plan.RestoreMetres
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
        running.RevertsUnsaved = closing && plan.Dirty;
        var kind = scope.DocumentKind;
        var purpose = closing
            ? $"Close the exact untitled {kind}. Capture and verify its current content first so the close can be undone."
            : $"Recover the captured content into a new visible untitled {kind}. SOLIDWORKS will assign its title.";
        List<WriteApprovalPath> paths =
        [
            new(closing ? $"{char.ToUpperInvariant(kind[0])}{kind[1..]} to close" : $"Previously closed {kind}", plan.Title, null),
            new("Private native capture", Path.Combine(folder, scope.NativeLeaf), null),
        ];
        if (plan.DrawingPaper is { } paper)
            paths.Add(new("Drawing sheet", FormattableString.Invariant($"{paper.Sheet} · {paper.Width * 1000:G12} × {paper.Height * 1000:G12} mm"), null));
        var review = Approval(running, $"restore untitled {kind} from backup", purpose, closing ? "Close" : "Recover",
            plan.Title, null, paths, folder, intent.PlanHash, 1);
        return new(CreatedPartWriteRequest.Tool, payload, nonce, intent.PlanHash, review with { UntitledDocumentKind = kind });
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
        running.RevertsUnsaved = scope.Direction != FirstSaveDirection.Save && plan.Dirty;
        var (action, purpose) = scope.Direction switch
        {
            FirstSaveDirection.ResumeUntitled => ("Recover untitled",
                $"Resume the interrupted recovery. Return the exact retained original file to the vacant path {scope.Edit.Destination}, and open the original untitled content in a new visible window."),
            FirstSaveDirection.Save when scope.Edit.Overwrite => ("First save",
                $"Save {plan.Title} in its existing window at {scope.Edit.Destination}. Replace the exact closed file there after retaining its original object and a verified backup."),
            FirstSaveDirection.Save => ("First save",
                $"Save {plan.Title} in its existing window at {scope.Edit.Destination}. The approved destination is vacant. Existing files are protected from replacement."),
            FirstSaveDirection.RestoreUntitled when scope.Edit.Overwrite => ("Restore untitled",
                $"Close {plan.Title}, archive its current live state and saved file, return the original displaced file to {scope.Edit.Destination}, and recover the original content in a new visible untitled window."),
            FirstSaveDirection.RestoreUntitled => ("Restore untitled",
                $"Close {plan.Title}, move the exact saved file into backup, and recover the original content in a new visible untitled window. The current live content will be archived first."),
            FirstSaveDirection.RestoreSaved when scope.Edit.Overwrite => ("Restore saved",
                $"Close {plan.Title}, retain the exact previously restored destination in backup, and reopen a new saved window at {scope.Edit.Destination} with the verified later live edit if present."),
            _ => ("Restore saved",
                $"Close {plan.Title} and reopen a new saved window at {scope.Edit.Destination}. Restore the retained native file at the vacant destination and replay its verified later live edit if present."),
        };
        List<WriteApprovalPath> evidenceRows = [new(scope.Direction == FirstSaveDirection.ResumeUntitled
                ? "Previously closed source" : "Exact visible source", plan.Title, null),
            new("Native destination", scope.Edit.Destination, plan.CurrentDisk?.Sha256)];
        if (plan.RetainedDestination is { } displaced)
            evidenceRows.Add(new("Retained file to restore", scope.Edit.Destination, displaced.Sha256));
        if (scope.Resume is { } released)
            evidenceRows.Add(new("Verified release checkpoint",
                Path.Combine(backupsDirectory, released.InterruptedChangeId, "first-save-released.json"), released.ReleaseSha256));
        var review = Approval(running, scope.Direction == FirstSaveDirection.Save ? "writes-new-files" : "first-save inverse",
            purpose, action, scope.Edit.Destination,
            scope.Direction == FirstSaveDirection.Save ? UntitledPartFirstSave.Code : null,
            evidenceRows, scope.Edit.OutputFolder, intent.PlanHash, 1);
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

    private PreparedWrite PreparePairedStandalone(RunningWrite running, PairedStandaloneScope scope, JsonObject observed)
    {
        if (observed[PairedStandaloneWriteRequest.ApprovalField] is not { } evidence ||
            PairedStandaloneWritePlan.Read(evidence) is not { } plan || plan.Scope != scope)
            throw new ArgumentException("The worker observation does not match the exact requested standalone pair.");
        running.PairedPlan = plan;
        var nonce = Guid.NewGuid();
        var request = new PairedStandaloneWriteRequest(running.Id, running.Session.SessionId, nonce.ToString("N"), plan.ComputeHash(), plan);
        var payload = request.ToPayload();
        _ = PairedStandaloneWriteRequest.Parse(payload);
        var restoring = scope.PriorChangeId is not null;
        var preserveSecond = plan.Desired is [_, var second] && MatchesBefore(second, plan.Current[1]);
        running.RevertsUnsaved = restoring && plan.Current.Where((member, index) => !(preserveSecond && index == 1)).Any(member => member.Dirty);
        var action = scope.InterruptedFirstMember == true ? "Recover first open part" :
            preserveSecond ? "Restore first open part" : restoring ? "Restore open parts" : "Edit open parts";
        LivePartDimensionEdit[] edits = [scope.Edit.First, scope.Edit.Second];
        var paths = edits.Select((edit, index) =>
        {
            var before = plan.Current[index];
            var after = plan.Desired?[index].Metres ?? edit.Metres;
            var label = preserveSecond && index == 1
                ? FormattableString.Invariant($"Retain {before.Metres * 1000:G12} mm {(before.Dirty ? "unsaved" : "clean")}")
                : FormattableString.Invariant($"{before.Metres * 1000:G12} mm → {after * 1000:G12} mm");
            return new WriteApprovalPath(label,
                edit.Target, before.Disk.Sha256);
        }).ToArray();
        var purpose = scope.InterruptedFirstMember == true
            ? $"Recover only the first part's original live state from interrupted change {scope.PriorChangeId}. Retain its independent saved bytes and both live and saved states of the second part. Keep both windows open."
            : preserveSecond
            ? $"Restore the first live part from change {scope.PriorChangeId}. Preserve the second part's live state, both windows and both saved files."
            : restoring
            ? $"Restore the two approved live models from change {scope.PriorChangeId}. Keep both windows open and both saved files unchanged."
            : "Edit the two approved driving dimensions in memory. Keep both windows open and both saved files unchanged. Retain independent native backups.";
        var review = Approval(running, restoring ? "backup restore" : "edits-open-document", purpose, action,
            scope.Edit.First.Target, restoring ? null : PairedStandaloneEdit.Code, paths,
            Path.Combine(backupsDirectory, running.Id), request.PlanHash, paths.Length);
        return new(PairedStandaloneWriteRequest.Tool, payload, nonce, request.PlanHash, review);

        static bool MatchesBefore(PairedStandaloneDesired saved, PairedStandaloneCurrent before) =>
            saved.Metres == before.Metres && saved.Dirty == before.Dirty && saved.ContentSha256 == before.ContentSha256;
    }

    private PreparedWrite PrepareConfigurationSplit(RunningWrite running, ResolvedConfigurationSplit split, JsonObject observed)
    {
        if (observed["writeEvidence"] is not JsonObject evidence ||
            evidence["master"]?.Deserialize<WriteFileState>(JsonSerializerOptions.Web) is not { } master ||
            evidence["outputParent"]?.Deserialize<WriteFileIdentity>(JsonSerializerOptions.Web) is not { } outputParent ||
            evidence["outputs"]?.Deserialize<ConfigurationSplitOutputs.Row[]>(JsonSerializerOptions.Web) is not { } outputs)
            throw new ArgumentException("The worker did not establish the complete native configuration set.");
        var open = evidence["openMaster"]?.Deserialize<ConfigurationSplitOpenMaster>(JsonSerializerOptions.Web);
        if ((observed["masterOpen"]?.GetValue<bool>() == true) != (open is not null))
            throw new ArgumentException("The visible configuration master could not be bound to the approved plan.");
        var plan = new ConfigurationSplitPlan(running.Instance, split.Scope, master, outputParent, outputs, split.Package, open);
        var nonce = Guid.NewGuid();
        var request = new ConfigurationSplitWriteRequest(running.Id, running.Session.SessionId, nonce.ToString("N"), plan.ComputeHash(), plan);
        var payload = request.ToPayload();
        _ = ConfigurationSplitWriteRequest.Parse(payload);
        var output = Path.Combine(plan.Scope.OutputFolder, Path.GetFileNameWithoutExtension(plan.Scope.Master));
        var paths = new List<WriteApprovalPath> { new(open is null ? "Closed master to preserve" : "Open master to preserve", plan.Scope.Master, master.Sha256) };
        paths.AddRange(outputs.Select(row => new WriteApprovalPath("New configuration file", Path.Combine(output, row.Leaf), null)));
        var preservation = open is null ? "The master and existing files are protected." :
            $"Use the open master with {open.ActiveConfiguration} active. Capture its current configurations separately from the saved master. Keep the master open and preserve its live state and existing files.";
        var review = Approval(running, "writes-new-files",
            $"Run {ConfigurationSplitInspection.ScriptId} from package {split.Package.PackageVersion}. Publish one independently verified part for each configuration in a new folder. {preservation}",
            "Split configurations", output, split.Package.Code!, paths, output, request.PlanHash, outputs.Length);
        return new(ConfigurationSplitWriteRequest.Tool, payload, nonce, request.PlanHash, review);
    }

    private PreparedWrite PrepareConfigurationSplitRestore(RunningWrite running, ConfigurationSplitRestoreScope scope, JsonObject observed)
    {
        var hash = scope.ComputeHash();
        if (ReceiptText(observed, "planHash") != hash)
            throw new ArgumentException("The worker did not verify the complete configuration restore preflight.");
        var nonce = Guid.NewGuid();
        var request = new ConfigurationSplitRestoreRequest(running.Id, running.Session.SessionId, nonce.ToString("N"), hash, scope);
        var payload = request.ToPayload();
        _ = ConfigurationSplitRestoreRequest.Parse(payload);
        var withdraw = scope.Items[0].Current is not null;
        var paths = scope.Items.Select(item => new WriteApprovalPath(
            withdraw ? "Configuration file to back up and withdraw" : "Vacant path for archived configuration file",
            Path.Combine(scope.OutputFolder, item.Leaf), (item.Current ?? item.Archive)!.Sha256));
        var review = Approval(running, "backup restore",
            withdraw ? "Move the exact closed configuration files to verified backup. Leave the folder and other entries in place."
                : "Restore the archived configuration-file bytes to the listed vacant paths.",
            withdraw ? "Withdraw configurations" : "Restore configurations", scope.OutputFolder, null, paths, scope.OutputFolder,
            request.PlanHash, scope.Items.Count);
        return new(ConfigurationSplitRestoreRequest.Tool, payload, nonce, request.PlanHash, review);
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
            plan.NativeOutput != previous.NativeOutput || plan.ServiceOpenStep != previous.ServiceOpenStep ||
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
            running.RevertsUnsaved = loaded.Dirty;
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
                ["liveBackup"] = retained ? RetainedLoadedArchive(change, $"live-{index}{Path.GetExtension(path)}") : null,
                ["detail"] = "The worker returned no verified disk or live state for this child.",
            });
        }
        return result;
    }

    private ToolResult WithLoadedParentArchives(ToolResult result, string change, string extension, bool retained)
    {
        if (retained && RetainedLoadedArchive(change, "parent-saved" + extension) is { } saved)
            result = result.WithField("parentSavedBackup", JsonValue.Create(saved));
        if (retained && RetainedLoadedArchive(change, "parent-live" + extension) is { } live)
            result = result.WithField("parentLiveBackup", JsonValue.Create(live));
        return result;
    }

    private string? RetainedLoadedArchive(string change, string file)
    {
        var path = Path.Combine(backupsDirectory, change, file);
        return File.Exists(path) ? path : null;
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
        if (AgentApproval(previous) is { } negotiated)
        {
            if (negotiated.ChangeId != previous.Id || negotiated.OwnerSessionId != previous.Owner.SessionId ||
                negotiated.Plan.Request.Instance != new InstanceRef(previous.Instance.Pid, previous.Instance.Started) ||
                negotiated.Plan.Recovery(previous.Id) is not { } recovery)
                throw new ArgumentException("The retained negotiated change does not prove an eligible backed-up scope.");
            return new(recovery with { Instance = attached }, Package: null, OpenSource: negotiated.Plan.Document is not null);
        }
        if (previous.Tool is SnippetRequest.Tool or VerifiedScriptRequest.PackageTool && !IsPackagedDryRun(previous))
        {
            var export = WriteActRequest.Parse(approval);
            if (export.Plan.ServiceOpenStep is { } service && service.JobId != previous.Owner.ServiceJobId)
                throw new ArgumentException("The retained service STEP origin does not match its durable owner.");
            if (export.ChangeId == previous.Id && export.OwnerSessionId == previous.Owner.SessionId &&
                export.Plan.Instance == new InstanceRef(previous.Instance.Pid, previous.Instance.Started) &&
                (export.Plan.Package is not null) == (previous.Tool == VerifiedScriptRequest.PackageTool))
                return new(new(previous.Id, attached, export.Plan.OutputFolder, export.Plan.OutputIdentity, export.Plan.FileName,
                    NativePart: export.Plan.NativeEdit is not null, NativeBatch: export.Plan.NativeBatch is { } batch
                        ? new(export.PlanHash, batch.Select(item => new WriteNativeFile(item.OutputFolder, item.OutputIdentity, item.FileName)).ToArray())
                        : null, NativeClosure: export.Plan.NativeClosure, NativeOutput: export.Plan.ImportsPart,
                    ServiceOpenStep: export.Plan.ServiceOpenStep),
                    export.Plan.Package, OpenSource: export.Plan.LiveSourceToken is not null);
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
        var originatingCaller = running.Session.ServiceDispatch?.SessionCaller ?? running.Session.Caller;
        var caller = originatingCaller.Kind == CallerPlatform.Wsl ? $"WSL · {originatingCaller.Distro}" : "Windows";
        var owner = running.Session.DisplayClient;
        if (running.Service?.Attribution is { } service)
        {
            if (service is { SessionOwned: true, InitiatingSessionId: { } initiating })
                owner = $"{service.ClientName} for {owner} · {AgentSession.SessionRef(initiating)}";
            else if (service.InitiatingSessionId is { } session)
                owner += $" · initiating session {session}";
            if (service.StudyId is { } study)
                owner += $" · study {study}";
        }
        return new(running.Id, owner, caller, effect, purpose, action, destination,
            code, [.. paths], outputFolder, Path.Combine(backupsDirectory, running.Id), planHash, partCount);
    }

    // What a confirmation's result calls the change.
    private static string OperationName(RunningWrite running) =>
        running.Unrestricted is not null ? "unrestricted snippet" :
        running.Agent is not null ? "agent-directed write" :
        running.Cleanup is not null ? "artifact cleanup" :
        running.Capture is not null ? "native study capture" :
        running.FirstSave is not null ? "first-save operation" :
        running.CreatedPart is not null ? "untitled part restore" :
        running.LoadedAssembly is not null ? "loaded assembly restore" :
        running.LivePart is null ? "STEP change" : "live part restore";

    // The tray confirmation. withdrawal, for a change a session allowance covers (SPEC/11 §8.3), closes it when the user moves to a
    // stricter mode, and withdrawn is then its result.
    private async Task<ToolResult?> RequestApprovalAsync(RunningWrite running, WriteApproval review,
        OverrideReviewGate.Withdrawal? withdrawal = null, Func<ToolResult>? withdrawn = null)
    {
        var operation = OperationName(running);
        using var expires = new CancellationTokenSource(approvalTimeout ?? TimeSpan.FromMinutes(10), time);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(expires.Token, running.Cancellation.Token,
            withdrawal?.Token ?? CancellationToken.None);
        try
        {
            var accepted = await presenter!.PresentAsync(review, cancellation.Token).ConfigureAwait(false);
            cancellation.Token.ThrowIfCancellationRequested();
            return accepted ? null : Unconfirmed(DeclinedEnding);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return running.Cancellation.IsCancellationRequested ? Cancelled()
                : withdrawal?.IsWithdrawn == true && withdrawn is not null ? withdrawn() : Unconfirmed(ExpiredEnding);
        }
        catch (InvalidOperationException error)
        {
            log.Event("write.confirmationFailed", $"{running.Id}: {error.Message}");
            return Unconfirmed(NotShownEnding);
        }

        // A confirmation that discards unsaved work is floor-ask; any other is an approval (SPEC/11 §3, §4.3).
        ToolResult Unconfirmed(string ending) => SafetyRefusals.WithRule(ToolResult.Failure(ErrorCode.NotConfirmed, $"The {operation}{ending}"),
            DiscardsUnsaved(running) ? SafetyRules.FloorAskDiscardUnsaved : SafetyRules.ApprovalWriteConfirmation);
    }

    // How a confirmation ended without approval; the agent's next step depends on which.
    private const string DeclinedEnding = SafetyRefusals.DeclinedEnding;
    private const string ExpiredEnding = " confirmation expired.";
    private const string NotShownEnding = " confirmation could not be displayed.";

    private static RevisionDisclosure? Disclosure(RunningWrite running, string capability)
    {
        var policy = running.AgentPlan?.Route ??
            (running.AgentFileRestore ? StepRevisionQualification.AgentFileRestore :
                running.UsesPreferences ? WriteCapabilities.ClosedStepPreferences : capability);
        return UnverifiedDisclosure(running.Revision, policy, running.ServiceOpenStep);
    }

    private static RevisionDisclosure? UnverifiedDisclosure(string? revision, string capability, bool serviceOpenStep = false)
    {
        if (!StepRevisionQualification.Table.ContainsKey(capability))
            return null;
        var qualification = StepRevisionQualification.Describe(revision, capability, serviceOpenStep);
        return qualification.State == "unverified-revision" ? qualification : null;
    }

    private ToolResult FinishAct(RunningWrite running, ToolResult result)
    {
        ChangeRecord durableChange;
        // The job has ended, so no boundary can start any more (CommitBoundary refuses a finished job). One already deciding holds
        // the lock until its durable write is done: read the stage after it, never in the middle.
        lock (_gate)
            durableChange = changes.Find(running.Id) ?? throw new IOException("The approved change record disappeared.");
        var stage = durableChange.Stage;
        // No act boundary was crossed and none can be now, so this outcome is known: cancelled, as a start after a crash there says.
        if (stage == ChangeStage.Backup && !result.Ok && running.Job.EndedWorker is { Quitting: true })
            result = CancelledByQuit(result, "SW-Agent quit before this change started to write, so nothing was written. Submit it again once SW-Agent runs.");
        if (running.AgentPlan?.Route == AgentWritePlan.FirstSaveSet)
            result = WithOwnedWorkerExit(running, result);
        result = ClassifyOwnedStop(running.Job, result);
        if (Flag(result.ToJson(), "workerTerminated"))
            ReconcileLostOwnership(running, durableChange, result);
        if (running.Unrestricted is not null)
            return FinishUnrestricted(running, durableChange, result);
        if (running.DiskRestore is not null)
            return FinishDiskRestore(running, durableChange, result);
        if (running.Agent is not null || running.Cleanup is not null)
            return FinishNegotiatedWrite(running, durableChange, result);
        if (running.Capture is not null)
            return FinishCapture(running, durableChange, result);
        if (running.Split is not null || running.SplitRestore is not null)
            return FinishSplit(running, stage, result);
        if (running.PairedPlan is { } pair)
            return FinishPairedStandalone(running, pair, stage, result);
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
                (result.Error is ErrorCode.Cancelled or ErrorCode.Timeout || running.Job.EndedWorker is { Quitting: true }) &&
                File.Exists(Path.Combine(backupsDirectory, running.Id, "in-place-intent.json"));
            if (!result.Ok)
            {
                var retained = File.Exists(Path.Combine(backupsDirectory, running.Id, "in-place-intent.json"));
                report = report.WithField("parent", loaded.Path)
                    .WithField("items", UnobservedLoadedItems(running.Id, paths, retained));
                report = WithLoadedParentArchives(report, running.Id, Path.GetExtension(loaded.Path), retained);
            }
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
                ((created.Kind is not null || created.QualifiedPart) && ReceiptText(receipt, "documentKind") != created.DocumentKind) ||
                (created.QualificationField is { } qualifier && (receipt[qualifier] is not JsonValue qualified ||
                    !qualified.TryGetValue<bool>(out var measured) || !measured || !IsSha256(ReceiptText(receipt, "contentSha256")))) ||
                (created.QualifiedDrawing && (receipt["drawingPaper"] is not JsonObject actualPaper ||
                    durableChange.Approval is not { } drawingApproval ||
                    !drawingApproval.TryGetProperty(CreatedPartWriteRequest.ApprovalField, out var drawingPlan) ||
                    !drawingPlan.TryGetProperty("drawingPaper", out var expectedPaper) ||
                    !JsonNode.DeepEquals(actualPaper, JsonNode.Parse(expectedPaper.GetRawText())))) ||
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
                !PathIdentity.Comparer.Equals(ReceiptText(receipt, "target"), part.Edit.Target) ||
                (part.OpenUpgrade is { } upgrade && !VerifiedOpenUpgrade(receipt, upgrade, running.OpenUpgradePlan)) ||
                running.LoadedChildParent is { } parent && !VerifiedLoadedParent(receipt, parent, running.Id))
            {
                if (result.Ok && running.LoadedChildParent is { } protectedParent &&
                    ReceiptText(receipt, "stage") == "partial" &&
                    ReceiptText(receipt, "changeId") == running.Id &&
                    ReceiptText(receipt, "planHash") == running.Boundary?.PlanSha256 &&
                    PathIdentity.Comparer.Equals(ReceiptText(receipt, "parent"), protectedParent.Path) &&
                    PathIdentity.Comparer.Equals(ReceiptText(receipt, "target"), part.Edit.Target) &&
                    receipt["parentBoundaryConflict"] is JsonValue conflict && conflict.TryGetValue<bool>(out var changed) && changed)
                    result = ToolResult.Failure(ErrorCode.VerifyFailed,
                            $"The protected parent '{protectedParent.Path}' failed the independently verified mate-solve boundary.")
                        .WithField("observation", receipt);
                else if (result.Ok)
                    result = ToolResult.Failure(ErrorCode.VerifyIncomplete, "The worker receipt does not verify the approved live part.")
                        .WithField("observation", receipt);
                return FinishInterruptedLive(running.Id, stage, part, result);
            }
            if (part.LoadedReleaseHash is not null &&
                (receipt["recoveredReleasedChild"] is not JsonValue recovered || !recovered.TryGetValue<bool>(out var exact) || !exact ||
                 receipt["automaticUndo"] is not JsonValue reversible || !reversible.TryGetValue<bool>(out var hasInverse) || hasInverse ||
                 ReceiptText(receipt, "stoppedClosureProof") is null || ReceiptText(receipt, "solvedClosureProof") is null))
                return FinishInterruptedLive(running.Id, stage, part,
                    ToolResult.Failure(ErrorCode.VerifyIncomplete, "The worker receipt does not verify exact loaded-child compensation.")
                        .WithField("observation", receipt));
            var canUndo = part.LoadedReleaseHash is null && (receipt["automaticUndo"] is null ||
                receipt["automaticUndo"] is JsonValue available && available.TryGetValue<bool>(out var allowed) && allowed);
            if (part.LoadedReleaseHash is not null)
            {
                var recoveredResult = ToolResult.Success("Recovered the dirty loaded child and solved its mate after the interrupted restore.");
                foreach (var field in receipt.Where(field => field.Value is not null && field.Key is not ("ok" or "summary")))
                    recoveredResult = recoveredResult.WithField(field.Key, field.Value!.DeepClone());
                return changes.Finish(running.Id, stage, "recovered", undoAvailable: false,
                    WithBackupDirectory(recoveredResult, running.Id)).ToResult();
            }
            return changes.Finish(running.Id, stage, part.PriorChangeId is null ? "ok" : "restored",
                canUndo, canUndo ? WithUndoRoute(result, running.Id) : WithBackupDirectory(result, running.Id)).ToResult();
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
            // A linked service inverse is terminal and does not advertise redo.
            var canUndo = running.PreviousOutput?.ServiceOpenStep is null;
            var report = WithPackage(canUndo ? WithUndoRoute(result, running.Id) : WithBackupDirectory(result, running.Id), running.Provenance);
            return changes.Finish(running.Id, stage, report.Error?.ToWire() ?? (running.PreviousOutput is null ? "ok" : "restored"),
                undoAvailable: canUndo, report).ToResult();
        }
        return Finish(running, stage, result);
    }

    private ToolResult FinishSplit(RunningWrite running, ChangeStage stage, ToolResult result)
    {
        if (stage == ChangeStage.Backup)
            return Finish(running, stage, result.Ok
                ? ToolResult.Failure(ErrorCode.VerifyIncomplete, "The split executor did not acknowledge the act boundary.") : result);
        if (stage == ChangeStage.Acting)
            return changes.Advance(running.Id, stage, ChangeStage.NeedsRecovery, interruption: result).ToResult();

        var receipt = result.ToJson();
        try
        {
            var durable = changes.Find(running.Id) ?? throw new IOException("The recorded configuration split disappeared.");
            if (result.Ok && stage == ChangeStage.Verifying && running.Boundary?.PlanSha256 == ReceiptText(receipt, "planHash"))
            {
                _ = SplitRestoreScope(durable, running.Instance, receipt);
                return changes.Finish(running.Id, stage, running.SplitRestore is null ? "ok" : "restored",
                    undoAvailable: true, WithUndoRoute(result, running.Id)).ToResult();
            }
        }
        catch (Exception error) when (error is ArgumentException or JsonException or InvalidOperationException)
        {
            result = ToolResult.Failure(ErrorCode.VerifyIncomplete, error.Message).WithField("observed", receipt);
        }
        var failure = result.Ok
            ? ToolResult.Failure(ErrorCode.VerifyIncomplete, "The split receipt did not verify all approved outputs.").WithField("observed", receipt)
            : result;
        var canUndo = stage == ChangeStage.Verifying && HasSplitRecoveryManifest(running.Id);
        return changes.Finish(running.Id, stage, "verify_incomplete", undoAvailable: canUndo,
            canUndo ? WithUndoRoute(failure, running.Id) : WithBackupDirectory(failure, running.Id)).ToResult();
    }

    private bool HasSplitRecoveryManifest(string id) => File.Exists(Path.Combine(backupsDirectory, id, "files.json"));

    private static bool HasSplitApproval(ChangeRecord change) => change.Approval is { ValueKind: JsonValueKind.Object } approval &&
        (approval.TryGetProperty(ConfigurationSplitWriteRequest.ApprovalField, out _) ||
         approval.TryGetProperty(ConfigurationSplitRestoreRequest.ApprovalField, out _));

    private static ConfigurationSplitRestoreScope SplitRestoreScope(ChangeRecord record, InstanceRef instance, JsonObject? directReceipt = null)
    {
        var approval = record.Approval ?? throw new ArgumentException("The split has no retained approval.");
        var receipt = directReceipt ?? record.Report ?? throw new ArgumentException("The split has no verified receipt.");
        if (ReceiptText(receipt, "stage") != "verified" || ReceiptText(receipt, "changeId") != record.Id ||
            receipt["outputIdentity"]?.Deserialize<WriteFileIdentity>(JsonSerializerOptions.Web) is not { } identity)
            throw new ArgumentException("The split receipt does not establish its directory.");
        var recordedInstance = new InstanceRef(record.Instance.Pid, record.Instance.Started);
        var origin = SplitRecoveryScope(record, recordedInstance);
        if (ReceiptText(receipt, "planHash") != origin.PlanHash || ReceiptText(receipt, "outputFolder") != origin.OutputFolder ||
            (origin.KnownOutput is { } expected && expected != identity) || identity.Volume != origin.OutputParent.Volume ||
            !MatchesItemPaths(receipt, record.Id, origin.Leaves.Select(leaf => Path.Combine(origin.OutputFolder, leaf)), "published") ||
            receipt["items"] is not JsonArray observed)
            throw new ArgumentException("The split receipt does not match the approved paths and plan.");
        var earlier = approval.TryGetProperty(ConfigurationSplitRestoreRequest.ApprovalField, out _)
            ? ConfigurationSplitRestoreRequest.Parse(approval).Plan : null;
        var publication = earlier is null ? ConfigurationSplitWriteRequest.Parse(approval).Plan : null;
        if (publication is { Package: var package } &&
            (ReceiptText(receipt, "packageVersion") != package.PackageVersion ||
             ReceiptText(receipt, "packageManifestSha256") != package.ManifestSha256 ||
             ReceiptText(receipt, "scriptSha256") != package.ScriptSha256))
            throw new ArgumentException("The split receipt does not match the approved package bytes.");
        if (publication?.OpenMaster is { } master &&
            (receipt["masterOpen"]?.GetValue<bool>() != true ||
             ReceiptText(receipt, "masterSha256") != publication.Master.Sha256 ||
             ReceiptText(receipt, "masterLiveSha256") != master.ContentSha256 ||
             ReceiptText(receipt, "masterActiveConfiguration") != master.ActiveConfiguration ||
             receipt["masterDirty"]?.GetValue<bool>() != master.Dirty ||
             !PathIdentity.Comparer.Equals(ReceiptText(receipt, "masterLiveArchive"),
                 Path.Combine(ReceiptText(receipt, "backupDir") ?? "", "open-master-capture.SLDPRT"))))
            throw new ArgumentException("The publication did not verify the approved open master and its live archive.");
        var items = new List<ConfigurationSplitRestoreItem>();
        for (var i = 0; i < observed.Count; i++)
        {
            var node = (JsonObject)observed[i]!;
            var original = node["original"]?.Deserialize<WriteFileState>(JsonSerializerOptions.Web);
            var staged = node["staged"]?.Deserialize<WriteFileState>(JsonSerializerOptions.Web);
            var expectedArchive = earlier?.Items[i].Archive;
            if (ReceiptText(node, "destination") != Path.Combine(origin.OutputFolder, origin.Leaves[i]) ||
                original != earlier?.Items[i].Current ||
                (earlier is null ? staged is null : staged?.Sha256 != expectedArchive?.Sha256 || staged?.Length != expectedArchive?.Length) ||
                (staged ?? original)?.Identity.Volume != identity.Volume ||
                publication is not null && (ReceiptText(node, "configuration") != publication.Outputs[i].Configuration ||
                    !IsSha256(ReceiptText(node, "contentSha256")) || staged?.Identity == publication.Master.Identity))
                throw new ArgumentException("A configuration state did not match the approved inverse.");
            items.Add(new(origin.Leaves[i], staged, original));
        }
        if (items.Select(item => (item.Current ?? item.Archive)!.Identity).Distinct().Count() != items.Count)
            throw new ArgumentException("The split receipt contains aliased files.");
        var scope = new ConfigurationSplitRestoreScope(instance, record.Id, origin.PlanHash, origin.OutputFolder, identity, origin.OutputParent, items);
        return ConfigurationSplitRestoreScope.Parse(scope.ToPayload());
    }

    private static ConfigurationSplitRecovery SplitRecoveryScope(ChangeRecord record, InstanceRef attached)
    {
        var approval = record.Approval ?? throw new ArgumentException("The split has no retained approval.");
        var originalInstance = new InstanceRef(record.Instance.Pid, record.Instance.Started);
        ConfigurationSplitRecovery scope;
        if (approval.TryGetProperty(ConfigurationSplitWriteRequest.ApprovalField, out _))
        {
            var request = ConfigurationSplitWriteRequest.Parse(approval);
            if (request.ChangeId != record.Id || request.OwnerSessionId != record.Owner.SessionId || request.Plan.Instance != originalInstance)
                throw new ArgumentException("The split approval belongs to a different change or process.");
            var plan = request.Plan;
            scope = new(record.Id, request.PlanHash, attached,
                Path.Combine(plan.Scope.OutputFolder, Path.GetFileNameWithoutExtension(plan.Scope.Master)), plan.OutputParent, null,
                plan.Outputs.Select(row => row.Leaf).ToArray());
        }
        else
        {
            var request = ConfigurationSplitRestoreRequest.Parse(approval);
            if (request.ChangeId != record.Id || request.OwnerSessionId != record.Owner.SessionId || request.Plan.Instance != originalInstance)
                throw new ArgumentException("The split restore approval belongs to a different change or process.");
            var plan = request.Plan;
            scope = new(record.Id, request.PlanHash, attached, plan.OutputFolder, plan.OutputParent, plan.OutputIdentity,
                plan.Items.Select(row => row.Leaf).ToArray(), plan.Items);
        }
        return ConfigurationSplitRecovery.Parse(scope.ToPayload());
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
        var untitled = scope.Direction is FirstSaveDirection.RestoreUntitled or FirstSaveDirection.ResumeUntitled;
        var expectedPath = untitled ? "" : scope.Edit.Destination;
        if (!result.Ok || stage != ChangeStage.Verifying || ReceiptText(report, "stage") != "verified" ||
            ReceiptText(report, "changeId") != running.Id || ReceiptText(report, "planHash") != running.Boundary?.PlanSha256 ||
            !PathIdentity.Comparer.Equals(ReceiptText(report, "path"), expectedPath) ||
            !PathIdentity.Comparer.Equals(ReceiptText(report, "destination"), scope.Edit.Destination) ||
            !IsSha256(ReceiptText(report, "manifestSha256")) ||
            !Guid.TryParse(ReceiptText(report, "lease"), out var lease) || lease == Guid.Empty ||
            (scope.Edit.Overwrite && (!IsSha256(ReceiptText(report, "priorDestinationSha256")) ||
                !PathIdentity.Comparer.Equals(ReceiptText(report, "priorDestinationArchive"),
                    Path.Combine(backupsDirectory, running.Id, "prior-destination-backup.SLDPRT")) ||
                !PathIdentity.Comparer.Equals(ReceiptText(report, "priorDestinationLocation"),
                    untitled ? scope.Edit.Destination :
                    Path.Combine(backupsDirectory, running.Id, "prior-destination-escrow.SLDPRT")))) ||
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
        if (scope.Resume is { } released)
            report = report.WithField("expectedInterruptedEscrow",
                JsonValue.Create(Path.Combine(backupsDirectory, released.InterruptedChangeId, "saved-escrow.SLDPRT"))!);
        if (scope.Edit.Overwrite)
        {
            var group = scope.Direction is FirstSaveDirection.RestoreUntitled or FirstSaveDirection.ResumeUntitled ? scope.PriorChangeId! : id;
            report = report
                .WithField("expectedPriorDestinationArchive", JsonValue.Create(Path.Combine(backupsDirectory, id, "prior-destination-backup.SLDPRT"))!)
                .WithField("expectedPriorDestinationEscrow", JsonValue.Create(Path.Combine(backupsDirectory, group, "prior-destination-escrow.SLDPRT"))!)
                .WithField("expectedFirstSaveIntent", JsonValue.Create(Path.Combine(backupsDirectory, id, "first-save-intent.json"))!);
            if (scope.Direction == FirstSaveDirection.Save)
                report = report.WithField("expectedParkedFirstSaveReservation",
                    JsonValue.Create(Path.Combine(backupsDirectory, id, "uncommitted-first-save-reservation.SLDPRT"))!);
        }
        if (stage == ChangeStage.Acting && scope.Edit.Overwrite && result.ToJson()["findings"] is JsonArray findings)
        {
            if (scope.Direction == FirstSaveDirection.RestoreUntitled &&
                Finding("firstSaveResumeRelease") is { } digest && IsSha256(digest))
            {
                report = report.WithField("resumeReleaseSha256", JsonValue.Create(digest)!);
                return changes.Finish(id, stage, "partial", undoAvailable: true, WithUndoRoute(report, id)).ToResult();
            }
            if (scope.Direction == FirstSaveDirection.Save &&
                Finding("firstSaveResumeSaved")?.Split(' ') is [var token, var seal] &&
                Guid.TryParseExact(token, "D", out var lease) && lease != Guid.Empty && IsSha256(seal))
            {
                report = report.WithField("lease", JsonValue.Create(lease)!)
                    .WithField("manifestSha256", JsonValue.Create(seal)!);
                return changes.Finish(id, stage, "partial", undoAvailable: true, WithUndoRoute(report, id)).ToResult();
            }

            string? Finding(string kind) =>
                findings.OfType<JsonObject>().Where(item => (string?)item["kind"] == kind)
                    .Take(2).ToArray() is [var found] ? (string?)found["detail"] : null;
        }
        return FinishInterruptedCreatedPart(id, stage, report);
    }

    private ToolResult FinishInterruptedCreatedPart(string id, ChangeStage stage, ToolResult result) =>
        changes.Finish(id, stage, result.Error == ErrorCode.SwLost ? "sw_lost" : "partial",
            undoAvailable: false, WithBackupDirectory(result, id)).ToResult();

    private ToolResult FinishPairedStandalone(RunningWrite running, PairedStandaloneWritePlan plan,
        ChangeStage stage, ToolResult result)
    {
        if (stage == ChangeStage.Backup)
            return Finish(running, stage, result.Ok
                ? ToolResult.Failure(ErrorCode.VerifyIncomplete, "The paired executor did not acknowledge the act boundary.")
                : result);
        var receipt = result.ToJson();
        if (result.Ok && stage == ChangeStage.Verifying && running.Boundary?.PlanSha256 is { } planned &&
            VerifiedPairedReceipt(running.Id, planned, plan, receipt))
        {
            var undo = receipt["automaticUndo"] is JsonValue undoFlag && undoFlag.TryGetValue<bool>(out var allowed) && allowed;
            return changes.Finish(running.Id, stage, running.Paired?.PriorChangeId is null ? "ok" : "restored",
                undo, undo ? WithUndoRoute(result, running.Id) : WithBackupDirectory(result, running.Id)).ToResult();
        }
        if (stage == ChangeStage.Verifying && ReceiptText(receipt, "stage") == "compensated" &&
            ReceiptText(receipt, "changeId") == running.Id && ReceiptText(receipt, "planHash") == running.Boundary?.PlanSha256 &&
            MatchesPairedItems(plan, receipt, compensated: true))
            return changes.Finish(running.Id, stage, "restored", undoAvailable: false,
                WithBackupDirectory(ToolResult.Failure(ErrorCode.VerifyFailed, "The paired operation stopped and its applied changes were restored.")
                    .WithField("observation", receipt), running.Id)).ToResult();
        return FinishInterruptedPaired(running.Id, stage, plan.Scope, result.Ok
            ? ToolResult.Failure(ErrorCode.VerifyIncomplete, "The paired operation did not verify both exact parts. Both archives were retained.")
                .WithField("observation", receipt)
            : result);
    }

    private static bool VerifiedPairedReceipt(string id, string planHash, PairedStandaloneWritePlan plan, JsonObject receipt) =>
        ReceiptText(receipt, "stage") == "verified" && ReceiptText(receipt, "changeId") == id &&
        ReceiptText(receipt, "planHash") == planHash && IsSha256(ReceiptText(receipt, "manifestSha256")) &&
        MatchesPairedItems(plan, receipt, compensated: false);

    private static bool MatchesPairedItems(PairedStandaloneWritePlan plan, JsonObject receipt, bool compensated)
    {
        if (receipt["items"] is not JsonArray { Count: 2 } items)
            return false;
        for (var index = 0; index < items.Count; index++)
        {
            var approved = index == 0 ? plan.Scope.Edit.First : plan.Scope.Edit.Second;
            var before = plan.Current[index];
            var desired = plan.Desired?[index];
            var expectedLength = compensated ? before.Metres : desired?.Metres ?? approved.Metres;
            var expectedDirty = compensated ? before.Dirty : desired?.Dirty ?? true;
            var expectedDigest = compensated ? before.ContentSha256 : desired?.ContentSha256;
            if (items[index] is not JsonObject item || ReceiptText(item, "path") != approved.Target ||
                item["disk"]?.Deserialize<WriteFileState>(JsonSerializerOptions.Web) != before.Disk ||
                item["orientedBodyVerified"] is not JsonValue body || !body.TryGetValue<bool>(out var verified) || !verified ||
                item["model"] is not JsonObject model || !IsSha256(ReceiptText(model, "contentSha256")) ||
                (expectedDigest is not null && ReceiptText(model, "contentSha256") != expectedDigest) ||
                model["dirty"] is not JsonValue dirty || !dirty.TryGetValue<bool>(out var savedFlag) || savedFlag != expectedDirty ||
                model["metres"] is not JsonValue length || !length.TryGetValue<double>(out var value) ||
                !double.IsFinite(value) || Math.Abs(value - expectedLength) > 1e-10)
                return false;
        }
        return true;
    }

    private static bool HasPairedApproval(ChangeRecord change) => change.Approval is { ValueKind: JsonValueKind.Object } approval &&
        approval.TryGetProperty(PairedStandaloneWriteRequest.ApprovalField, out _);

    private string? RetainedPairedPrefix(ChangeRecord prior, InstanceRef instance)
    {
        if (prior.Outcome != "partial" || prior.ReportError is not (ErrorCode.QueryFailed or ErrorCode.BridgeRestarted) ||
            !HasPairedApproval(prior) ||
            !prior.Stages.Any(step => step.Stage == ChangeStage.Acting) ||
            prior.Stages.Any(step => step.Stage == ChangeStage.Verifying) ||
            PairedStandaloneWriteRequest.Parse(prior.Approval!.Value) is not { Plan.Scope.PriorChangeId: null } approved ||
            approved.ChangeId != prior.Id || approved.OwnerSessionId != prior.Owner.SessionId ||
            approved.Plan.Scope.Instance != instance ||
            PairedInterruption.Read(Path.Combine(backupsDirectory, prior.Id), approved) is not { } proof ||
            !PairedInterruption.HasVerifiedFirstMemberOnly(proof) ||
            prior.Report is not { } report ||
            ReceiptText(report, "retainedManifestSha256") != ReceiptText(proof, "manifestSha256"))
            return null;
        return ReceiptText(proof, "manifestSha256");
    }

    private ToolResult FinishInterruptedPaired(string id, ChangeStage stage, PairedStandaloneScope scope, ToolResult result)
    {
        var processExited = isRunning(scope.Instance.Pid, scope.Instance.Start) == false;
        var lost = processExited || result.Error == ErrorCode.SwLost;
        var interruptedVerification = !lost && stage == ChangeStage.Verifying && result.Error != ErrorCode.VerifyFailed;
        if (processExited && result.Error != ErrorCode.SwLost)
            result = ToolResult.Failure(ErrorCode.SwLost, "The original SolidWorks process exited before the paired edit could be verified.")
                .WithField("interruption", result.ToJson());
        else if (interruptedVerification && result.Error != ErrorCode.VerifyIncomplete)
            result = ToolResult.Failure(ErrorCode.VerifyIncomplete,
                    "The paired act ended before verification could finish. Both native archive groups were retained.")
                .WithField("interruption", result.ToJson());

        var directory = Path.Combine(backupsDirectory, id);
        var approved = changes.Find(id)?.Approval is { } approval ? PairedStandaloneWriteRequest.Parse(approval) : null;
        var progress = approved is not null ? PairedInterruption.Read(directory, approved) : null;
        var members = progress?["members"] as JsonArray;
        var items = new JsonArray();
        for (var index = 0; index < 2; index++)
        {
            var target = index == 0 ? scope.Edit.First.Target : scope.Edit.Second.Target;
            var member = members?[index];
            var number = index + 1;
            items.Add(new JsonObject
            {
                ["target"] = target,
                ["documentOutcome"] = lost ? "solidworks_lost" : "unobserved",
                ["diskOutcome"] = "unobserved",
                ["lastVerifiedEndpoint"] = member?["lastVerified"]?.DeepClone(),
                ["lastVerifiedModel"] = member?["model"]?.DeepClone(),
                ["lastVerifiedDisk"] = member is not null && approved is not null
                    ? JsonSerializer.SerializeToNode(approved.Plan.Current[index].Disk, JsonSerializerOptions.Web) : null,
                ["attemptedBeforeInterruption"] = member?["attempted"]?.DeepClone(),
                ["inFlightAtLastCheckpoint"] = member?["inFlight"]?.DeepClone(),
                ["savedBackup"] = RetainedLoadedArchive(id, $"part-{number}-saved.SLDPRT"),
                ["liveBackup"] = RetainedLoadedArchive(id, $"part-{number}-live.SLDPRT"),
                ["expectedBackup"] = RetainedLoadedArchive(id, $"part-{number}-expected.SLDPRT"),
            });
        }
        var body = WithBackupDirectory(result, id).ToJson();
        body["items"] = items;
        if (progress is not null)
        {
            body["lastCheckpointPhase"] = progress["phase"]!.DeepClone();
            body["retainedManifestSha256"] = progress["manifestSha256"]!.DeepClone();
        }
        var outcome = lost ? "sw_lost" : interruptedVerification ? "verify_incomplete" : "partial";
        return changes.Finish(id, stage, outcome, undoAvailable: false, ToolResult.FromPersisted(body, result.Error)).ToResult();
    }

    private ToolResult FinishInterruptedLive(string id, ChangeStage stage, LivePartWriteScope scope, ToolResult result)
    {
        if (result.Error == ErrorCode.BridgeRestarted && isRunning(scope.Instance.Pid, scope.Instance.Start) == false)
            result = ToolResult.Failure(ErrorCode.SwLost,
                    "The original SolidWorks process exited before the live operation could be verified.")
                .WithField("interruption", result.ToJson());
        var lost = result.Error == ErrorCode.SwLost;
        var verificationInterrupted = !lost && scope.PriorChangeId is null && stage == ChangeStage.Verifying &&
            result.Error != ErrorCode.VerifyFailed;
        if (verificationInterrupted && result.Error != ErrorCode.VerifyIncomplete)
            result = ToolResult.Failure(ErrorCode.VerifyIncomplete,
                    "The act ended, but verification was interrupted. The live and disk archives were retained.")
                .WithField("interruption", result.ToJson());
        var body = result.ToJson();
        var compensated = scope.PriorChangeId is not null && body["findings"] is JsonArray findings &&
            findings.OfType<JsonObject>().Any(finding => ReceiptText(finding, "kind") == "restoreCompensated");
        body["items"] = new JsonArray(new JsonObject
        {
            ["target"] = scope.Edit.Target,
            ["diskOutcome"] = compensated ? "put_back" : "unobserved",
            ["documentOutcome"] = lost ? "solidworks_lost" : compensated ? "prior_live_state_restored" : "unobserved",
        });
        body["backupDir"] = Path.Combine(backupsDirectory, id);
        body["liveBackup"] = Path.Combine(backupsDirectory, id, "live-baseline.SLDPRT");
        body["diskBackup"] = Path.Combine(backupsDirectory, id, "backup.SLDPRT");
        var report = ToolResult.FromPersisted(body, result.Error);
        if (RetainedLoadedArchive(id, "loaded-child-intent.json") is { } intent)
        {
            report = WithLoadedParentArchives(report, id, ".SLDASM", retained: true)
                .WithField("loadedBackupIntent", JsonValue.Create(intent));
            if (RetainedLoadedArchive(id, "sibling-saved.SLDPRT") is { } saved)
                report = report.WithField("siblingSavedBackup", JsonValue.Create(saved));
            if (RetainedLoadedArchive(id, "sibling-live.SLDPRT") is { } live)
                report = report.WithField("siblingLiveBackup", JsonValue.Create(live));
        }
        var outcome = lost ? "sw_lost" : verificationInterrupted ? "verify_incomplete" : "partial";
        if (!lost && !compensated && result.Error == ErrorCode.Cancelled && stage == ChangeStage.Acting &&
            scope.PriorLoadedParent is not null && scope.LoadedReleaseHash is null &&
            ReadLoadedReleaseCheckpoint(id) is { } release)
        {
            report = report.WithField("manifestSha256", JsonValue.Create(release.Proof.ManifestSha256))
                .WithField("loadedReleaseSha256", JsonValue.Create(release.Hash))
                .WithField("recoveryRequires", JsonValue.Create("Use sw_undo_change with this change ID to request fresh verification and confirmation of the exact interrupted read-only child and split mate."));
            return changes.Finish(id, stage, outcome, undoAvailable: false, report).ToResult();
        }
        if (!lost && stage == ChangeStage.Acting && scope is { PriorChangeId: null, Edit.SaveToCurrentPath: false, OpenUpgrade: null } &&
            changes.Find(id)?.Approval is { } approval &&
            LivePartWriteRequest.Parse(approval) is { Plan.LoadedParent: null } approved && approved.ChangeId == id &&
            TryInterruptedLiveManifestHash(approved) is { } seal)
        {
            report = report.WithField("manifestSha256", JsonValue.Create(seal)!)
                .WithField("recoveryRequires", JsonValue.Create("Freshly observed exact standalone result and original saved file, followed by confirmation.")!);
            return changes.Finish(id, stage, outcome, undoAvailable: true, WithUndoRoute(report, id)).ToResult();
        }
        return changes.Finish(id, stage, outcome, undoAvailable: false, report).ToResult();
    }

    private bool VerifiedLoadedParent(JsonObject receipt, LivePartLoadedParent parent, string id)
    {
        if (!PathIdentity.Comparer.Equals(ReceiptText(receipt, "parent"), parent.Path) ||
            !PathIdentity.Comparer.Equals(ReceiptText(receipt, "sibling"), parent.SiblingPath) ||
            ReceiptText(receipt, "parentDiskSha256") != parent.Disk.Sha256 ||
            ReceiptText(receipt, "siblingDiskSha256") != parent.SiblingDisk.Sha256 ||
            receipt["parentSaveFlagBefore"] is not JsonValue prior || !prior.TryGetValue<bool>(out var dirtyBefore) ||
            dirtyBefore == parent.SaveFlagClear ||
            receipt["parentSaveFlag"] is not JsonValue flag || !flag.TryGetValue<bool>(out var dirty) || !dirty ||
            receipt["parentStampBefore"] is not JsonValue before || !before.TryGetValue<int>(out var start) || start != parent.Stamp ||
            receipt["parentStampAfter"] is not JsonValue after || !after.TryGetValue<int>(out var end) ||
            receipt["parentSolveStampDelta"] is not JsonValue delta || !delta.TryGetValue<int>(out var expected) ||
            expected < 0 || (long)start + expected != end ||
            ReceiptText(receipt, "parentSolveProof") is not { } path ||
            !PathIdentity.Comparer.Equals(Path.GetDirectoryName(path), Path.Combine(backupsDirectory, id)) ||
            !Path.GetFileName(path).StartsWith("private-proof-", StringComparison.Ordinal))
            return false;
        return parent.SaveFlagClear
            ? receipt["dirtiedReferencing"] is JsonArray affected && affected is [JsonValue changed] &&
                changed.TryGetValue<string>(out var changedPath) &&
                PathIdentity.Comparer.Equals(changedPath, parent.Path)
            : receipt["dirtiedReferencing"] is null;
    }

    private string? RetainedLoadedRelease(ChangeRecord prior, InstanceRef instance)
    {
        if (prior.Outcome != "partial" || prior.ReportError != ErrorCode.Cancelled ||
            prior.Instance != new ChangeInstance(instance.Pid, instance.Start) ||
            !HasLiveApproval(prior) || prior.Report is not { } report ||
            ReceiptText(report, "loadedReleaseSha256") is not { } hash ||
            !prior.Stages.Any(step => step.Stage == ChangeStage.Acting) ||
            prior.Stages.Any(step => step.Stage == ChangeStage.Verifying) ||
            ReadLoadedReleaseCheckpoint(prior.Id) is not { } current || current.Hash != hash ||
            ReceiptText(report, "manifestSha256") != current.Proof.ManifestSha256)
            return null;
        return hash;
    }

    private (LoadedChildReleaseCheckpoint Proof, string Hash)? ReadLoadedReleaseCheckpoint(string id)
    {
        try
        {
            if (changes.Find(id)?.Approval is not { } approval)
                return null;
            var request = LivePartWriteRequest.Parse(approval);
            if (request.ChangeId != id || request.Plan.LoadedParent is null ||
                isRunning(request.Plan.Scope.Instance.Pid, request.Plan.Scope.Instance.Start) == false)
                return null;
            var directory = Path.Combine(backupsDirectory, id);
            var body = Read(Path.Combine(directory, LoadedChildReleaseCheckpoint.Leaf), 16_384);
            var proof = LoadedChildReleaseCheckpoint.Parse(body, request);
            if (proof.IntentSha256 != Hash(Read(Path.Combine(directory, "loaded-child-intent.json"), 32_768)) ||
                proof.ManifestSha256 != Hash(Read(Path.Combine(directory, "live-part-manifest.json"), 32_768)))
                return null;
            return (proof, Hash(body));
        }
        catch (Exception error) when (IsLedgerFailure(error))
        {
            return null;
        }

        static string Hash(byte[] body) => Convert.ToHexString(SHA256.HashData(body));

        static byte[] Read(string path, int maximum)
        {
            using var file = File.OpenRead(path);
            if (file.Length is <= 0 || file.Length > maximum)
                throw new IOException("The retained loaded release record length is invalid.");
            var bytes = new byte[(int)file.Length];
            file.ReadExactly(bytes);
            return bytes;
        }
    }

    private string? TryInterruptedLiveManifestHash(LivePartWriteRequest approved)
    {
        try
        {
            using var manifest = File.OpenRead(Path.Combine(backupsDirectory, approved.ChangeId, "live-part-manifest.json"));
            if (manifest.Length is <= 0 or > 32768)
                return null;
            var bytes = new byte[(int)manifest.Length];
            manifest.ReadExactly(bytes);
            var body = JsonNode.Parse(bytes);
            return body is JsonObject receipt && ReceiptText(receipt, "changeId") == approved.ChangeId &&
                ReceiptText(receipt, "planHash") == approved.PlanHash &&
                PathIdentity.Comparer.Equals(ReceiptText(receipt, "target"), approved.Plan.Scope.Edit.Target) &&
                ReceiptText(receipt, "expectedResultDiskSha256") == approved.Plan.Disk.Sha256 &&
                IsSha256(ReceiptText(receipt, "expectedResultSha256")) &&
                receipt["expectedResultDirty"] is JsonValue dirty && dirty.TryGetValue<bool>(out var value) && value
                ? Convert.ToHexString(SHA256.HashData(bytes)) : null;
        }
        catch (Exception error) when (IsLedgerFailure(error))
        {
            return null;
        }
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
        running.Agent is not null || running.Cleanup is not null
            ? FinishScopedAct(running, stage, report)
            : changes.Finish(running.Id, stage, report.Error?.ToWire() ?? "ok", undoAvailable: false, WithPackage(report, running.Provenance)).ToResult();

    internal static ToolResult WithOpenUpgradePackage(ToolResult result, OpenPartVersionUpgrade package)
    {
        var body = result.ToJson();
        body["scriptId"] = UpgradeTargetInspection.ScriptId;
        body["packageVersion"] = package.PackageVersion;
        body["packageManifestSha256"] = package.ManifestSha256;
        body["packageScriptSha256"] = package.ScriptSha256;
        return ToolResult.FromPersisted(body, result.Error);
    }

    private static bool VerifiedOpenVersionInspection(JsonObject observed, string target, bool dryRun) =>
        observed["openTarget"] is JsonValue open && open.TryGetValue<bool>(out var isOpen) && isOpen &&
        PathIdentity.Comparer.Equals(ReceiptText(observed, "target"), target) &&
        observed["dryRun"] is JsonValue dry && dry.TryGetValue<bool>(out var planned) && planned == dryRun &&
        observed["skipped"] is JsonValue skip && skip.TryGetValue<bool>(out var skipped) && (dryRun || skipped) &&
        observed["savedVersion"] is JsonValue saved && saved.TryGetValue<int>(out var savedVersion) && savedVersion > 0 &&
        observed["writerVersion"] is JsonValue writer && writer.TryGetValue<int>(out var writerVersion) &&
        savedVersion <= writerVersion && skipped == (savedVersion == writerVersion) &&
        IsSha256(ReceiptText(observed, "savedSha256"));

    internal static bool VerifiedOpenUpgrade(JsonObject receipt, OpenPartVersionUpgrade package, LivePartWritePlan? plan) =>
        plan?.DiskVersion is { } before &&
        receipt["beforeSavedVersion"] is JsonValue prior && prior.TryGetValue<int>(out var oldVersion) && oldVersion == before.Saved &&
        receipt["savedVersion"] is JsonValue saved && saved.TryGetValue<int>(out var savedVersion) &&
        savedVersion == (plan.RestoreSavedVersion ?? before.Latest) &&
        receipt["writerVersion"] is JsonValue writer && writer.TryGetValue<int>(out var writerVersion) && writerVersion == before.Latest &&
        ReceiptText(receipt, "packageVersion") == package.PackageVersion &&
        ReceiptText(receipt, "packageManifestSha256") == package.ManifestSha256 &&
        ReceiptText(receipt, "packageScriptSha256") == package.ScriptSha256;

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

    // This reads persisted service provenance to decide whether an interrupted inverse can be offered again.
    private static bool HasServiceStepProvenance(ChangeRecord record) =>
        record.Tool is (SnippetRequest.Tool or UndoTool) && record.Approval is { ValueKind: JsonValueKind.Object } approval &&
        approval.TryGetProperty("plan", out var plan) && plan.ValueKind == JsonValueKind.Object &&
        plan.TryGetProperty("serviceOpenStep", out var service) && service.ValueKind == JsonValueKind.Object;

    // The untyped Debug probe approvals of 2026-11-21 ran only on this revision (docs/spikes/phaseE-service-step.md).
    private const string LegacyProbeRevision = "34.1.1";

    // Probe receipts created before typed provenance remain recoverable only on their original explicitly opted-in process.
    private WriteRecoveryRequest BindLegacyServiceProbe(ApprovedStepOutput target, ChangeRecord record, SupervisorSnapshot supervisor)
    {
        var request = target.Request;
        if (request.ServiceOpenStep is null && target.OpenSource && record.Owner.ServiceJobId is { } job &&
            openStepProbeTarget == request.Instance && record.Instance == new ChangeInstance(request.Instance.Pid, request.Instance.Start) &&
            supervisor.Connection?.Revision == LegacyProbeRevision &&
            StepRevisionQualification.AllowsCapability(supervisor.Connection?.Revision, StepRevisionQualification.ServiceOpenStep) && StepRevisionQualification.AllowsLegacyProbe)
            // Reconstruct the historical probe provenance only on its revision, after the attachment passes the service policy.
            return request with { ServiceOpenStep = new(job, LegacyProbeRevision) };
        return request;
    }

    private bool HasRecoveryCapability(SupervisorSnapshot supervisor, InstanceRef instance, string generation,
        ChangeRecord record)
    {
        if (UsesAgentFileRestore(record))
            return HasAgentFileCapability(supervisor, instance, generation, WriteCapabilities.ClosedStepRecovery);
        // A typed service change recovers only through its authenticated original change chain.
        if (!HasServiceStepProvenance(record))
            return HasCapability(supervisor, instance, generation, WriteCapabilities.ClosedStepRecovery);
        if (!HasCapability(supervisor, instance, generation, WriteCapabilities.ClosedStepRecovery, serviceOpenStep: true))
            return false;
        try
        {
            return ServiceStepRecovery(record, instance, supervisor) is not null;
        }
        catch (Exception error) when (IsLedgerFailure(error) || error is ArgumentException)
        {
            _ = PersistenceFailure(error, record.Id);
            return false;
        }
    }

    private (ServiceOpenStepProvenance Origin, string? RestoreOf)? ServiceStepRecovery(ChangeRecord record,
        InstanceRef instance, SupervisorSnapshot supervisor)
    {
        if (!StepRevisionQualification.AllowsCapability(supervisor.Connection?.Revision, StepRevisionQualification.ServiceOpenStep) ||
            record.Instance != new ChangeInstance(instance.Pid, instance.Start) || record.Approval is not { } approval)
            return null;
        if (record.Tool == SnippetRequest.Tool)
            return OriginalOrigin(record) is { } origin ? (origin, null) : null;
        if (record.Tool != UndoTool)
            return null;

        var legacy = StepRevisionQualification.AllowsLegacyProbe && openStepProbeTarget == instance;
        var restore = WriteRestoreRequest.Parse(approval);
        if (restore.ChangeId != record.Id || restore.OwnerSessionId != record.Owner.SessionId || restore.Plan.Instance != instance ||
            restore.Plan.Package is not null || restore.Plan.NativePart || restore.Plan.NativeOutput ||
            restore.Plan.NativeBatch is not null || restore.Plan.NativeClosure is not null || restore.Plan.OutputTree is null ||
            changes.Find(restore.Plan.PriorChangeId) is not { Stage: ChangeStage.Done } source ||
            !source.Stages.Any(step => step.Stage == ChangeStage.Verifying) || OriginalOrigin(source) is not { } linked)
            return null;
        var output = ApprovedOutput(source, instance).Request;
        if (restore.Plan.OutputFolder != output.OutputFolder || restore.Plan.OutputIdentity != output.OutputIdentity ||
            restore.Plan.FileName != output.FileName ||
            (restore.Plan.ServiceOpenStep != linked && !(legacy && restore.Plan.ServiceOpenStep is null)))
            return null;
        return (linked, source.Id);

        ServiceOpenStepProvenance? OriginalOrigin(ChangeRecord candidate)
        {
            if (candidate is not { Tool: SnippetRequest.Tool, Owner.ServiceJobId: { } owner, Approval: { } original } ||
                candidate.Instance != record.Instance)
                return null;
            var act = WriteActRequest.Parse(original);
            if (act.ChangeId != candidate.Id || act.OwnerSessionId != candidate.Owner.SessionId || act.Plan.Instance != instance ||
                act.Plan.LiveSourceToken is null || act.Plan.Package is not null || act.Plan.Code != ClosedStepPlan.SupportedCode)
                return null;
            // Historical probe approvals lacked a typed provenance record. Only the original profile can be reconstructed.
            var qualified = act.Plan.ServiceOpenStep;
            if (qualified is null && StepRevisionQualification.AllowsLegacyProbe && openStepProbeTarget == instance)
                qualified = new ServiceOpenStepProvenance(owner, LegacyProbeRevision);
            // The approval bound the exact process generation, so its recorded revision must be the attached one.
            return qualified is not null && qualified.JobId == owner && qualified.Revision == supervisor.Connection?.Revision &&
                qualified.Matches(act.ChangeId, act.OwnerSessionId)
                ? qualified : null;
        }
    }

    private static bool HasCapability(SupervisorSnapshot supervisor, InstanceRef instance, string? generation, string capability, bool serviceOpenStep = false) =>
        supervisor.Attached == instance && generation is not null && supervisor.WorkerGeneration == generation &&
        StepRevisionQualification.AllowsCapability(supervisor.Connection?.Revision, capability, serviceOpenStep) &&
        supervisor.State == BridgeState.Ready && !supervisor.SelectionPending &&
        supervisor.WriteCapabilities?.Contains(capability, StringComparer.Ordinal) == true;

    private static CreatedPartWriteScope? CreationScope(SupervisorSnapshot supervisor, InstanceRef instance, string? kind)
    {
        var qualifiedAssembly = kind == "assembly" &&
            HasCapability(supervisor, instance, supervisor.WorkerGeneration, CreatedPartWriteScope.QualifiedAssemblyCapability);
        var qualifiedPart = kind == "part" &&
            HasCapability(supervisor, instance, supervisor.WorkerGeneration, CreatedPartWriteScope.QualifiedPartCapability);
        var qualifiedDrawing = kind == "drawing" &&
            HasCapability(supervisor, instance, supervisor.WorkerGeneration, CreatedPartWriteScope.QualifiedDrawingCapability);
        var scope = new CreatedPartWriteScope(instance, Kind: kind == "part" ? null : kind,
            QualifiedAssembly: qualifiedAssembly, QualifiedPart: qualifiedPart, QualifiedDrawing: qualifiedDrawing);
        return HasCapability(supervisor, instance, supervisor.WorkerGeneration, scope.RequiredCapability) ? scope : null;
    }

    private static ToolResult CancelledByQuit(ToolResult lost, string message)
    {
        var body = lost.ToJson();
        body["error"]!["code"] = ErrorCode.Cancelled.ToWire();
        body["error"]!["message"] = message;
        body["summary"] = $"{ErrorCode.Cancelled.ToWire()}: {message}";
        return ToolResult.FromPersisted(body, ErrorCode.Cancelled);
    }

    private static ToolResult Cancelled() => ToolResult.Failure(ErrorCode.Cancelled, "The owner cancelled before the export ran.");

    private static ToolResult ExpiredSession() => ToolResult.Failure(ErrorCode.Cancelled, "The owning session expired before write admission.");

    // A change's preflight, act and recovery results are its evidence: the bridge reads them whole (issue #18). The client sees
    // only the report built from them, bounded in the change record and capped where it is answered.
    private Job SubmitChangeJob(string id, string stage, JobRequest request) => request.ResultReader == JobResultReader.Bridge
        ? slot.Scheduler.Submit(request with { CaptureOwnershipInventory = stage is "preflight" or "act" },
            job => changes.TrackQueueJob(id, slot.Id, stage, job))
        : throw new ArgumentException("A change's worker jobs are read by the bridge.", nameof(request));

    // The whole result, taken once: the job keeps only its bounded form for sw_change.
    private async Task<ToolResult> JobResultAsync(Job job)
    {
        while (!job.IsDone)
        {
            var changed = job.ChangedAsync();
            if (!job.IsDone)
                await changed.ConfigureAwait(false);
        }
        return slot.Scheduler.TakeResult(job);
    }

    private ToolResult Busy(HeldWrite change) => ToolResult.Failure(ErrorCode.WriteBusy, "Another change holds the write slot.")
        .WithField("busy", change.ToJson())
        .WithField(QueueJobReceipt.Field, QueueJobReceipt.ForRefusal(slot.Id.Value, ErrorCode.WriteBusy.ToWire(),
            QueueHolder.ForChange(change, slot.Scheduler.Running is { Request.Durable: { } durable } running &&
                durable.ChangeId == change.ChangeId ? running.Id.Value : null, time.GetUtcNow())));

    private static bool IsLedgerFailure(Exception error) => error is IOException or UnauthorizedAccessException or JsonException;

    private ToolResult PersistenceFailure(Exception error, string? id = null)
    {
        log.Event("changes.write_failed", $"{id}: {error.Message}");
        var result = ToolResult.Failure(ErrorCode.BridgeUnavailable, "The durable write state could not be accessed.");
        return id is null ? result : result.WithField("changeId", JsonValue.Create(id)!);
    }

    private sealed record ServiceWrite(JobId JobId, string ChangeId, ServiceJobAttribution Attribution, bool FixedOpenStep = false);

    private sealed record PreparedWrite(string Tool, JsonElement Payload, Guid Nonce, string PlanHash, WriteApproval? Display);
    private sealed record ApprovedStepOutput(WriteRecoveryRequest Request, PackagedFileProvenance? Package, bool OpenSource = false);

    private abstract record Submission(JsonElement Original);
    private sealed record OpenUpgradeSubmission(JsonElement Original, ResolvedPackagedFileWrite Package) : Submission(Original);
    private sealed record ExportSubmission(JsonElement Original, WritePreflightRequest Scope, ResolvedPackagedFileWrite? Package = null) : Submission(Original);
    private sealed record DocumentSubmission(JsonElement Original, DocumentWriteInspection Scope, LivePartDimensionEdit? Edit,
        UntitledPartFirstSave? FirstSave) : Submission(Original);
    private sealed record RestoreSubmission(JsonElement Original, string PriorChangeId) : Submission(Original);
    private sealed record PackageSubmission(JsonElement Original, PackageWriteBinding Binding, int TimeoutMinutes) : Submission(Original);
    private sealed record SplitSubmission(JsonElement Original, ResolvedConfigurationSplit Split) : Submission(Original);

    private sealed class RunningWrite(string id, Job job, AgentSession session, InstanceRef instance, WritePreflightRequest? export,
        WriteRecoveryRequest? previousOutput, PackageSubmission? package, ResolvedPackagedFileWrite? packagedExport,
        PackagedFileProvenance? provenance, JsonElement original, string? workerGeneration)
    {
        public string Id { get; } = id;
        public Job Job { get; set; } = job;
        public AgentSession Session { get; } = session;
        public ServiceWrite? Service { get; init; }
        public bool ServiceOpenStep { get; init; }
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
        public bool AgentFileRestore { get; init; }
        public AgentWriteRequest? Agent { get; init; }
        public AgentCleanupRequest? Cleanup { get; init; }
        public AgentDiskRestoreRequest? DiskRestore { get; init; }
        public AgentCleanupPlan? CleanupPlan { get; set; }
        public string? CheckpointRef { get; init; }
        public AgentWritePlan? AgentPlan { get; set; }
        public UnrestrictedSnippetRequest? Unrestricted { get; init; }
        public UnrestrictedSnippetPlan? UnrestrictedPlan { get; set; }
        /// <summary>The safety mode frozen at admission (SPEC/11 §5.2).</summary>
        public SafetyMode Mode { get; init; }
        /// <summary>Whether the bound plan reverts unsaved work in an open document, which every mode asks about (SPEC/11 §3, §6.2 item 4).</summary>
        public bool RevertsUnsaved { get; set; }
        /// <summary>The waivers Ask asks about in the override review before backup (SPEC/11 §8.2); null in Guarded and Auto.</summary>
        public ModeWaiver[]? AskWaivers { get; set; }
        /// <summary>The override gate's count of stricter mode changes when the change was admitted (SPEC/11 §5.2 item 5).</summary>
        public int AdmittedTightenings { get; init; }
        public string? Revision { get; init; }
        public int? AgentTimeoutMinutes { get; init; }
        public CancellationTokenSource Cancellation { get; } = new();
        public WriteBoundaryIdentity? Boundary { get; set; }
        public WriteNativeClosure? NativeClosure { get; set; }
        public WriteLoadedAssembly? LoadedAssembly { get; set; }
        public LivePartWriteScope? LivePart { get; init; }
        public PairedStandaloneScope? Paired { get; init; }
        public PairedStandaloneWritePlan? PairedPlan { get; set; }
        public LivePartWritePlan? OpenUpgradePlan { get; set; }
        public int? OpenUpgradeTimeoutMinutes { get; init; }
        public LivePartLoadedParent? LoadedChildParent { get; set; }
        public CreatedPartWriteScope? CreatedPart { get; init; }
        public FirstSaveWriteScope? FirstSave { get; init; }
        public ResolvedConfigurationSplit? Split { get; init; }
        public ConfigurationSplitRestoreScope? SplitRestore { get; set; }
        public ConfigurationSplitRecovery? SplitIncomplete { get; init; }
        public StudyCapturePreflightRequest? Capture { get; init; }
        public bool AuthorizeStudyVariants { get; init; }
        public Task<ToolResult> Completion { get; set; } = null!;
    }
}
