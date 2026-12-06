using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Bridge.Tools;

namespace SwAgent.Bridge.Jobs;

internal sealed partial class WriteAdmission
{
    private const int MaxIndexedCaptures = 2_048;

    // These records can become stale when a model closes. They only select a time allowance.
    // The worker independently resolves and authorizes every member during preflight and act.
    private readonly Dictionary<string, (AgentDocumentArtifact Artifact, string Owner, double? Ms)> _ownedCaptures =
        new(StringComparer.Ordinal);
    private readonly Queue<string> _ownedCaptureOrder = new();
    private (string? Worker, InstanceRef Instance)? _ownedCaptureGeneration;

    private void RememberOwnedCaptures(RunningWrite running)
    {
        if (changes.ReadOwnedCaptures(running.Job.Id) is not { } captures)
            return;
        lock (_gate)
        {
            var attachment = slot.Supervisor.Snapshot();
            if (running.WorkerGeneration is not { } generation ||
                attachment.WorkerGeneration != generation || attachment.Attached != running.Instance)
                return;
            UseCaptureGeneration(generation, running.Instance);
            foreach (var (reference, value) in captures)
            {
                if (value is not JsonObject row ||
                    ParseEvidence<AgentDocumentArtifact>(row["artifact"]) is not { Document: { } state } artifact ||
                    artifact.ArtifactRef != reference || artifact.ChangeId != running.Id ||
                    state.Path != "" || string.IsNullOrEmpty(state.DocumentRef) ||
                    !row.TryGetPropertyValue("milliseconds", out var cost))
                    continue;
                double? ms = null;
                if (cost is not null)
                {
                    if (cost is not JsonValue duration || !duration.TryGetValue<double>(out var measured) ||
                        !double.IsFinite(measured) || measured < 0)
                        continue;
                    ms = measured;
                }
                if (!_ownedCaptures.ContainsKey(reference))
                {
                    if (_ownedCaptureOrder.Count == MaxIndexedCaptures)
                        _ownedCaptures.Remove(_ownedCaptureOrder.Dequeue());
                    _ownedCaptureOrder.Enqueue(reference);
                }
                _ownedCaptures[reference] = (artifact, running.Session.SessionId, ms);
            }
        }
    }

    // Called under the admission gate. Ownership cannot survive a worker generation change.
    private void UseCaptureGeneration(string? generation, InstanceRef instance)
    {
        if (_ownedCaptureGeneration is { } current && current == (generation, instance))
            return;
        _ownedCaptures.Clear();
        _ownedCaptureOrder.Clear();
        _ownedCaptureGeneration = (generation, instance);
    }

    private static ToolResult ClassifyOwnedStop(Job job, ToolResult result)
    {
        if (result.Ok || job.Request.OwnedStagePlan is null)
            return result;
        var body = result.ToJson();
        var findings = (body["findings"] as JsonArray)?.OfType<JsonObject>() ?? [];
        var budget = findings.FirstOrDefault(row => ReceiptText(row, "kind") == "cleanupBudgetStop");
        var reason = budget is not null ? "budget" : result.Error switch
        {
            ErrorCode.Cancelled => "cancelled",
            ErrorCode.Timeout => "timeout",
            ErrorCode.UserBusy when findings.Any(row => ReceiptText(row, "kind") == "ownedInputReleased") => "input-released",
            ErrorCode.UserBusy => "user-busy",
            _ => null,
        };
        if (reason is null)
            return result;

        body["stopReason"] = reason;
        if (budget is not null && ReceiptText(budget, "detail") is { } detail)
        {
            try
            {
                if (JsonNode.Parse(detail) is JsonObject evidence && ReceiptText(evidence, "stage") is { } stage)
                    body["stoppedAt"] = new JsonObject
                    {
                        ["stage"] = stage,
                        ["documentRef"] = ReceiptText(evidence, "documentRef"),
                        ["artifactRef"] = ReceiptText(budget, "path"),
                    };
            }
            catch (JsonException) { } // The accepted guard stage is still available if the worker finding was clipped.
        }
        if (body["stoppedAt"] is null && job.OwnedStage is { } owned)
            body["stoppedAt"] = owned.ToJson();
        return ToolResult.FromPersisted(body, result.Error);
    }

    private static ToolResult WithOwnedWorkerExit(RunningWrite running, ToolResult result)
    {
        if (running.Job.EndedWorker is not { Kind: WorkerEndKind.Exited, WorkerGeneration: { } generation } ended ||
            generation != running.WorkerGeneration)
            return result;
        // A spontaneous exit is proof that ownership was lost, but says nothing about the input hold.
        return result.WithField("workerTerminated", JsonValue.Create(true)!)
            .WithField("solidWorksExited", JsonValue.Create(ended.SolidWorksExited)!);
    }

    private void ReconcileLostOwnership(RunningWrite running, ChangeRecord change, ToolResult report, bool preflightEnded = false)
    {
        var actEvidence = changes.ReadOwnedDocumentJournal(running.Job.Id, out var closed);
        var preflight = change.QueueJobs?.FirstOrDefault(job => job.ChangeStage == "preflight");
        var (inventory, current) = SelectOwnershipInventory(running.Job.EndedWorkerGeneration,
            preflightEnded ? null : changes.ReadOwnershipInventory(running.Job.Id),
            preflight is not null && JobId.TryParse(preflight.JobId, out var preflightId)
                ? changes.ReadOwnershipInventory(preflightId) : null);
        string? inventorySource = null;
        if (inventory is null && running.Job.EndedWorkerGeneration is { } generation &&
            generation == running.WorkerGeneration && changes.ReadGenerationOwnershipInventory(generation, running.Instance) is { } fallback)
        {
            inventory = fallback.Artifacts;
            inventorySource = "generation";
        }

        static IEnumerable<string> References(JsonNode? value) => value is JsonArray array
            ? array.OfType<JsonValue>().Select(item => item.GetValue<string>()) : [];
        var mutating = References(actEvidence?["mutatingOwnedDocuments"]).ToHashSet(StringComparer.Ordinal);
        var saved = References(actEvidence?["savedOwnedDocuments"]).ToHashSet(StringComparer.Ordinal);
        if (running.AgentPlan is { Route: AgentWritePlan.FirstSaveSet } plan)
        {
            foreach (var file in FirstSaveSetProgress(running.Id, plan, plan.ComputeHash(), dispatched: true).OfType<JsonObject>())
                if (ReceiptText(file, "status") == "saved" && ReceiptText(file, "previousDocumentRef") is { } reference)
                    saved.Add(reference);
        }

        var end = report.ToJson();
        var proofReadable = running.Job.Request.OwnedStagePlan is null || Flag(actEvidence, "ownershipProofReadable");
        var reconciliation = DescribeLostOwnership(inventory, current, closed, saved, mutating, Flag(end, "solidWorksExited"),
            openStateProtected: proofReadable && running.Job.Request.StopMode == TrayStopMode.OwnedDocumentAct &&
                running.Job.EndedWorker is { Kind: WorkerEndKind.StoppedFromTray or WorkerEndKind.DeadlineKill, InputHeldAtKill: true },
            inventorySource: inventorySource);
        changes.RecordOwnershipReconciliation(change.Id, change.Stage, reconciliation);
    }

    internal static (AgentDocumentArtifact[]? Artifacts, bool Current) SelectOwnershipInventory(
        string? endedWorkerGeneration, OwnedDocumentInventory? act, OwnedDocumentInventory? preflight)
    {
        if (endedWorkerGeneration is null)
            return (null, false);
        if (act is not null && act.WorkerGeneration == endedWorkerGeneration)
            return (act.Artifacts, true);
        return (preflight is not null && preflight.WorkerGeneration == endedWorkerGeneration ? preflight.Artifacts : null, false);
    }

    internal static JsonObject DescribeLostOwnership(AgentDocumentArtifact[]? inventory, bool current,
        IReadOnlyCollection<string> closed, IReadOnlySet<string> saved, IReadOnlySet<string> mutating, bool solidWorksExited,
        bool openStateProtected = true, string? inventorySource = null)
    {
        var closedReferences = closed.ToHashSet(StringComparer.Ordinal);
        var missing = new JsonArray();
        foreach (var artifact in inventory ?? [])
        {
            var document = artifact.Document;
            if (closedReferences.Contains(artifact.ArtifactRef) || saved.Contains(document.DocumentRef))
                continue;
            var mutationUnconfirmed = mutating.Contains(document.DocumentRef);
            var disposition = solidWorksExited ? "solidworks-exited" :
                !current || !openStateProtected || mutationUnconfirmed ? "open-state-unconfirmed" : "left-open";
            missing.Add(new JsonObject
            {
                ["artifactRef"] = artifact.ArtifactRef,
                ["changeId"] = artifact.ChangeId,
                ["title"] = document.Title,
                ["documentType"] = document.Type,
                ["lastVerifiedOpen"] = true,
                ["agentDisposition"] = solidWorksExited ? "solidworks-exited" :
                    mutationUnconfirmed ? "mutation-unconfirmed" : "left-to-user",
                ["disposition"] = disposition,
                ["detail"] = disposition switch
                {
                    "left-open" => "The worker's ownership proof was lost. The untitled document stays open for you to close.",
                    "open-state-unconfirmed" when mutationUnconfirmed =>
                        "The worker's ownership proof was lost while a save or close was in progress. Check the document and any approved output before taking further action.",
                    "open-state-unconfirmed" =>
                        "The worker's ownership proof was lost. Check whether the document is still open. Any surviving document is yours to manage.",
                    _ => "The SolidWorks instance ended with the worker.",
                },
            });
        }
        return new JsonObject
        {
            ["inventorySource"] = inventorySource ?? (current ? "act" : inventory is not null ? "preflight" : "unavailable"),
            ["ownershipProofLost"] = missing,
        };
    }

    private OwnedStagePlan CleanupStages(AgentCleanupRequest request, string? generation, bool measure,
        AgentCleanupPlan? approved = null)
    {
        UseCaptureGeneration(generation, request.Instance);
        var members = request.ArtifactRefs.Select(reference => new OwnedStageMember(reference,
            _ownedCaptures.TryGetValue(reference, out var capture) && capture.Artifact.ChangeId == request.PriorChangeId
                ? capture.Ms : null)).ToArray();
        return CleanupStagePlan(members, measure, approved?.OrderedArtifacts().Select(artifact => artifact.ArtifactRef).ToArray());
    }

    internal static OwnedStagePlan CleanupStagePlan(OwnedStageMember[] members, bool measure, string[]? approved)
    {
        var builder = new OwnedStageBuilder(members, measure, saveSet: false);
        if (approved is null)
        {
            builder.AddMembers(members, "inspectMember");
            builder.Add("finishInspection");
        }
        else
        {
            var approvedRefs = approved.ToHashSet(StringComparer.Ordinal);
            var candidates = members.Where(member => approvedRefs.Contains(member.Reference)).ToArray();
            builder.Add("recheck");
            builder.AddMembers(members, "recheckMember");
            builder.Add("finishRecheck");
            builder.AddMembers(candidates, "backup");
            builder.Add("writeManifest");
            builder.Add("actingBoundary");
            builder.AddMembers(candidates, "close");
            builder.Add("verifyingBoundary");
        }
        return builder.Build();
    }

    private OwnedStagePlan FirstSaveSetStages(AgentWriteRequest request, string? generation, bool measure,
        AgentFirstSaveSetScope? scope = null)
    {
        UseCaptureGeneration(generation, request.Instance);
        if (scope is not null)
        {
            var members = scope.Targets.Select(target => new OwnedStageMember(target.Document.DocumentRef,
                _ownedCaptures.TryGetValue(target.ArtifactRef, out var capture) && capture.Owner == request.OwnerSessionId &&
                    capture.Artifact.Document.DocumentRef == target.Document.DocumentRef &&
                    capture.Artifact.ChangeId == target.OriginatingChangeId
                    ? capture.Ms : null, target.Document.Type == 2)).ToArray();
            return SaveSetStagePlan(members, measure, act: true);
        }

        var eligible = _ownedCaptures.Values.Where(capture => capture.Owner == request.OwnerSessionId)
            .ToDictionary(capture => capture.Artifact.Document.DocumentRef, capture => capture.Ms, StringComparer.Ordinal);
        return FirstSaveSetPreflightStages(request.Targets, eligible, measure);
    }

    internal static OwnedStagePlan FirstSaveSetPreflightStages(string[] targets, IReadOnlyDictionary<string, double?> costs,
        bool measure)
    {
        // A title can move to another live document. Only an exact worker reference can price preflight.
        var members = targets.Select((target, index) => new OwnedStageMember(OwnedStagePlan.TargetRef(index),
            target.StartsWith("document:", StringComparison.Ordinal) && costs.TryGetValue(target, out var cost)
                ? cost : null)).ToArray();
        return SaveSetStagePlan(members, measure, act: false);
    }

    internal static OwnedStagePlan SaveSetStagePlan(OwnedStageMember[] members, bool measure, bool act)
    {
        var builder = new OwnedStageBuilder(members, measure, saveSet: true);
        if (!act)
        {
            builder.AddMembers(members, "inspectMember", "inspectAssembly", "inspectDestination");
            builder.Add("writeManifest");
        }
        else
        {
            builder.Add("recheck");
            builder.Add("workspaceSetup");
            builder.Add("prepass");
            builder.AddMembers(members.Where(member => !member.IsAssembly), "capture", "validate");
            builder.Add("workspaceBeforeAct");
            builder.Add("actingBoundary");
            builder.Add("snippet");
            builder.Add("workspaceBeforeResolve", members.Length);
            builder.AddMembers(members, "prepareMember");
            builder.Add("workspaceBeforeSave", members.Length);
            builder.AddMembers(members, "checkBeforeSave", "save", "verify");
            builder.Add("workspaceAfterSave", members.Length);
            builder.Add("snippetAfterMember", members.Length);
            builder.Add("verifyingBoundary");
            builder.Add("workspaceBeforeRestore");
            builder.Add("restoreAndVerifyArchive");
            builder.Add("workspaceAfterRestore");
            builder.Add("writeManifest");
            builder.Add("failureAudit");
        }
        return builder.Build();
    }

    internal sealed record OwnedStageMember(string Reference, double? CaptureMs, bool IsAssembly = false);

    private sealed class OwnedStageBuilder
    {
        private readonly bool _measure;
        private readonly bool _saveSet;
        private readonly int _wideAllowance;
        private readonly List<OwnedStageAllowance> _stages = [];

        internal OwnedStageBuilder(OwnedStageMember[] members, bool measure, bool saveSet)
        {
            _measure = measure;
            _saveSet = saveSet;
            _wideAllowance = OwnedStagePlan.Price(members.Select(member => member.CaptureMs), measure, saveSet);
            Add("setup");
        }

        internal void Add(string stage, int starts = 1)
        {
            if (starts > 0)
                _stages.Add(new(null, stage, _wideAllowance, starts));
        }

        internal void AddMembers(IEnumerable<OwnedStageMember> members, params string[] stages)
        {
            foreach (var member in members)
            {
                var allowance = OwnedStagePlan.Price([member.CaptureMs], _measure, _saveSet);
                foreach (var stage in stages)
                    _stages.Add(new(member.Reference, stage, allowance));
            }
        }

        internal OwnedStagePlan Build() => new(_stages.ToArray());
    }
}
