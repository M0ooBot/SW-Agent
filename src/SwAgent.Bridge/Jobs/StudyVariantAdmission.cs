using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Slots;
using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Worker;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Study;

namespace SwAgent.Bridge.Jobs;

internal delegate Task<ToolResult> StudyVariantExecutor(string captureManifest, string captureSha256,
    Func<InstanceSlot, InstanceRef, CancellationToken, Task<ToolResult>> dispatch, TimeSpan deadline, CancellationToken cancel);

/// <summary>Admits one privately authorized variant through the dedicated study lifecycle.</summary>
internal sealed class StudyVariantAdmission(ChangeHistory changes, ChangeHistory captureChanges, ClientJobLedger ledger,
    StudyVariantExecutor? execute, DataRoot data, IBridgeLog log, TimeProvider time,
    Func<int, DateTimeOffset, bool?> isRunning) : IAsyncDisposable
{
    private static readonly TimeSpan CadDeadline = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan RecoveryDelay = TimeSpan.FromMilliseconds(500);
    private readonly SemaphoreSlim _queue = new(1);
    private readonly Lock _stages = new();
    private volatile HeldWrite? _starting;

    internal UpdateAdmission? UpdateAdmission { get; set; }

    // A service client runs Guarded in every mode (SPEC/11 §5.2 item 6). The user approved the study variants when the capture was
    // confirmed in the tray, so the binding below records consent from the user.
    private static readonly ChangePolicy StudyVariantPolicy = ChangePolicy.Admitted(SafetyMode.Guarded) with { Consent = ChangePolicy.ConsentUser };

    public HeldWrite? Status => changes.SlotStatus ?? _starting;
    public event Action? StatusChanged;

    public async ValueTask DisposeAsync()
    {
        await ledger.DrainStudyAsync().ConfigureAwait(false);
        _queue.Dispose();
    }

    public void CancelFromTray()
    {
        if (Status?.Service?.BridgeJobId is { } key && JobId.TryParse(key, out var id))
            _ = ledger.CancelStudyFromTray(id);
    }

    public void Resume()
    {
        try
        {
            _ = changes.Active();
            ledger.ResumeStudy(RecoverAsync);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            log.Event("study.recoveryLedgerUnavailable", error.Message);
        }
    }

    public Task<ToolResult> RunAsync(ClientJobRequest client, StudyVariantInput input, JobId id, string changeId,
        CancellationToken cancel) => SerializeAsync(async () =>
    {
        if (!TryResolveCapture(client, input, out var capture))
            return ToolResult.Failure(ErrorCode.StaleChange,
                "This service and study need a verified capture that authorizes variants and matches the submitted fingerprint.");
        if (execute is null)
            return ToolResult.Failure(ErrorCode.BridgeUnavailable, "The private SolidWorks study executor is unavailable.");

        var owner = Owner(client, id);
        _starting = new HeldWrite(owner.SessionId, owner.Client, changeId, "starting", time.GetUtcNow(), owner.Service);
        StatusChanged?.Invoke();

        ToolResult? workerReply = null;
        var result = await InvokeAsync(execute, capture.Manifest, input.CaptureSha256, async (slot, instance, token) =>
        {
            if (!HasCapability(slot, instance, StudyVariantRequest.Capability))
                return ToolResult.Failure(ErrorCode.BridgeUnavailable, "The private worker cannot rebuild this native study profile.");
            token.ThrowIfCancellationRequested();
            var approval = new StudyVariantRequest(instance, input, capture.Manifest, capture.ManifestIdentity,
                capture.RunFolderIdentity, id, client.ServiceName, client.StudyId!, client.InitiatingSessionId);
            var payload = approval.ToPayload();
            _ = StudyVariantRequest.Parse(payload);
            if (!changes.TryAdmit(owner, new ChangeInstance(instance.Pid, instance.Start), ServiceProtocol.RebuildStudyVariant,
                "Rebuild and export the approved study variant", client.Input, out var record,
                    StudyVariantPolicy, changeId, queueSlot: slot.Id))
                return ToolResult.Failure(ErrorCode.WriteBusy, "An interrupted study change is still being reconciled.")
                    .WithField("busy", HeldWrite.From(record).ToJson())
                    .WithField(QueueJobReceipt.Field, QueueJobReceipt.ForRefusal(slot.Id.Value, ErrorCode.WriteBusy.ToWire(),
                        QueueHolder.ForChange(HeldWrite.From(record), null, time.GetUtcNow())));

            changes.Advance(changeId, ChangeStage.Queued, ChangeStage.Preflight);
            changes.Advance(changeId, ChangeStage.Preflight, ChangeStage.Backup, approval: payload);
            changes.Advance(changeId, ChangeStage.Backup, ChangeStage.Acting);
            return await DispatchAsync(slot, owner, StudyVariantRequest.Tool, payload, id, CadDeadline, changeId,
                reply => Volatile.Write(ref workerReply, reply), token).ConfigureAwait(false);
        }, CadDeadline, cancel).ConfigureAwait(false);

        ChangeRecord? interrupted;
        lock (_stages)
        {
            var record = changes.Find(changeId);
            if (record is null)
                return result;
            if (record.Stage is not (ChangeStage.Acting or ChangeStage.Verifying) || !NeedsReconciliation(result, record))
                return Finish(record, result);
            if (result.Ok)
                result = ToolResult.Failure(ErrorCode.VerifyIncomplete, "The study worker returned an unmatched receipt.");
            interrupted = changes.Advance(record.Id, record.Stage, ChangeStage.NeedsRecovery, interruption: result);
        }
        return await ReconcilePublicationAsync(interrupted, Approval(interrupted), result,
            workerAnswered: ReferenceEquals(result, Volatile.Read(ref workerReply))).ConfigureAwait(false);
    }, cancel);

    private Task<ToolResult> RecoverAsync(ClientJobRequest client, JobId id, string changeId, CancellationToken _) =>
        SerializeAsync(async () =>
        {
            if (changes.Find(changeId) is not { } record)
                return ToolResult.Failure(ErrorCode.BridgeRestarted, "The bridge restarted before the study reached admission.");
            if (record.Stage == ChangeStage.Done)
                return record.ToResult();
            if (record.Stage is not (ChangeStage.Acting or ChangeStage.Verifying or ChangeStage.NeedsRecovery))
                return Finish(record, ToolResult.Failure(ErrorCode.BridgeRestarted,
                    "The bridge restarted before dispatching the study worker."));

            var interrupted = ToolResult.Failure(ErrorCode.BridgeRestarted,
                "The bridge restarted before the study variant outcome could be recorded.");
            if (record.Stage != ChangeStage.NeedsRecovery)
                record = changes.Advance(changeId, record.Stage, ChangeStage.NeedsRecovery, interruption: interrupted);

            StudyVariantRequest approval;
            try
            {
                approval = Approval(record);
                if (approval.ServiceJobId != id || approval.ClientId != client.ServiceName ||
                    approval.StudyId != client.StudyId || approval.InitiatingSessionId != client.InitiatingSessionId ||
                    !JsonElement.DeepEquals(approval.Input.ToPayload(), client.Input) ||
                    !TryResolveCapture(client, approval.Input, out var capture) ||
                    capture != new CaptureAuthority(approval.CaptureManifest, approval.CaptureManifestIdentity, approval.RunFolderIdentity))
                    return Finish(record, interrupted.WithField("recovery", JsonValue.Create("The retained capture authorization is stale.")!));
            }
            catch (Exception error) when (error is ArgumentException or InvalidDataException or JsonException)
            {
                return Finish(record, interrupted.WithField("recovery", JsonValue.Create(error.Message)!));
            }

            return await ReconcilePublicationAsync(record, approval, interrupted).ConfigureAwait(false);
        }, CancellationToken.None);

    private static bool NeedsReconciliation(ToolResult result, ChangeRecord record) =>
        !result.Ok || !VerifiedReceipt(result.ToJson(), Approval(record));

    private async Task<ToolResult> ReconcilePublicationAsync(ChangeRecord record, StudyVariantRequest approval,
        ToolResult interruption, bool workerAnswered = false)
    {
        string? observation = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var proof = StudyVariantPublicationProof.Recover(approval, data, CancellationToken.None);
                if (proof is not null && VerifiedReceipt(proof, approval))
                {
                    proof["ok"] = true;
                    return Finish(record, ToolResult.FromPersisted(proof, error: null)
                        .WithField("interruption", interruption.ToJson()));
                }
                observation = proof is null ? null : "The retained study artifacts did not match the admitted request.";
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or JsonException or
                ArgumentException or InvalidOperationException or KeyNotFoundException)
            {
                observation = error.Message;
            }
            if (attempt < 2)
                await Task.Delay(RecoveryDelay, time, CancellationToken.None).ConfigureAwait(false);
        }

        if (observation is null && (workerAnswered || isRunning(record.Instance.Pid, record.Instance.Started) == false))
            return Finish(record, interruption.WithField("recovery", JsonValue.Create("The exact run contains no published variant.")!));

        var incomplete = ToolResult.Failure(ErrorCode.VerifyIncomplete, "The study publication could not be reconciled.")
            .WithField("interruption", interruption.ToJson())
            .WithField("recovery", JsonValue.Create(observation ?? "The prior study process has not been proven closed.")!);
        return changes.Finish(record.Id, record.Stage, "partial", undoAvailable: false, incomplete).ToResult();
    }

    private bool TryResolveCapture(ClientJobRequest client, StudyVariantInput input, out CaptureAuthority capture)
    {
        capture = null!;
        var source = ledger.Find(client.ClientId, input.CaptureJobId);
        if (source is not { Request.Operation: ServiceProtocol.CaptureStudy, Request.Slot: var slot, Outcome.Ok: true, ChangeId: { } changeId } ||
            slot != SlotId.User || source.Request.StudyId != client.StudyId || source.Request.ServiceName != client.ServiceName ||
            captureChanges.Find(changeId) is not { Stage: ChangeStage.Done, Outcome: "ok" } record)
            return false;
        var approval = WriteAdmission.CaptureApproval(record);
        var body = source.Outcome.ToJson();
        if (approval.AuthorizeVariants != true ||
            body["capturedPartLeaves"] is not JsonArray { Count: 2 } leaves ||
            leaves.OfType<JsonValue>().Count(leaf =>
                leaf.TryGetValue<string>(out var name) && PathIdentity.Comparer.Equals(name, input.PartLeaf)) != 1 ||
            Text(body, "captureSha256") is not { } digest || !Digest(digest) ||
            !string.Equals(digest, input.CaptureSha256, StringComparison.OrdinalIgnoreCase) ||
            Text(body, "manifest") is not { } manifest ||
            !PathIdentity.Comparer.Equals(manifest, Path.Combine(approval.Plan.RunFolder, "capture.json")) ||
            !TryIdentity(body, "manifestIdentity", out var manifestIdentity) ||
            !TryIdentity(body, "runFolderIdentity", out var runIdentity))
            return false;
        capture = new CaptureAuthority(manifest, manifestIdentity, runIdentity);
        return true;
    }

    private static bool TryIdentity(JsonObject body, string name, out WriteFileIdentity identity)
    {
        var read = body[name]?.Deserialize<WriteFileIdentity>(JsonSerializerOptions.Web);
        if (read is not null && read.Volume != 0 && (read.Low != 0 || read.High != 0))
        {
            identity = read;
            return true;
        }
        identity = null!;
        return false;
    }

    private static bool HasCapability(InstanceSlot slot, InstanceRef instance, string capability) =>
        slot.Id == SlotId.Study &&
        slot.Supervisor.Snapshot() is { State: BridgeState.Ready, SelectionPending: false, Attached: { } attached } state &&
        attached == instance &&
        StepRevisionQualification.AllowsCapability(state.Connection?.Revision, capability) &&
        state.WriteCapabilities?.Contains(capability, StringComparer.Ordinal) == true;

    private static ChangeOwner Owner(ClientJobRequest client, JobId id) =>
        new("service:" + id.Value, client.ServiceName,
            new ServiceJobAttribution(client.ServiceName, client.InitiatingSessionId, client.StudyId, id.Value), id);

    private async Task<ToolResult> DispatchAsync(InstanceSlot slot, ChangeOwner owner, string tool, JsonElement payload,
        JobId id, TimeSpan deadline, string changeId, Action<ToolResult> workerAnswered, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var timings = new JobDeadlines((int)deadline.TotalMilliseconds, ToolDispatcher.ReadToolDeadlines.OpenMs);
        var job = slot.Scheduler.Submit(new JobRequest(owner.SessionId, tool, JobKind.Tool, payload, CallerInfo.Windows,
            timings, JobResultReader.Bridge, Service: owner.Service, Durable: new(changeId, ServiceProtocol.RebuildStudyVariant)),
            id, onCompleted: null,
            beforeEnqueue: queued => changes.TrackQueueJob(changeId, slot.Id, "act", queued));
        using var stop = cancel.Register(() => slot.Scheduler.CancelService(id));
        var verificationRecorded = false;
        while (!job.IsDone)
        {
            var changed = job.ChangedAsync();
            if (!verificationRecorded && job.Stage == JobStage.Verifying)
            {
                lock (_stages)
                {
                    if (changes.Find(changeId)?.Stage == ChangeStage.Acting)
                        changes.Advance(changeId, ChangeStage.Acting, ChangeStage.Verifying);
                }
                verificationRecorded = true;
            }
            if (!job.IsDone)
                await changed.WaitAsync(cancel).ConfigureAwait(false);
        }
        var result = slot.Scheduler.TakeResult(job);
        if (job.Timing is not null)
            workerAnswered(result);
        return result;
    }

    private ToolResult Finish(ChangeRecord record, ToolResult result)
    {
        var stage = record.Stage;
        if (result.Ok)
        {
            var approval = Approval(record);
            if (!VerifiedReceipt(result.ToJson(), approval))
                result = ToolResult.Failure(ErrorCode.VerifyIncomplete, "The worker returned no matching verified study handoff.");
            else if (stage == ChangeStage.Acting)
            {
                changes.Advance(record.Id, ChangeStage.Acting, ChangeStage.Verifying);
                stage = ChangeStage.Verifying;
            }
        }
        return changes.Finish(record.Id, stage, result.Error?.ToWire() ?? "ok", undoAvailable: false, result).ToResult();
    }

    private static StudyVariantRequest Approval(ChangeRecord record)
    {
        if (record.Approval is not { } retained || record.Tool != ServiceProtocol.RebuildStudyVariant)
            throw new InvalidDataException("The retained study change has no variant approval.");
        var approval = StudyVariantRequest.Parse(retained);
        if (approval.ChangeId != record.Id || approval.ServiceJobId != record.Owner.ServiceJobId ||
            approval.ClientId != record.Owner.Client || approval.StudyId != record.Owner.Service?.StudyId ||
            approval.InitiatingSessionId != record.Owner.Service?.InitiatingSessionId ||
            new ChangeInstance(approval.Instance.Pid, approval.Instance.Start) != record.Instance)
            throw new InvalidDataException("The retained study approval does not match the recorded change.");
        return approval;
    }

    private static bool VerifiedReceipt(JsonObject receipt, StudyVariantRequest approval)
    {
        var directory = Path.Combine(Path.GetDirectoryName(approval.CaptureManifest)!, "variant-" + approval.ServiceJobId.Value);
        return Text(receipt, "status") == "ok" && Text(receipt, "changeId") == approval.ChangeId &&
            Text(receipt, "captureChangeId") == approval.CaptureChangeId &&
            Text(receipt, "captureJobId") == approval.Input.CaptureJobId.Value &&
            Text(receipt, "serviceJobId") == approval.ServiceJobId.Value &&
            Text(receipt, "clientId") == approval.ClientId && Text(receipt, "studyId") == approval.StudyId &&
            Text(receipt, "initiatingSessionId") == approval.InitiatingSessionId &&
            string.Equals(Text(receipt, "captureSha256"), approval.Input.CaptureSha256, StringComparison.OrdinalIgnoreCase) &&
            PathIdentity.Comparer.Equals(Text(receipt, "partLeaf"), approval.Input.PartLeaf) &&
            PathIdentity.Comparer.Equals(Text(receipt, "stepPath"), Path.Combine(directory, "variant.step")) &&
            PathIdentity.Comparer.Equals(Text(receipt, "manifest"), Path.Combine(directory, "geometry.json")) &&
            Digest(Text(receipt, "stepSha256")) && Digest(Text(receipt, "manifestSha256"));
    }

    private static string? Text(JsonObject payload, string key) =>
        payload[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    private static bool Digest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    private async Task<ToolResult> InvokeAsync(StudyVariantExecutor executor, string manifest, string digest,
        Func<InstanceSlot, InstanceRef, CancellationToken, Task<ToolResult>> dispatch, TimeSpan deadline, CancellationToken cancel)
    {
        try
        {
            return await executor(manifest, digest, dispatch, deadline, cancel).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return Cancelled();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            log.Event("study.executionFailed", error.Message);
            return ToolResult.Failure(ErrorCode.BridgeUnavailable, "The private study execution could not be completed.");
        }
    }

    private static ToolResult Cancelled() => ToolResult.Failure(ErrorCode.Cancelled, "The service owner cancelled the study job.");

    private async Task<ToolResult> SerializeAsync(Func<Task<ToolResult>> run, CancellationToken cancel)
    {
        using var admission = UpdateAdmission?.Enter();
        if (UpdateAdmission is not null && admission is null)
            return ToolResult.Failure(ErrorCode.BridgeUnavailable, "SW-Agent is restarting to install an update.");
        try
        {
            await _queue.WaitAsync(cancel).ConfigureAwait(false);
            try { return await run().ConfigureAwait(false); }
            finally
            {
                if (_starting is not null)
                {
                    _starting = null;
                    StatusChanged?.Invoke();
                }
                _queue.Release();
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return Cancelled();
        }
    }

    private sealed record CaptureAuthority(string Manifest, WriteFileIdentity ManifestIdentity, WriteFileIdentity RunFolderIdentity);
}
