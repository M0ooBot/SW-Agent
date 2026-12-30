using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Worker;
using SwAgent.Core;
using SwAgent.Core.Paths;
using SwAgent.Core.Errors;
using SwAgent.Core.Extensions;
using SwAgent.Core.Ipc;
using SwAgent.Core.Safety;

namespace SwAgent.Bridge.Jobs;

internal sealed partial class WriteAdmission
{
    public Task<ToolResult> RunAgentAsync(AgentSession session, AgentWriteArguments arguments,
        ChangeRequestBinding? binding, JsonElement original, TimeSpan inlineWindow, CancellationToken clientCancel,
        ExtensionInvocation? extension = null) =>
        RunSubmissionAsync(session, new AgentSubmission(original, arguments, binding, extension), inlineWindow, clientCancel);

    public Task<ToolResult> CheckpointAsync(AgentSession session, string documentRef,
        TimeSpan inlineWindow, CancellationToken clientCancel) =>
        RunSubmissionAsync(session, new CheckpointSubmission(JsonSerializer.SerializeToElement(new { documentRef }), documentRef),
            inlineWindow, clientCancel);

    public Task<ToolResult> CleanupAsync(AgentSession session, string? priorChangeId, string[] artifacts,
        JsonElement original, TimeSpan inlineWindow, CancellationToken clientCancel) =>
        RunSubmissionAsync(session, new CleanupSubmission(original, priorChangeId, artifacts), inlineWindow, clientCancel);

    private sealed record AgentSubmission(JsonElement Original, AgentWriteArguments Arguments,
        ChangeRequestBinding? Binding, ExtensionInvocation? Extension) : Submission(Original);
    private sealed record CheckpointSubmission(JsonElement Original, string DocumentRef) : Submission(Original);
    private sealed record CleanupSubmission(JsonElement Original, string? PriorChangeId, string[] Artifacts) : Submission(Original);

    /// <summary>A route the attached worker cannot run for a capability reason: a known limit, an unverified revision or a missing protection.</summary>
    private sealed record AgentCapabilityRefusal(string Route, string Capability, string Reason, string NextStep, string RuleId);

    /// <summary>Ends the preflight with a capability diagnostic instead of a request-level one.</summary>
    private sealed class AgentCapabilityException(AgentCapabilityRefusal refusal) : ArgumentException(refusal.Reason)
    {
        public AgentCapabilityRefusal Refusal { get; } = refusal;
    }

    // Why a preflight result is incomplete when it was cut (checked before any route prepares its plan). The bridge reads
    // preflight results whole (issue #18), so only the worker's own cut of a long list at the shared cap can do this.
    private static string CutPreflight(ToolResult check) => string.Create(CultureInfo.InvariantCulture,
        $"The worker cut its preflight result at the {ResultJson.CapCharacters:N0}-character result cap{(check.OriginalCharacters is { } characters ? $" (it was {characters:N0} characters)" : "")}, so the preflight evidence is incomplete and cannot be checked. No write was started.");

    private PreparedWrite PrepareAgentWrite(RunningWrite running, AgentWriteRequest request, JsonObject observed)
    {
        if ((observed[AgentWriteActRequest.ApprovalField] ?? observed["value"]?[AgentWriteActRequest.ApprovalField]) is not JsonObject planNode)
            throw Refused("Preflight did not provide the complete write plan.", SafetyRules.PlumbingPlanBinding);
        var plan = AgentWritePlan.Parse(planNode);
        if (!JsonElement.DeepEquals(request.ForPlan().ToPayload(), plan.Request.ToPayload()) || plan.Revision != running.Revision)
            throw Refused("The observed write plan does not match the submitted request and SolidWorks revision.", SafetyRules.PlumbingPlanBinding);
        if (request.ExpectedState is { } token &&
            (plan.Evidence["observation"] is not JsonObject observation || ReceiptText(observation, "stateToken") != token))
            throw Refused("Preflight did not prove the expected target state. Run sw_query with observeDocument to remeasure before writing.",
                SafetyRules.ContractExpectedState);

        if (request.ActiveConfiguration is { } expected && plan.Document is { } inspected &&
            ReceiptText(inspected, "configuration") != expected)
            throw Refused("The live document preflight did not establish the required active configuration.", SafetyRules.ContractActiveConfiguration);

        if (AgentProtectionFailure(slot.Supervisor.Snapshot(), plan.Route) is { } failedProtection)
            throw new AgentCapabilityException(failedProtection);
        // SPEC/11 §2.3, §5.2: the plan's waivers must be ones the request's waivable set allows (none in Guarded). Auto records them
        // and goes on; Ask asks the user in the override review before backup (§8.2).
        if (!plan.HasValidWaivers())
            throw Refused("The worker reported waivers the change's safety mode does not allow.", SafetyRules.PlumbingPlanBinding);
        if (!plan.HasValidRecovery())
            throw Refused("The worker planned a recovery level its route and waivers do not allow.", SafetyRules.PlumbingPlanBinding);
        var admitted = changes.Find(running.Id);
        var mode = admitted?.FrozenMode ?? SafetyMode.Guarded;
        var recovery = plan.Recovery(running.Id);
        var discardRisk = Flag(plan.Document, "dirty") && Flag(request.Params, "discardUnsaved");
        var valid = plan.Route switch
        {
            AgentWritePlan.ClosedEdit => request.Effect == "modifies-models" && plan.RequiresApproval && recovery is not null,
            AgentWritePlan.LiveEdit => request.Effect == "edits-open-document" && plan.Document is not null &&
                plan.RecoveryGuarantee == plan.LiveRecoveryGuarantee && plan.RequiresApproval == discardRisk && IsLoadedPartPlan(plan),
            AgentWritePlan.LiveAssemblyEdit => request.NewDocument is null && request.Effect == "edits-open-document" &&
                ParseEvidence<AgentDocumentState>(plan.Document) is { Type: 2, Visible: true } &&
                plan.Destination is null && plan.RecoveryGuarantee == "manual-assembly-copy" &&
                plan.RequiresApproval == Flag(request.Params, "discardUnsaved"),
            AgentWritePlan.CreatePart => request.NewDocument == "part" && plan.RecoveryGuarantee == "retain-artifacts",
            AgentWritePlan.CreateAssembly => request.NewDocument == "assembly" && request.Effect == "edits-open-document" &&
                !plan.RequiresApproval && plan.Document is null && plan.Source is null && plan.Destination is null &&
                plan.RecoveryGuarantee == "retain-artifacts",
            AgentWritePlan.LiveSave => request.Effect == "modifies-models" && plan.RequiresApproval &&
                plan.Document is not null && plan.Source is not null && plan.Destination == plan.Source &&
                plan.RecoveryGuarantee == plan.LiveRecoveryGuarantee,
            AgentWritePlan.FirstSave => request.Effect == "writes-new-files" && plan.RequiresApproval &&
                plan.Document is not null && plan.Destination is not null && plan.RecoveryGuarantee == plan.LiveRecoveryGuarantee,
            AgentWritePlan.FirstSaveSet => AgentFirstSaveSetScope.IsRequested(request.Effect, request.Params) &&
                plan.RequiresApproval && plan.Destination is null && plan.Source is null &&
                plan.RecoveryGuarantee == plan.LiveRecoveryGuarantee,
            AgentWritePlan.Export when IsExportBatch(plan) => request.Effect == "writes-new-files" && plan.RequiresApproval &&
                recovery is null && plan.Source is null && plan.Destination is null && plan.Document is null &&
                plan.Waives(SafetyRules.ScopeExportBatch) && StepExportBatch.IsRequested(request.Effect, request.Params),
            AgentWritePlan.Export => request.Effect == "writes-new-files" && plan.RequiresApproval && recovery is not null,
            _ => false,
        };
        if (!valid)
            throw Refused("The worker did not establish the required verified scope and approval policy.", SafetyRules.PlumbingPlanBinding);
        if (recovery is not null && plan.RecoveryGuarantee != "backup-restore")
            throw Refused("The worker did not plan the verified backup restore this route requires.", SafetyRules.PlumbingPlanBinding);
        if (recovery is not null && !HasAgentFileCapability(slot.Supervisor.Snapshot(), running.Instance, running.WorkerGeneration,
                WriteCapabilities.ClosedStepRestore))
            throw new AgentCapabilityException(new(plan.Route, WriteCapabilities.ClosedStepRestore,
                StepRevisionQualification.DescribeRefusal(running.Revision, WriteCapabilities.ClosedStepRestore,
                    "The required verified backup restore route is unavailable on this attachment."),
                WriteCapabilityStatus.CapabilityNextStep,
                SafetyRefusals.CapabilityRule(running.Revision, StepRevisionQualification.AgentFileRestore)));
        if (request.RecoveryPolicy == "verified-only" && recovery is null)
            throw Refused("The declared scope has no verified backup restore route.", SafetyRules.ContractVerifiedOnly);
        // Contract and plan checks come first: a request Ask asks about must not hide a contract refusal.
        if (plan.Waivers is { Length: > 0 } waived)
        {
            // A waiver carried up front with priorChangeId was found by the earlier change's act (SPEC/11 §2.3 item 4).
            var carriedFrom = admitted is null ? null : ChangeHistory.CarriedFrom(admitted);
            var found = waived.Select(waiver => new ModeWaiver(waiver,
                carriedFrom is not null && IsCarried(waiver, request.CarriedWaivers) ? carriedFrom : null)).ToArray();
            // Auto records the waivers now; Ask records them once the user answered the override review (SPEC/11 §8.2, §9 item 1).
            if (mode == SafetyMode.Auto)
                changes.RecordWaivers(running.Id, ChangeStage.Preflight, [.. found.Select(item => item.Record(ChangeWaiver.DecisionAuto))]);
            else if (mode == SafetyMode.Ask)
                running.AskWaivers = found;
            else
                throw Refused("The worker reported waivers for a change admitted in Guarded.", SafetyRules.PlumbingPlanBinding);
        }
        var hash = plan.ComputeHash();
        var nonce = Guid.NewGuid();
        // SPEC/11 §2.3 item 4: Auto lets the act waive a rule it meets that preflight could not probe; Ask stops before the first write.
        var act = new AgentWriteActRequest(running.Id, running.Session.SessionId, nonce.ToString("N"), hash, plan, request.Extension,
            ActWaivable: mode == SafetyMode.Auto ? request.Waivable : null);
        var payload = act.ToPayload();
        running.AgentPlan = plan;
        if (!plan.RequiresApproval)
            return new(AgentWriteActRequest.Tool, payload, nonce, hash, Display: null);

        if (plan.Route == AgentWritePlan.FirstSaveSet)
            return PrepareFirstSaveSet(running, plan, payload, nonce, hash);
        if (IsExportBatch(plan))
            return PrepareExportBatch(running, request, plan, payload, nonce, hash);

        var files = plan.Evidence["files"] is { } fileEvidence ? ClosedStepInputs.Read(fileEvidence) : null;
        var outputTree = files?.OutputTree ?? plan.Evidence["outputTree"]?.Deserialize<WriteOutputEntry[]>(JsonSerializerOptions.Web);
        var disk = files?.SourceState ?? plan.Evidence["disk"]?.Deserialize<WriteFileState>(JsonSerializerOptions.Web);
        var firstSaveExisting = plan.Route == AgentWritePlan.FirstSave
            ? outputTree?.SingleOrDefault(entry => PathIdentity.Comparer.Equals(entry.RelativePath, Path.GetFileName(plan.Destination)))
            : null;
        if (plan.Route == AgentWritePlan.FirstSave && outputTree is null)
            throw Refused("First save requires the observed output directory state.", SafetyRules.PlumbingPlanBinding);
        if (firstSaveExisting is not null && (firstSaveExisting.IsDirectory ||
            request.Params["overwrite"] is not JsonValue overwrite || !overwrite.TryGetValue<bool>(out var allowed) || !allowed ||
            firstSaveExisting.Sha256 is null))
            throw Refused("Replacing the existing native destination requires an explicit overwrite and its original file hash.",
                SafetyRules.FloorOverwriteUndeclared);
        List<WriteApprovalPath> paths = [];
        if (plan.Document is { } document && ReceiptText(document, "title") is { } title)
        {
            var target = string.IsNullOrEmpty(plan.Source) ? "doc:" + title : plan.Source;
            var role = discardRisk ? "Unsaved work at risk" : Flag(document, "dirty") ? "Preserve unsaved live baseline" : "Exact live document";
            paths.Add(new(role, target, disk?.Sha256));
        }
        else if (plan.Source is { } source)
            paths.Add(new("Source", source, disk?.Sha256));

        var replaced = files?.ExistingOutput?.Sha256 ?? firstSaveExisting?.Sha256 ??
            (plan.Route is AgentWritePlan.ClosedEdit or AgentWritePlan.LiveSave ? disk?.Sha256 : null);
        var outputFolder = plan.Destination is { } output ? Path.GetDirectoryName(output)! : "";
        if (plan.Destination is { } destination)
        {
            paths.Add(new(replaced is null ? "Write destination" : "Back up and replace existing destination", destination, replaced));
            AddSiblingApprovalPaths(paths, outputFolder, Path.GetFileName(destination), outputTree);
        }
        var recoverySummary = recovery is not null ? "Verified backup restore is available." :
            plan.Route == AgentWritePlan.LiveAssemblyEdit ? "The checked assembly-only copy keeps original reference paths." :
            plan.RecoveryLevel switch
            {
                RecoveryLevels.UnverifiedCopy => "An unverified copy of the live document is kept for manual recovery; it is not compared to the live model.",
                RecoveryLevels.DiskBackup => "Only the saved file is backed up; unsaved live changes are not.",
                RecoveryLevels.None => "Nothing can be captured for recovery.",
                _ => "The checked live copy is available for manual recovery.",
            };
        if (plan.VerificationReduced)
            recoverySummary += " Verification is reduced: " + string.Join(", ", plan.SkippedComparisons!) + " are not compared.";
        if (!LeavesDependents(plan) && LoadedPartReferencing(plan) is { Length: > 0 } holders)
            recoverySummary += " The referencing documents are rebuilt once and turn dirty: " +
                string.Join(", ", holders.Select(parent => parent.Path.Length != 0 ? parent.Path : parent.Title)) + ".";
        if (LeavesDependents(plan))
            recoverySummary += " The documents derived from the part are left as they are and show its earlier geometry until rebuilt.";
        // SPEC/11 §6.4 item 6: unsaved component state is outside the assembly copy; a snippet that can reach the parts' documents gets
        // an unverified live copy of each loaded part with unsaved changes before it runs, and every such part without a window gets one
        // whatever the snippet names. One sentence, whichever applies (third review, F).
        string[] copied = plan.Route != AgentWritePlan.LiveAssemblyEdit ? [] :
            [.. (plan.Evidence["componentCopies"] as JsonArray ?? []).OfType<JsonObject>().Select(part => ReceiptText(part, "title") ?? ""),
                .. (plan.Evidence["componentCopiesUnlisted"] as JsonArray ?? []).Select(path => path!.GetValue<string>())];
        if (copied.Length != 0)
            recoverySummary += " Unsaved component state is outside that copy, so an unverified live copy is taken before the snippet " +
                "runs of each of these documents with unsaved changes (those without a window would lose them if their last occurrence were " +
                "suppressed, deleted or replaced): " + string.Join(", ", copied) +
                (plan.Evidence["componentCopyBytes"]?.GetValue<long>() is { } bytes
                    ? FormattableString.Invariant($" (saved files {bytes / 1048576.0:0.#} MB).") : ".");
        else if (plan.Route == AgentWritePlan.LiveAssemblyEdit && plan.Evidence["unprotected"] is JsonArray { Count: > 0 } children)
            recoverySummary += " Unsaved component state is outside that copy: " +
                string.Join(", ", children.Select(child => child!.GetValue<string>())) + ".";
        var action = plan.Route switch
        {
            AgentWritePlan.FirstSave or AgentWritePlan.LiveSave => "Save",
            AgentWritePlan.Export => "Export",
            AgentWritePlan.CreatePart => "Create",
            _ => "Edit",
        };
        var riskSummary = plan.Route == AgentWritePlan.LiveAssemblyEdit || discardRisk
            ? "This edit may discard prior unsaved work after capturing its live baseline. " : "";
        var configuration = request.ActiveConfiguration is { } name ? $" Active configuration must be {name}." : "";
        var precondition = request.ExpectedState is null ? "" : " The observed document state must still match at execution.";
        var skipped = plan.Waivers is { Length: > 0 } recorded && mode == SafetyMode.Auto
            ? " Checks skipped under Auto: " + string.Join(" ", recorded.Select(waiver => SafetyRules.Find(waiver.RuleId)?.Summary ?? waiver.RuleId))
            : "";
        recoverySummary += plan.DestinationAdvice();
        var display = Approval(running, request.Effect, $"{request.Purpose}{configuration}{precondition} {riskSummary}{recoverySummary}{skipped}", action,
            plan.Destination ?? plan.Source ?? ReceiptText(plan.Document ?? new JsonObject(), "title") ?? "part",
            request.Extension is null ? request.Code : null, paths, outputFolder, hash);
        if (request.Extension is { } extension)
            display = display.ForExtension(extension, running.Session);
        return new(AgentWriteActRequest.Tool, payload, nonce, hash, display);
    }

    private static bool MeasureOwnedDocuments
    {
        get
        {
#if DEBUG
            return Environment.GetEnvironmentVariable("SWAGENT_MEASURE_GEAR_CLEANUP") == "1";
#else
            return false;
#endif
        }
    }

    internal static JobDeadlines WritePreflightDeadlines(bool pairedOrCapture, long? ownedBudget)
    {
        var computeMs = ownedBudget ?? (pairedOrCapture ? 60_000 : ToolDispatcher.ReadToolDeadlines.ComputeMs);
        return ToolDispatcher.ReadToolDeadlines with { ComputeMs = computeMs, FollowBridgeClock = ownedBudget is not null };
    }

    internal static JobDeadlines WriteActDeadlines(AgentCleanupPlan? cleanup, bool capture, bool serviceOpenStep,
        int? timeoutMinutes, long? ownedBudget)
    {
        // Study capture retains its 120 s. Live assembly edit cleanup has no Track capture
        // and retains its 60 s deadline (measured 24 s before deletion was permitted). The service open-part
        // export copies the live part natively before its STEP SaveAs: a 28.5 s replacement once reached
        // verification just before the generic 30 s deadline stopped the worker (docs/spikes/phaseE-service-step.md).
        var computeMs = ownedBudget ?? (capture ? 120_000
            : cleanup is not null || serviceOpenStep ? 60_000
            : timeoutMinutes is { } timeout ? checked(timeout * 60_000)
            : ToolDispatcher.ReadToolDeadlines.ComputeMs);
        return ToolDispatcher.ReadToolDeadlines with { ComputeMs = computeMs, FollowBridgeClock = ownedBudget is not null };
    }

    private PreparedWrite PrepareCleanup(RunningWrite running, AgentCleanupRequest request, JsonObject observed)
    {
        var plan = (observed["cleanupPlan"] ?? observed["value"] ?? observed).Deserialize<AgentCleanupPlan>(JsonSerializerOptions.Web);
        if (plan?.Artifact?.Document is not { } document || plan.Request is null ||
            !JsonElement.DeepEquals(request.ToPayload(), plan.Request.ToPayload()) ||
            !plan.CoversRequest() || observed["truncated"] is not null)
            throw new ArgumentException("The cleanup preflight did not prove the requested artifact's current identity.");
        // SPEC/11 §6.6 item 4: across changes, and whenever proof was waived, every artifact's change must be one of this session's
        // on this SolidWorks process.
        if ((request.PriorChangeId is null || plan.Dispositions is not null) && plan.OrderedArtifacts().Any(artifact =>
                changes.Find(artifact.ChangeId) is not { Stage: ChangeStage.Done } origin || origin.Owner.SessionId != running.Session.SessionId ||
                origin.Instance != new ChangeInstance(running.Instance.Pid, running.Instance.Start)))
            throw Refused("Cleanup closes only artifacts of this session's completed changes on the attached SolidWorks process.",
                SafetyRules.FloorCloseUnowned);
        // SPEC/11 §2.3, §6.6: the plan's waivers must be ones the request allows.
        if (!plan.HasValidWaivers())
            throw Refused("The worker reported cleanup waivers the change's safety mode does not allow.", SafetyRules.PlumbingPlanBinding);
        var mode = changes.Find(running.Id)?.FrozenMode ?? SafetyMode.Guarded;
        if (plan.Waivers is { Length: > 0 } waived)
        {
            // Auto records the waivers now; Ask records them once the user answered the override review (SPEC/11 §8.2, §9 item 1).
            var found = waived.Select(waiver => new ModeWaiver(waiver, null)).ToArray();
            if (mode == SafetyMode.Auto)
                changes.RecordWaivers(running.Id, ChangeStage.Preflight, [.. found.Select(item => item.Record(ChangeWaiver.DecisionAuto))]);
            else if (mode == SafetyMode.Ask)
                running.AskWaivers = found;
            else
                throw Refused("The worker reported cleanup waivers for a change admitted in Guarded.", SafetyRules.PlumbingPlanBinding);
        }
        // SPEC/11 §3, §6.6 item 2: closing a dirty artifact whose changes SW-Agent cannot attribute asks the user in every mode.
        running.RevertsUnsaved = plan.DiscardRisks.Count != 0;

        var nonce = Guid.NewGuid();
        var unsigned = new AgentCleanupActRequest(running.Id, running.Session.SessionId, nonce.ToString("N"), "", plan);
        var act = unsigned with { PlanHash = unsigned.ComputePlanHash() };
        if (plan.AssemblyEditEvidence is not null)
        {
            var assemblyPaths = new[] { new WriteApprovalPath("Remove unchanged created occurrences and mates",
                string.IsNullOrEmpty(document.Path) ? "doc:" + document.Title : document.Path, null) };
            var cleanup = Approval(running, "cleanup owned assembly objects",
                $"Back up the open assembly and remove only unchanged objects created by change {request.PriorChangeId}.",
                "Remove", string.IsNullOrEmpty(document.Path) ? document.Title : document.Path, null, assemblyPaths, "", act.PlanHash);
            running.CleanupPlan = plan;
            return new(AgentDocumentTools.CleanupAct, act.ToPayload(), nonce, act.PlanHash, cleanup);
        }
        var paths = plan.OrderedArtifacts().Select(artifact => new WriteApprovalPath(CloseRole(plan.DispositionOf(artifact.ArtifactRef)),
                "doc:" + artifact.Document.Title, null))
            .Concat((plan.RetainedArtifacts ?? []).Select(artifact => new WriteApprovalPath("Keep", artifact.Title ?? artifact.ArtifactRef, null)))
            .ToArray();
        var origins = string.Join(", ", plan.OrderedArtifacts().Select(artifact => artifact.ChangeId).Distinct(StringComparer.Ordinal));
        var risks = plan.DiscardRisks.Select(row => $"'{plan.OrderedArtifacts().First(item => item.ArtifactRef == row.ArtifactRef).Document.Title}': " +
            string.Join(" ", row.DiscardReasons!)).ToArray();
        var summary = risks.Length != 0
            ? $"Closing these documents could discard unsaved work SW-Agent cannot show is its own. {string.Join(" ", risks)} "
            : "";
        summary += $"Back up the approved untitled documents from {(request.PriorChangeId is null ? "changes" : "change")} {origins} and close them " +
            "in the displayed order without saving. " + CleanupRecoveryWords(plan.RecoveryLevel);
        // Ask lists the waivers in the override review around this write review; Auto names them here.
        if (plan.Waivers is { Length: > 0 } skippedRules && mode == SafetyMode.Auto)
            summary += " Checks skipped under Auto: " + string.Join(" ", skippedRules.Select(waiver => SafetyRules.Find(waiver.RuleId)?.Summary ?? waiver.RuleId));
        var review = Approval(running, "cleanup owned artifacts", summary, "Close", document.Title, null, paths, "", act.PlanHash) with
        {
            CloseDocumentCount = plan.OrderedArtifacts().Count(),
        };
#if DEBUG
        // A waived cleanup across changes (SPEC/11 §6.6) is bound for the approval driver by every artifact it closes, in order.
        if (request.PriorChangeId is null && plan.Dispositions is not null && plan.RetainedArtifacts is null &&
            plan.OrderedArtifacts().All(item => item.Document.Type == 1))
            review = review with { TestCreatedDocument = new("part", "batch", string.Join(',', plan.OrderedArtifacts().Select(item => item.ArtifactRef))) };
        else if (plan.AdditionalArtifacts is null && plan.RetainedArtifacts is null)
            review = review with { TestCreatedDocument = new(document.Type == 2 ? "assembly" : "part", plan.Artifact.ChangeId, plan.Artifact.ArtifactRef) };
        else if (plan is { AdditionalArtifacts.Length: 3, RetainedArtifacts: null } &&
            plan.OrderedArtifacts().All(item => item.Document.Type == 1) &&
            Endpoints.TryParseInstance(Environment.GetEnvironmentVariable("SW_AGENT_TEST_R3_HEAVY") ?? "", out var fixture) &&
            fixture.Pid == running.Instance.Pid && fixture.Start == running.Instance.Start)
            review = review with { TestCreatedDocument = new("part", plan.Artifact.ChangeId,
                string.Join(',', plan.OrderedArtifacts().Select(item => item.ArtifactRef))) };
#endif
        running.CleanupPlan = plan;
        return new(AgentDocumentTools.CleanupAct, act.ToPayload(), nonce, act.PlanHash, review);
    }

    /// <summary>What a cleanup keeps of the documents it closes, for the user, by the plan's recovery level (SPEC/11 §6.5, §6.6).</summary>
    internal static string CleanupRecoveryWords(string? level) => level switch
    {
        RecoveryLevels.UnverifiedCopy => "Some copies cannot be compared to the live documents; they are kept unverified for manual recovery.",
        RecoveryLevels.None => "At least one document has no copy at all; its unsaved work cannot be recovered.",
        _ => "Keep the checked copies for manual recovery.",
    };

    // SPEC/11 §6.6 item 2: the requested artifacts the current worker generation has never recorded but an earlier generation of the
    // same SolidWorks process did, last seen open, from changes of this session. A recycled worker adopts them by title; without a
    // witness of their history, closing a dirty one asks the user. Null when there are none.
    private AgentDocumentArtifact[]? InheritedArtifacts(AgentCleanupRequest request, string? generation, InstanceRef instance, string session)
    {
        var current = generation is null ? null : changes.ReadGenerationOwnershipInventory(generation, instance);
        var known = (current?.Artifacts ?? []).Select(artifact => artifact.ArtifactRef).ToHashSet(StringComparer.Ordinal);
        var earlier = changes.ReadInstanceOwnershipInventories(instance)
            .Where(inventory => inventory.WorkerGeneration != generation)
            .SelectMany(inventory => inventory.Artifacts)
            .GroupBy(artifact => artifact.ArtifactRef, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
        var inherited = request.ArtifactRefs.Where(reference => !known.Contains(reference) && earlier.ContainsKey(reference))
            .Select(reference => earlier[reference])
            .Where(artifact => artifact.Document is { Path.Length: 0, Type: 1 or 2 } &&
                (request.PriorChangeId is null || artifact.ChangeId == request.PriorChangeId) &&
                changes.Find(artifact.ChangeId) is { Stage: ChangeStage.Done } origin && origin.Owner.SessionId == session &&
                origin.Instance == new ChangeInstance(instance.Pid, instance.Start))
            .ToArray();
        return inherited.Length == 0 ? null : inherited;
    }

    // The review's role for an artifact closed by cleanup (SPEC/11 §6.6): its copy, and whether closing it could discard unsaved work.
    private static string CloseRole(AgentCleanupDisposition disposition) => (disposition.Copy, disposition.DiscardReasons is { Length: > 0 }) switch
    {
        (AgentCleanupDisposition.NoCopy, _) => "Close without a copy: unsaved work at risk",
        (AgentCleanupDisposition.Unverified, true) => "Close after an unverified copy: unsaved work at risk",
        (AgentCleanupDisposition.Unverified, false) => "Close after an unverified copy",
        (_, true) => "Close after backup: unsaved work at risk",
        _ => "Close after backup",
    };

    private ToolResult FinishNegotiatedWrite(RunningWrite running, ChangeRecord durable, ToolResult result)
    {
        var receipt = result.ToJson();
        // SPEC/11 §2.3 item 4: in Ask, the act met a waivable rule before its first write and stopped. Nothing changed; the change
        // was not confirmed, and a resubmission with priorChangeId carries the waiver up front.
        if (result.Error == ErrorCode.NotConfirmed && running.Agent is not null && receipt[SafetyRefusals.WaiversField] is JsonArray { Count: > 0 } &&
            durable.FrozenMode == SafetyMode.Ask && durable.Stage is ChangeStage.Backup or ChangeStage.Preflight or ChangeStage.Confirming)
            return FinishScopedAct(running, durable.Stage, result
                .WithField("reason", JsonValue.Create(WaiverFoundAtAct)!)
                .Edit(body => body["error"]!["nextStep"] = $"Nothing was changed. Resubmit the same request with priorChangeId \"{running.Id}\" " +
                    "to carry the waiver into the preflight, where the user's mode reviews it up front."), outcome: "not_confirmed");
        // Act waivers (SPEC/11 §2.3 item 4): only Auto's act waivable set lets the act record one, for a rule its request allows. They
        // are recorded on every outcome: a success reports them as actWaivers, a failure after them in its waivers field.
        if ((result.Ok ? receipt["actWaivers"] : running.Agent is not null ? receipt[SafetyRefusals.WaiversField] : null) is { } actWaivers)
        {
            var reported = actWaivers.Deserialize<SafetyWaiver[]>(JsonSerializerOptions.Web);
            if (reported is not { Length: > 0 and <= SafetyWaiver.MaxCount } || durable.FrozenMode != SafetyMode.Auto ||
                reported.Any(waiver => waiver is null || !waiver.IsValid() || !SafetyWaivers.Allows(running.Agent?.Waivable, waiver.RuleId)))
            {
                if (result.Ok)
                    result = ToolResult.Failure(ErrorCode.VerifyIncomplete, "The worker reported act waivers the change's safety mode does not allow.")
                        .WithField("observation", receipt);
            }
            else
                durable = changes.RecordWaivers(running.Id, durable.Stage,
                    [.. reported.Select(waiver => ChangeWaiver.From(waiver, RuleDiscovery.Act, ChangeWaiver.DecisionAuto))]);
        }
        if (result.Ok && (durable.Stage != ChangeStage.Verifying || ReceiptText(receipt, "stage") != "verified" ||
            ReceiptText(receipt, "changeId") != running.Id || ReceiptText(receipt, "planHash") != running.Boundary?.PlanSha256 ||
            running.AgentPlan is { } plan && ReceiptText(receipt, "recoveryGuarantee") != plan.RecoveryGuarantee ||
            running.CleanupPlan is { } cleanup && !MatchesCleanupReceipt(cleanup, running.Id, receipt)))
            result = ToolResult.Failure(ErrorCode.VerifyIncomplete, "The worker did not return verified evidence for the exact approved plan.")
                .WithField("observation", receipt);

        if (result.Ok && running.AgentPlan is { } live && !MatchesLiveWriteReceipt(running.Id, live, receipt))
            result = ToolResult.Failure(ErrorCode.VerifyIncomplete,
                "The worker did not prove the live checkpoint, document identity, or native save expected by the approved route.")
                .WithField("observation", receipt);

        if (running.AgentPlan is { Route: AgentWritePlan.FirstSaveSet } saveSet)
            return FinishFirstSaveSet(running, durable.Stage, result, saveSet, receipt);

        // SPEC/11 §6.3 item 5: a batch reports a result per target; a target that failed leaves the change partial, not failed.
        if (result.Ok && running.AgentPlan is { } exportBatch && IsExportBatch(exportBatch))
        {
            var planned = exportBatch.Evidence["batch"]!["targets"]!.AsArray().OfType<JsonObject>().ToArray();
            var folder = ReceiptText(exportBatch.Evidence["batch"]!.AsObject(), "outputFolder")!;
            if (receipt["targets"] is not JsonArray reported || reported.Count != planned.Length ||
                reported.Zip(planned).Any(pair => pair.First is not JsonObject item ||
                    !PathIdentity.Comparer.Equals(ReceiptText(item, "destination"), Path.Combine(folder, ReceiptText(pair.Second, "fileName") ?? "")) ||
                    ReceiptText(item, "outcome") is not ("exported" or "unverified" or "failed") ||
                    ReceiptText(item, "outcome") == "exported" && !IsSha256(ReceiptText(item, "sha256"))))
                result = ToolResult.Failure(ErrorCode.VerifyIncomplete, "The worker did not report a verified result for each target of the batch.")
                    .WithField("observation", receipt);
            else if (reported.Any(item => ReceiptText((JsonObject)item!, "outcome") != "exported"))
                return FinishScopedAct(running, durable.Stage, result.WithField("partial", JsonValue.Create(true)!), outcome: "partial");
        }
        var filePlan = running.AgentPlan is { } recoverable && recoverable.Recovery(running.Id) is not null ? recoverable : null;
        if (durable.Stage == ChangeStage.Acting && filePlan is not null)
            return changes.Advance(running.Id, durable.Stage, ChangeStage.NeedsRecovery, interruption: result).ToResult();

        var canUndo = durable.Stage == ChangeStage.Verifying && filePlan is not null &&
            HasAgentBackupManifest(running.Id, filePlan, result.Ok ? receipt : null);
        if (filePlan is null && HasLiveDiskUndo(running, durable.Stage, result, receipt))
            return FinishScopedAct(running, durable.Stage, result, canUndo: true);
        if (result.Ok && filePlan is not null && !canUndo)
            result = ToolResult.Failure(ErrorCode.VerifyIncomplete, "The required backup restore manifest does not verify this publication.")
                .WithField("observation", receipt);
        return FinishScopedAct(running, durable.Stage, result, canUndo);
    }

    private bool CanReconcileAgentWrite(ChangeRecord record)
    {
        if (!UsesAgentFileRestore(record))
            return false;
        var snapshot = slot.Supervisor.Snapshot();
        var expected = new InstanceRef(record.Instance.Pid, record.Instance.Started);
        return HasAgentFileCapability(snapshot, expected, snapshot.WorkerGeneration, WriteCapabilities.ClosedStepRecovery);
    }

    private static (string Capability, string Reason)? MissingInMemoryEditCapability(SupervisorSnapshot snapshot,
        AgentWriteRequest? request)
    {
        if (request?.RequiresInMemoryPreferences == true &&
            !WriteCapabilityStatus.Supports(snapshot, AgentWriteRequest.CreatedPartPreferencesCapability))
            return (AgentWriteRequest.CreatedPartPreferencesCapability, "The attached worker lacks journaled preferences for in-memory edits.");
        if (request?.Batch == true &&
            !WriteCapabilityStatus.Supports(snapshot, AgentWriteRequest.CreatedPartBatchCapability))
            return (AgentWriteRequest.CreatedPartBatchCapability, "The attached worker lacks journaled batch support for in-memory edits.");
        return null;
    }

    // The route capability check is shared by preflight results, plan preparation and the act-time recheck.
    private static AgentCapabilityRefusal? AgentProtectionFailure(SupervisorSnapshot snapshot, string route)
    {
        var revision = snapshot.Connection?.Revision;
        var next = WriteCapabilityStatus.CapabilityNextStep;
        const string worker = SafetyRules.PlumbingWorkerCapability;
        if (StepRevisionQualification.Refusal(revision, route) is { } refusal)
            return new(route, route, refusal, next, SafetyRefusals.CapabilityRule(revision, route));
        if (route == AgentWritePlan.LiveAssemblyEdit && !WriteCapabilityStatus.Supports(snapshot, route))
            return new(route, route, StepRevisionQualification.DescribeRefusal(revision, route,
                "The attached worker lacks the guarded live assembly edit route."), next, worker);
        if (route == AgentWritePlan.FirstSaveSet && !WriteCapabilityStatus.Supports(snapshot, route))
            return new(route, route, StepRevisionQualification.DescribeRefusal(revision, route,
                "The attached worker lacks the guarded owned document set first-save route."), next, worker);
        if (route is AgentWritePlan.ClosedEdit or AgentWritePlan.Export)
        {
            var missing = new[] { WriteCapabilities.ClosedStepRestore, WriteCapabilities.ClosedStepRecovery }
                .FirstOrDefault(required => !WriteCapabilityStatus.SupportsAgentFileCapability(snapshot, required));
            if (missing is not null)
                return new(route, missing, StepRevisionQualification.DescribeRefusal(revision, route,
                    $"The attached worker lacks the required {missing} protection."), next,
                    SafetyRefusals.CapabilityRule(revision, WriteCapabilityStatus.AgentFilePolicy(missing)));
        }
        else if (!WriteCapabilityStatus.Supports(snapshot, AgentDocumentTools.Capability))
            return new(route, AgentDocumentTools.Capability, StepRevisionQualification.DescribeRefusal(revision, route,
                "The attached worker lacks the scoped document protection."), next, worker);
        if (route == AgentWritePlan.CreateAssembly && !WriteCapabilityStatus.Supports(snapshot, AgentWritePlan.CreateAssemblyCapability))
            return new(route, AgentWritePlan.CreateAssemblyCapability, StepRevisionQualification.DescribeRefusal(revision, route,
                "The attached worker lacks isolated assembly creation."), next, worker);
        return null;
    }

    // The worker refuses a route its revision policy or protections exclude before it inspects any file (AgentWritePreflight
    // RequireRevision). Classify that answer from the same table, so it reads as a capability refusal, not a request error.
    // A modifies-models path cannot be refused before dispatch: only the worker knows whether it names the open, active
    // part (a live save) or a closed file (a closed edit).
    private ToolResult? AgentRefusedCapability(RunningWrite running, ToolResult check)
    {
        if (running.Agent is null || check.ToJson()["error"]?["message"]?.GetValue<string>() is not { } message ||
            ReportedRoute(message) is not { } route ||
            AgentProtectionFailure(slot.Supervisor.Snapshot(), route) is not { } refusal)
            return null;
        return CapabilityDiagnostic(running, check, refusal);
    }

    private static ToolResult CapabilityDiagnostic(RunningWrite running, ToolResult result, AgentCapabilityRefusal refusal) =>
        AddWriteDiagnostic(SafetyRefusals.WithRule(result, refusal.RuleId, replace: true), running.Revision, refusal.Route,
            running.Agent?.Targets ?? [], "capability", refusal.Reason, refusal.NextStep, running.Agent?.OutputFolder, refusal.Capability);

    // Whether the approved plan discards unsaved work in an open document (SPEC/11 floor-ask.discard-unsaved): an agent edit with
    // params.discardUnsaved, or a restore that reverts a document with unsaved changes (§6.2 item 4).
    private static bool DiscardsUnsaved(RunningWrite running) => running.RevertsUnsaved || Flag(running.AgentPlan?.Evidence, "discardUnsaved");

    // SPEC/11 §6.2: Auto skips a tray confirmation; floor-ask confirmations are shown in every mode. A service or extension change was
    // frozen Guarded at admission (SafetyModePolicy.Effective), so it keeps its approvals.
    private static bool SkipsApproval(RunningWrite running) => !DiscardsUnsaved(running) &&
        SafetyPolicy.Decide(SafetyRules.Find(SafetyRules.ApprovalWriteConfirmation), running.Mode) == SafetyDecision.Skip;

    private static ChangeRequestBinding? RequestBinding(Submission request) => request switch
    {
        AgentSubmission agent => agent.Binding,
        UnrestrictedSubmission unrestricted => unrestricted.Binding,
        _ => null,
    };

    // SPEC/11 §6.4: a live edit of a hidden part, or of a part with referencing documents, must carry the waiver that allows it. The
    // referencing assemblies are visible; the documents derived from the part (S6 finding 2) are open parts or assemblies, any
    // visibility. A hidden part is loaded by at least one referencing assembly.
    private static bool IsLoadedPartPlan(AgentWritePlan plan)
    {
        var hidden = !Flag(plan.Document, "visible");
        var referenced = plan.Evidence["loadedPart"] is not null;
        var parents = plan.Evidence["loadedPart"]?["parents"] as JsonArray;
        var dependents = plan.Evidence["loadedPart"]?["dependents"];
        return (!hidden || plan.Waives(SafetyRules.ScopeLiveTargetHidden)) &&
            // The waiver is needed to rebuild referencing documents; Guarded leaves the derived documents of a part no assembly holds
            // as they are (leaveDependents), without one (SPEC/11 §6.4 item 7).
            (!referenced || (LeavesDependents(plan) ? parents is { Count: 0 } : plan.Waives(SafetyRules.ProofLiveTargetReferenced)) && parents is not null &&
                parents.All(parent => ParseEvidence<AgentDocumentState>(parent) is { Type: 2, Visible: true }) &&
                (dependents is null || dependents is JsonArray { Count: > 0 } derived &&
                    derived.All(document => ParseEvidence<AgentDocumentState>(document) is { Type: 1 or 2 })) &&
                LoadedPartReferencing(plan) is { Length: > 0 } && LoadedPartRebuildOrder(plan) is not null) &&
            (!hidden || referenced && parents is { Count: > 0 });
    }

    private static bool LeavesDependents(AgentWritePlan plan) => Flag(plan.Evidence["loadedPart"] as JsonObject, "leaveDependents");

    // SPEC/11 §6.4 item 7: the order in which a loaded-part plan rebuilds its referencing documents. With dependents it is the plan's
    // dependency order, which must name every referencing document once; without, the referencing assemblies in their order. Null when
    // the plan's order is not such a permutation.
    private static string[]? LoadedPartRebuildOrder(AgentWritePlan plan)
    {
        if (LoadedPartReferencing(plan) is not { } referencing)
            return null;
        string[] named = [.. referencing.Select(document => document.Path.Length != 0 ? document.Path : "doc:" + document.Title)];
        var order = plan.Evidence["loadedPart"]!["rebuildOrder"];
        if (LeavesDependents(plan))
            return order is null && plan.Evidence["loadedPart"]!["dependents"] is JsonArray { Count: > 0 } ? [] : null;
        if (order is null)
            return plan.Evidence["loadedPart"]!["dependents"] is null ? named : null;
        return ParseEvidence<string[]>(order) is { } names && names.Length == named.Length &&
            names.Distinct(PathIdentity.Comparer).Count() == names.Length && names.All(name => named.Contains(name, PathIdentity.Comparer))
            ? names : null;
    }

    // SPEC/11 §6.4 item 3: every referencing document a loaded-part plan names, in its order: the dependents (S6 finding 2), then the
    // referencing assemblies. Null when the plan names none, or names one it cannot parse.
    private static AgentDocumentState[]? LoadedPartReferencing(AgentWritePlan plan)
    {
        if (plan.Evidence["loadedPart"] is not JsonObject loaded || loaded["parents"] is not JsonArray parents)
            return null;
        var dependents = loaded["dependents"] as JsonArray ?? [];
        var states = dependents.Concat(parents).Select(node => ParseEvidence<AgentDocumentState>(node)).ToArray();
        return states.Length == 0 || states.Any(state => state is null) ? null : [.. states.OfType<AgentDocumentState>()];
    }

    // SPEC/11 §6.3 item 5: a STEP export batch, which the worker plans with scope.export-batch waived.
    private static bool IsExportBatch(AgentWritePlan plan) =>
        plan.Route == AgentWritePlan.Export && plan.Evidence["batch"] is JsonObject && plan.RecoveryGuarantee == "none";

    // One review for the whole batch: every source and the new STEP file it writes, and the waivers Auto records.
    private PreparedWrite PrepareExportBatch(RunningWrite running, AgentWriteRequest request, AgentWritePlan plan, JsonElement payload,
        Guid nonce, string hash)
    {
        var batch = plan.Evidence["batch"]!.AsObject();
        var folder = ReceiptText(batch, "outputFolder") ?? throw Refused("The batch plan has no output folder.", SafetyRules.PlumbingPlanBinding);
        if (batch["targets"] is not JsonArray targets || targets.Count != request.Targets.Length)
            throw Refused("The batch plan does not cover every target.", SafetyRules.PlumbingPlanBinding);
        List<WriteApprovalPath> paths = [];
        foreach (var item in targets.OfType<JsonObject>())
        {
            var files = item["files"] is { } evidence ? ClosedStepInputs.Read(evidence) : null;
            if (files is null || ReceiptText(item, "fileName") is not { } leaf || !PathIdentity.Comparer.Equals(files.OutputFolder, folder) ||
                files.ExistingOutput is not null)
                throw Refused("The batch plan's target evidence is incomplete.", SafetyRules.PlumbingPlanBinding);
            paths.Add(new("Source", files.Source, files.SourceState.Sha256));
            paths.Add(new("Write destination", Path.Combine(folder, leaf), null));
        }
        // Ask lists the waivers in the override review around this write review; Auto names them here.
        var skipped = running.Mode == SafetyMode.Auto
            ? " Checks skipped under Auto: " + string.Join(" ", plan.Waivers!.Select(waiver => SafetyRules.Find(waiver.RuleId)?.Summary ?? waiver.RuleId))
            : "";
        var display = Approval(running, request.Effect,
            $"{request.Purpose} Export {targets.Count} parts to new STEP files. Nothing is undone automatically; the result lists each new file to remove by hand.{skipped}", "Export",
            folder, request.Code, paths, folder, hash, targets.Count) with { PartsKind = "" };
        return new(AgentWriteActRequest.Tool, payload, nonce, hash, display);
    }

    // A bridge refusal that carries its classified safety rule (SPEC/11 §2.2): the catch that reports it keeps the type.
    private static ArgumentException Refused(string message, string ruleId) => SafetyRules.Attach(new ArgumentException(message), ruleId);

    /// <summary>The reason of a change whose act stopped before its first write on a waivable rule (SPEC/11 §2.3 item 4).</summary>
    internal const string WaiverFoundAtAct = "waiver-found-at-act";

    /// <summary>A waiver a change's mode decides, with the earlier change it was carried from (SPEC/11 §2.3 item 4), if any.</summary>
    private sealed record ModeWaiver(SafetyWaiver Waiver, string? CarriedFrom)
    {
        public ChangeWaiver Record(string decision) =>
            ChangeWaiver.From(Waiver, CarriedFrom is null ? RuleDiscovery.Preflight : RuleDiscovery.Act, decision, CarriedFrom);
    }

    /// <summary>How long after it stopped an earlier change's act waivers can be carried with priorChangeId (SPEC/11 §2.3 item 4).</summary>
    internal static readonly TimeSpan CarryWindow = TimeSpan.FromMinutes(30);

    private readonly HashSet<string> _carriedPriors = new(StringComparer.Ordinal);

    // SPEC/11 §2.3 item 4: the act waivers of an earlier change of this session that stopped before its first write, which a
    // resubmission with priorChangeId carries into its preflight. The resubmission must bind the same arguments (code, targets,
    // effect, params, output folder, new document and configuration), within CarryWindow, and each stop is carried once. Returns
    // null with the reason otherwise.
    private SafetyWaiver[]? CarriedActWaivers(string priorChangeId, AgentSession session, AgentWriteRequest current, out string refusal)
    {
        refusal = $"priorChangeId must name a change of this session that stopped before its first write with reason {WaiverFoundAtAct}.";
        if (changes.Find(priorChangeId) is not { Stage: ChangeStage.Done, Outcome: "not_confirmed", Report: { } report } prior ||
            prior.Owner.SessionId != session.SessionId || ReceiptText(report, "reason") != WaiverFoundAtAct ||
            report[SafetyRefusals.WaiversField] is not JsonArray { Count: > 0 } listed)
            return null;
        if (time.GetUtcNow() - prior.Stages[^1].At > CarryWindow)
        {
            refusal = $"Change {priorChangeId} stopped more than {CarryWindow.TotalMinutes:0} minutes ago. Submit the request again without priorChangeId.";
            return null;
        }
        if (!prior.Request.TryGetProperty("scope", out var scope) || !SameBoundArguments(scope, current))
        {
            refusal = $"A resubmission with priorChangeId must repeat change {priorChangeId}'s code, targets, effects, params and output folder exactly.";
            return null;
        }
        lock (_carriedPriors)
        {
            if (_carriedPriors.Contains(priorChangeId) || changes.WasCarried(priorChangeId))
            {
                refusal = $"Change {priorChangeId}'s waivers were already carried by another request; each stop is carried once.";
                return null;
            }
            _carriedPriors.Add(priorChangeId);
        }
        var waivers = new List<SafetyWaiver>();
        foreach (var item in listed)
        {
            if (item is not JsonObject waiver || ReceiptText(waiver, "ruleId") is not { } rule || ReceiptText(waiver, "message") is not { } message ||
                waiver["targets"] is not JsonArray targets)
                return null;
            var candidate = new SafetyWaiver(rule, [.. targets.Select(target => target?.GetValue<string>() ?? "")], message);
            if (!candidate.IsValid())
                return null;
            waivers.Add(candidate);
        }
        return [.. waivers];
    }

    // The arguments a carried waiver was found for: those that decide what the act touches.
    private static bool SameBoundArguments(JsonElement priorScope, AgentWriteRequest current)
    {
        AgentWriteRequest prior;
        try { prior = AgentWriteRequest.Parse(priorScope); }
        catch (ArgumentException) { return false; }
        return string.Equals(prior.Code, current.Code, StringComparison.Ordinal) && prior.Effect == current.Effect &&
            prior.Targets.SequenceEqual(current.Targets, PathIdentity.Comparer) &&
            PathIdentity.Comparer.Equals(prior.OutputFolder ?? "", current.OutputFolder ?? "") &&
            JsonNode.DeepEquals(prior.Params, current.Params) && prior.NewDocument == current.NewDocument &&
            prior.ActiveConfiguration == current.ActiveConfiguration;
    }

    // Whether a plan waiver is one the request carried up front (same rule and targets), rather than one its preflight found.
    private static bool IsCarried(SafetyWaiver waiver, SafetyWaiver[]? carried) =>
        carried?.Any(item => item.RuleId == waiver.RuleId && item.Targets.Count == waiver.Targets.Count &&
            item.Targets.All(target => waiver.Targets.Contains(target, StringComparer.OrdinalIgnoreCase))) == true;

    private static bool HasAgentFileCapability(SupervisorSnapshot snapshot, InstanceRef instance, string? generation, string capability) =>
        snapshot.Attached == instance && snapshot.WorkerGeneration == generation && WriteCapabilityStatus.SupportsAgentFileCapability(snapshot, capability);

    private static bool UsesAgentFileRestore(ChangeRecord record) =>
        AgentApproval(record)?.Plan.Recovery(record.Id) is not null ||
        record.Tool == UndoTool && record.Request.TryGetProperty("agentFileRestore", out var restore) && restore.ValueKind == JsonValueKind.True;

    private static bool IsScopedChange(ChangeRecord record) =>
        record.Tool is AgentWriteArguments.CheckpointTool or AgentWriteArguments.CleanupTool ||
        record.Tool == UndoTool && record.Request.TryGetProperty("agentFileRestore", out var restore) && restore.ValueKind == JsonValueKind.True ||
        record.Tool == SnippetRequest.Tool && record.Request.TryGetProperty("original", out var original) &&
        original.ValueKind == JsonValueKind.Object && original.TryGetProperty("writeContract", out var contract) &&
        contract.ValueKind == JsonValueKind.String && contract.GetString() == AgentWriteArguments.Contract;

    private static AgentWriteActRequest? AgentApproval(ChangeRecord record) =>
        IsScopedChange(record) && record.Tool == SnippetRequest.Tool && record.Approval is { } approval
            ? AgentWriteActRequest.Parse(approval) : null;

    private void FinishInterruptedScoped(ChangeRecord record, ToolResult result, string? outcome = null)
    {
        var approval = AgentApproval(record);
        var dispatched = record.Stages.Any(step => step.Stage == ChangeStage.Acting);
        var body = result.ToJson();
        if (record.Interruption is { } interruption)
            body["interruption"] ??= interruption.DeepClone();
        var restored = outcome == "restored";
        var recoveryStage = body["recovery"] is JsonObject recovery ? ReceiptText(recovery, "stage") : null;
        body["actDispatched"] = dispatched;
        body["requestedWriteCompleted"] = false;
        body["stage"] = restored ? "restored" : ChangeHistory.StageName(record.Stage);
        var canUndo = dispatched && (outcome is null or "verify_incomplete") &&
            record.Stage == ChangeStage.Verifying && approval is not null &&
            HasAgentBackupManifest(record.Id, approval.Plan);
        var original = record.Request.TryGetProperty("original", out var request) && request.ValueKind == JsonValueKind.Object
            ? request : record.Request;
        var revision = approval?.Plan.Revision ?? ElementText(record.Request, "revision");
        var route = approval?.Plan.Route ?? record.Tool switch
        {
            UndoTool => "backup-restore",
            AgentWriteArguments.CleanupTool => "owned-untitled-part-close",
            AgentWriteArguments.CheckpointTool => "live-document-checkpoint",
            _ => IntendedRoute(ElementText(original, "effects") ?? "", ElementText(original, "newDocument"),
                original.TryGetProperty("params", out var parameters) && parameters.ValueKind == JsonValueKind.Object &&
                    parameters.TryGetProperty("fileName", out var leaf) ? JsonNode.Parse(leaf.GetRawText()) : null),
        };
        body["route"] = route;
        if (record.Approval is { } approved)
            body["planHash"] = approval?.PlanHash ?? ElementText(approved, "planHash");
        if (record.Tool == SnippetRequest.Tool)
        {
            body["writeContract"] = AgentWriteArguments.Contract;
            body["recoveryPolicy"] = ElementText(original, "recoveryPolicy");
            body["recoveryGuarantee"] = restored ? "verified-baseline-restored" :
                canUndo ? "backup-restore" : dispatched ? "retain-artifacts" : "no-act";
        }
        if (dispatched && Directory.Exists(Path.Combine(backupsDirectory, record.Id)))
            body["backupDir"] ??= Path.Combine(backupsDirectory, record.Id);
        if (approval?.Plan.Destination is { } destination)
            body["destination"] = destination;

        if (approval?.Plan is { Route: AgentWritePlan.FirstSaveSet } saveSet)
        {
            body["files"] = FirstSaveSetProgress(record.Id, saveSet, approval.PlanHash, dispatched);
            AddSaveSetStop(body, record.Id, saveSet, approval.PlanHash, completed: false);
            if (dispatched)
                body["outputObservation"] = AgentFirstSaveSetScope.OutputObservation;
        }
        var originalError = (body["interruption"] as JsonObject)?["error"] as JsonObject;
        if (originalError is null && recoveryStage is null)
            originalError = body["error"] as JsonObject;
        var reason = originalError is null ? "The requested write could not be verified." :
            ReceiptText(originalError, "message") ?? "The requested write could not be verified.";
        var untouched = body["recovery"]?["nothingPublished"] is JsonValue published && published.TryGetValue<bool>(out var nothing) && nothing;
        var unresolved = body["unreconciledFindings"] is JsonArray { Count: > 0 };
        var next = untouched ? unresolved
                ? "Nothing was published, but other watched state remains unresolved. Inspect the changed document first: it may hold " +
                    "an unsaved change. Then fix the original failure before submitting a new attempt."
                : "Nothing was published. Fix the original failure before submitting a new attempt." :
            restored ? "The requested edit did not complete. Inspect the restored baseline and fix the original failure before submitting a new attempt." :
            canUndo ? "Inspect the retained output and request a separately confirmed sw_undo_change if you need to restore the backup." :
            dispatched ? "Inspect the retained state and recovery evidence before deciding on a new attempt." :
            "Check the attachment and submit a fresh preflight if the write is still needed.";
        var targets = approval?.Plan.Request.Targets ??
            (original.TryGetProperty("targets", out var selected) && selected.ValueKind == JsonValueKind.Array
                ? selected.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).ToArray()
                : []);
        var diagnostic = Diagnostic(revision, route, targets, dispatched ? "interruption" : "request",
            reason, next, approval?.Plan.Request.OutputFolder ?? ElementText(original, "outputFolder"));
        diagnostic["recoveryStage"] = recoveryStage;
        diagnostic["originalFailure"] = originalError?.DeepClone();
        body["diagnostic"] = diagnostic;
        var final = ToolResult.FromPersisted(body, result.Error);
        if (canUndo)
            final = WithUndoRoute(final, record.Id);
        changes.Finish(record.Id, record.Stage, outcome ?? (dispatched ? "partial" : "cancelled"), canUndo, final);
    }

    private static string? ElementText(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static ToolResult LegacyPreflightDiagnostic(RunningWrite running, ToolResult check)
    {
        if (running.Agent is not null || running.Cleanup is not null ||
            running.Job.Request.Tool is not (DocumentWriteInspection.Tool or WritePreflightRequest.Tool))
            return check;
        var inspection = running.Job.Request.Tool == DocumentWriteInspection.Tool;
        var route = inspection ? running.Original.TryGetProperty("newDocument", out var type)
            && type.GetString() is { } kind ? "isolated-" + kind + "-creation" : "live-document-write" :
            running.Export?.NativeEdit is null ? "closed-part-step-export" : "closed-native-edit";
        var targets = running.Export?.Targets.ToArray() ??
            (running.Original.TryGetProperty("targets", out var supplied) ?
                supplied.EnumerateArray().Select(item => item.GetString()!).ToArray() : []);
        var body = check.ToJson();
        body["actDispatched"] = false;
        body["inspectionOnly"] = inspection;
        body["diagnostic"] = Diagnostic(running.Revision, route, targets, "request",
            body["error"]?["message"]?.GetValue<string>() ?? "Preflight did not establish a supported write route.",
            "Check sw_status.writeCapabilities and choose an eligible scope.", running.Export?.OutputFolder);
        return ToolResult.FromPersisted(body, check.Error);
    }

    private bool HasAgentBackupManifest(string id, AgentWritePlan plan, JsonObject? verifiedReceipt = null)
    {
        if (plan.Evidence["files"] is not { } evidence || ClosedStepInputs.Read(evidence) is not { } expected ||
            ReadEvidence(Path.Combine(backupsDirectory, id, "manifest.json")) is not { } manifest)
            return false;
        var stage = ReceiptText(manifest, "stage");
        var backupIdentity = ParseEvidence<WriteFileIdentity>(manifest["backupDirectoryIdentity"]);
        var outputIdentity = ParseEvidence<WriteFileIdentity>(manifest["outputDirectoryIdentity"]);
        var source = ParseEvidence<WriteFileState>(manifest["sourceState"]);
        var sourceBackup = ParseEvidence<WriteFileState>(manifest["sourceBackup"]);
        var original = ParseEvidence<WriteFileState>(manifest["original"]);
        var backup = ParseEvidence<WriteFileState>(manifest["originalBackup"]);
        var published = ParseEvidence<WriteFileState>(manifest["staged"]);
        return ReceiptText(manifest, "changeId") == id &&
            (stage == "verified" || stage == "published" && verifiedReceipt is null) &&
            PathIdentity.Comparer.Equals(ReceiptText(manifest, "destination"), plan.Destination) &&
            PathIdentity.Comparer.Equals(ReceiptText(manifest, "source"), expected.Source) &&
            outputIdentity == expected.OutputIdentity && backupIdentity is not null && backupIdentity != outputIdentity &&
            backupIdentity.Volume == outputIdentity?.Volume &&
            manifest["removesDestination"] is JsonValue removes && removes.TryGetValue<bool>(out var removesDestination) && !removesDestination &&
            source == expected.SourceState && IsIndependentCopy(sourceBackup, expected.SourceState) &&
            original == expected.ExistingOutput && (original is null ? backup is null : IsIndependentCopy(backup, original)) &&
            published is { Length: > 0 } && published.Identity != expected.SourceState.Identity && published.Identity != original?.Identity &&
            IsSha256(published.Sha256) &&
            (verifiedReceipt is null ||
                PathIdentity.Comparer.Equals(ReceiptText(verifiedReceipt, "destination"), plan.Destination) &&
                PathIdentity.Comparer.Equals(ReceiptText(verifiedReceipt, "backupDir"), Path.Combine(backupsDirectory, id)) &&
                ParseEvidence<WriteFileState>(verifiedReceipt["staged"]) == published);
    }

    private static bool IsIndependentCopy(WriteFileState? copy, WriteFileState source) =>
        copy is not null && copy.Identity != source.Identity && copy.Length == source.Length && copy.Sha256 == source.Sha256;

    private ToolResult FinishCheckpoint(RunningWrite running, string reference, ToolResult result)
    {
        var receipt = result.ToJson();
        if (result.Ok && (receipt["truncated"] is not null ||
            !MatchesCheckpoint(receipt, reference, Path.Combine(backupsDirectory, "checkpoints"))))
            result = ToolResult.Failure(ErrorCode.VerifyIncomplete, "The worker did not return a complete verified checkpoint for the requested document.")
                .WithField("observation", receipt);
        return FinishScopedAct(running, ChangeStage.Preflight, result,
            outcome: result.Ok ? "checkpointed" : running.Job.EndedWorker is { Quitting: true } ? "cancelled" : "failed");
    }

    // The checkpoint holds the approved document. SPEC/12: a repeated capture holds it under the update stamp it moved to, which the
    // receipt must report, from the approved number to the captured one. It may hold the save flag on where the approval had it off,
    // reported as that. Everything else is equal.
    private static bool MatchesCapturedState(AgentDocumentState approved, AgentDocumentState captured, JsonNode? repeated) =>
        captured == approved ||
        repeated is JsonObject move && Is(move["stampBefore"], approved.Stamp) && Is(move["stampAfter"], captured.Stamp) &&
        (captured with { Stamp = approved.Stamp } == approved ||
            !approved.Dirty && captured.Dirty && Is(move["saveFlagBefore"], false) && Is(move["saveFlagAfter"], true) &&
            captured with { Stamp = approved.Stamp, Dirty = false } == approved);

    private static bool Is<T>(JsonNode? node, T expected) =>
        node is JsonValue value && value.TryGetValue<T>(out var found) && EqualityComparer<T>.Default.Equals(found, expected);

    private bool MatchesLiveWriteReceipt(string id, AgentWritePlan plan, JsonObject receipt)
    {
        if (plan.Route == AgentWritePlan.LiveAssemblyEdit)
            return receipt["truncated"] is null &&
                ParseEvidence<AgentDocumentState>(plan.Document) is { } assemblyBefore &&
                ParseEvidence<AgentDocumentState>(receipt["document"]) is { Type: 2, Visible: true } currentAssembly &&
                assemblyBefore.DocumentRef == currentAssembly.DocumentRef && assemblyBefore.Configuration == currentAssembly.Configuration &&
                PathIdentity.Comparer.Equals(assemblyBefore.Path, currentAssembly.Path) &&
                receipt["checkpoint"] is JsonObject assemblyCheckpoint &&
                ParseEvidence<AgentDocumentState>(assemblyCheckpoint["document"]) is { } captured &&
                MatchesCapturedState(assemblyBefore, captured, receipt["checkpointRepeated"]) &&
                ReceiptText(receipt, "checkpointId") == ReceiptText(assemblyCheckpoint, "checkpointId") &&
                MatchesCheckpoint(assemblyCheckpoint, assemblyBefore.DocumentRef, Path.Combine(backupsDirectory, id), type: 2) &&
                receipt["created"] is JsonObject && receipt["removed"] is JsonObject && receipt["changed"] is JsonObject &&
                receipt["moved"] is JsonArray && receipt["returned"] is JsonArray;
        if (plan.Route is not (AgentWritePlan.LiveEdit or AgentWritePlan.LiveSave or AgentWritePlan.FirstSave))
            return true;
        var root = Path.Combine(backupsDirectory, id);
        // SPEC/11 §6.5 item 2: one receipt shape per recovery level, and only the level the plan declared.
        var level = plan.EffectiveRecoveryLevel;
        var verified = level == RecoveryLevels.VerifiedCheckpoint;
        var checkpoint = receipt["checkpoint"] as JsonObject;
        if (receipt["truncated"] is not null || ReceiptText(receipt, "route") != plan.Route ||
            ParseEvidence<AgentDocumentState>(plan.Document) is not { } prior ||
            ParseEvidence<AgentDocumentState>(receipt["document"]) is not { Type: 1 } current ||
            current.Visible != prior.Visible || !current.Visible && plan.Route != AgentWritePlan.LiveEdit ||
            current.DocumentRef != prior.DocumentRef || current.Configuration != prior.Configuration ||
            receipt["verification"] is not JsonObject checks || !Flag(checks, "bystandersPreserved"))
            return false;
        var recoveryMatches = level switch
        {
            RecoveryLevels.VerifiedCheckpoint => checkpoint is not null && receipt["unverifiedCopy"] is null &&
                ParseEvidence<AgentDocumentState>(checkpoint["document"]) == prior &&
                ReceiptText(receipt, "checkpointId") == ReceiptText(checkpoint, "checkpointId") &&
                MatchesCheckpoint(checkpoint, prior.DocumentRef, root),
            RecoveryLevels.UnverifiedCopy => checkpoint is null && receipt["checkpointId"] is null &&
                MatchesUnverifiedCopy(receipt["unverifiedCopy"], prior.DocumentRef, root),
            RecoveryLevels.DiskBackup or RecoveryLevels.None => checkpoint is null && receipt["checkpointId"] is null &&
                receipt["unverifiedCopy"] is null,
            _ => false,
        };
        if (!recoveryMatches)
            return false;
        if (plan.Route == AgentWritePlan.LiveEdit)
            return PathIdentity.Comparer.Equals(current.Path, prior.Path) && Flag(checks, "savedFilesPreserved") &&
                (level != RecoveryLevels.DiskBackup || IsUnder(ReceiptText(receipt, "diskBackup"), root)) &&
                MatchesLoadedPartReceipt(plan, receipt, checks);

        var firstSave = plan.Route == AgentWritePlan.FirstSave;
        var witness = ReadEvidence(Path.Combine(root, firstSave ? "agent-first-save-observed.json" : "agent-live-save-observed.json"));
        var observed = ParseEvidence<AgentDocumentState>(witness?["document"]);
        var saved = ParseEvidence<WriteFileState>(witness?["file"]);
        var savedCopy = ReceiptText(receipt, "savedVerificationCopy");
        if (witness is null || observed is not { Dirty: false, Visible: true } || current.Dirty ||
            observed.DocumentRef != current.DocumentRef || observed.Configuration != prior.Configuration ||
            !PathIdentity.Comparer.Equals(observed.Path, plan.Destination) ||
            !PathIdentity.Comparer.Equals(current.Path, plan.Destination) ||
            !PathIdentity.Comparer.Equals(ReceiptText(receipt, "nativePath"), plan.Destination) ||
            !PathIdentity.Comparer.Equals(ReceiptText(witness, "nativePath"), plan.Destination) ||
            ReceiptText(witness, "previousDocumentRef") != prior.DocumentRef ||
            ReceiptText(witness, "checkpointId") != (verified ? ReceiptText(checkpoint!, "checkpointId") : null) ||
            !PathIdentity.Comparer.Equals(ReceiptText(witness, "checkpointCopy"), verified ? ReceiptText(checkpoint!, "copyPath") : null) ||
            saved is not { Length: > 0 } || !IsSha256(saved.Sha256) || ReceiptText(receipt, "nativeSha256") != saved.Sha256 ||
            string.IsNullOrWhiteSpace(savedCopy) || !ClosedStepPlan.IsPartLeaf(Path.GetFileName(savedCopy)) ||
            !PathIdentity.Comparer.Equals(Path.GetDirectoryName(savedCopy), root) || !Flag(checks, "nativeStageIndependentlyReopened"))
            return false;
        if (firstSave)
        {
            var priorFiles = ParseEvidence<WriteOutputEntry[]>(plan.Evidence["outputTree"]);
            var replacing = priorFiles?.Any(entry => PathIdentity.Comparer.Equals(entry.RelativePath, Path.GetFileName(plan.Destination))) == true;
            var replacedArchive = ReceiptText(receipt, "previousDestinationBackup");
            // Reduced verification (SPEC/11 §6.5): the body count and solid compared, and the receipt names what was skipped.
            var contentChecks = plan.VerificationReduced
                ? Flag(checks, "bodyCountAndSolidMatched") && checks["featureSketchAndBodyEvidenceMatched"] is null &&
                    ParseEvidence<string[]>(checks["skippedComparisons"]) is { } skipped && skipped.SequenceEqual(plan.SkippedComparisons!)
                : Flag(checks, "featureSketchAndBodyEvidenceMatched");
            return prior.Path.Length == 0 && ReceiptText(receipt, "previousDocumentRef") == prior.DocumentRef &&
                ReceiptText(receipt, "documentRef") == current.DocumentRef && Flag(checks, "stateRemapVerified") && contentChecks &&
                (replacing ? PathIdentity.Comparer.Equals(Path.GetDirectoryName(replacedArchive), root) : replacedArchive is null);
        }
        var diskBackup = ReceiptText(receipt, "diskBackup");
        return ParseEvidence<WriteFileState>(plan.Evidence["disk"]) is { } original && original.Identity == saved.Identity &&
            PathIdentity.Comparer.Equals(Path.GetDirectoryName(diskBackup), root);
    }

    // SPEC/11 §6.4 item 3: a part edited in place reports the referencing documents it rebuilt and the ones that turned dirty, all of
    // them documents the plan named (the referencing assemblies and the documents derived from the part), and that the health check
    // passed. A plan without referencing documents reports neither.
    private static bool MatchesLoadedPartReceipt(AgentWritePlan plan, JsonObject receipt, JsonObject checks)
    {
        if (plan.Evidence["loadedPart"] is null)
            return receipt["dirtiedReferencing"] is null && receipt["referencingRebuilt"] is null;
        if (LoadedPartReferencing(plan) is not { } referencing)
            return false;
        // The documents rebuilt once, in the plan's order (LoadedPartRebuildOrder). Any referencing document may turn dirty.
        var named = referencing.Select(document => document.Path.Length != 0 ? document.Path : "doc:" + document.Title).ToArray();
        // Guarded's untouched dependents are reported as stale, every one of them, and none was dirtied (SPEC/11 §6.4 item 7).
        if (LeavesDependents(plan) && !(ParseEvidence<string[]>(receipt["staleReferencing"]) is { } stale &&
                stale.ToHashSet(PathIdentity.Comparer).SetEquals(named) && ParseEvidence<string[]>(receipt["dirtiedReferencing"]) is { Length: 0 }))
            return false;
        return Flag(checks, "healthPreserved") && LoadedPartRebuildOrder(plan) is { } order &&
            ParseEvidence<string[]>(receipt["referencingRebuilt"]) is { } rebuilt && rebuilt.SequenceEqual(order, PathIdentity.Comparer) &&
            ParseEvidence<string[]>(receipt["dirtiedReferencing"]) is { } dirtied && dirtied.All(item => named.Contains(item, PathIdentity.Comparer));
    }

    // SPEC/11 §6.5: an unverified copy of the target lies in the change's backup folder with its record beside it, and both agree.
    private static bool MatchesUnverifiedCopy(JsonNode? node, string documentRef, string root)
    {
        if (ParseEvidence<AgentUnverifiedCopy>(node) is not { } copy || copy.DocumentRef != documentRef || !IsSha256(copy.Sha256) ||
            copy.Length <= 0 || !PathIdentity.Comparer.Equals(Path.GetDirectoryName(copy.CopyPath), Path.Combine(root, AgentUnverifiedCopy.Folder)))
            return false;
        return ParseEvidence<AgentUnverifiedCopy>(ReadEvidence(copy.CopyPath + AgentUnverifiedCopy.RecordSuffix)) == copy;
    }

    private static bool IsUnder(string? path, string root) =>
        !string.IsNullOrWhiteSpace(path) && PathIdentity.Comparer.Equals(Path.GetDirectoryName(path), root);

    private bool MatchesCleanupReceipt(AgentCleanupPlan plan, string changeId, JsonObject receipt)
    {
        if (plan.AssemblyEditEvidence is not null)
            return receipt["truncated"] is null && ReceiptText(receipt, "route") == plan.Route &&
                ReceiptText(receipt, "recoveryGuarantee") == plan.RecoveryGuarantee &&
                receipt["checkpoint"] is JsonObject assemblyCheckpoint &&
                ReceiptText(receipt, "checkpointId") == ReceiptText(assemblyCheckpoint, "checkpointId") &&
                ParseEvidence<AgentDocumentState>(assemblyCheckpoint["document"]) == plan.Artifact.Document &&
                MatchesCheckpoint(assemblyCheckpoint, plan.Artifact.Document.DocumentRef, Path.Combine(backupsDirectory, changeId), type: 2) &&
                receipt["artifacts"] is JsonArray { Count: 1 } objects && objects[0] is JsonObject artifact &&
                ReceiptText(artifact, "artifactRef") == plan.Artifact.ArtifactRef &&
                ReceiptText(artifact, "disposition") is "removed" or "partial" &&
                receipt["removed"] is JsonArray && receipt["retained"] is JsonArray;
        var scope = plan.OrderedArtifacts().ToArray();
        if (plan.Dispositions is not null)
            return MatchesWaivedCleanupReceipt(plan, changeId, receipt, scope);
        if (receipt["truncated"] is not null || ReceiptText(receipt, "route") != plan.Route ||
            ReceiptText(receipt, "recoveryGuarantee") != plan.RecoveryGuarantee ||
            receipt["artifacts"] is not JsonArray artifacts || artifacts.Count != scope.Length ||
            receipt["checkpoint"] is not JsonObject first ||
            ReceiptText(receipt, "checkpointId") != ReceiptText(first, "checkpointId") ||
            !(ParseEvidence<AgentCleanupRetention[]>(receipt["retainedArtifacts"]) ?? []).SequenceEqual(plan.RetainedArtifacts ?? []))
            return false;
        var copies = receipt["checkpoints"] as JsonArray ?? new JsonArray(first.DeepClone());
        if (copies.Count != scope.Length || !JsonNode.DeepEquals(first, copies[0]))
            return false;
        for (var index = 0; index < scope.Length; index++)
        {
            var approved = scope[index];
            if (artifacts[index] is not JsonObject removed || ReceiptText(removed, "artifactRef") != approved.ArtifactRef ||
                ReceiptText(removed, "disposition") != "closed" ||
                ParseEvidence<AgentDocumentState>(removed["document"]) != approved.Document ||
                copies[index] is not JsonObject checkpoint || ParseEvidence<AgentDocumentState>(checkpoint["document"]) != approved.Document ||
                !MatchesCheckpoint(checkpoint, approved.Document.DocumentRef, Path.Combine(backupsDirectory, changeId), approved.Document.Type))
                return false;
        }
        return true;
    }

    // SPEC/11 §6.6: with proof waived, each artifact closes after the copy its disposition names: a checked checkpoint, an unverified
    // copy, or none when the user confirmed closing without one. The receipt lists both kinds per artifact, in close order.
    private bool MatchesWaivedCleanupReceipt(AgentCleanupPlan plan, string changeId, JsonObject receipt, AgentDocumentArtifact[] scope)
    {
        var root = Path.Combine(backupsDirectory, changeId);
        if (receipt["truncated"] is not null || ReceiptText(receipt, "route") != plan.Route ||
            ReceiptText(receipt, "recoveryGuarantee") != plan.RecoveryGuarantee || ReceiptText(receipt, "recoveryLevel") != plan.RecoveryLevel ||
            receipt["artifacts"] is not JsonArray artifacts || artifacts.Count != scope.Length ||
            receipt["checkpoints"] is not JsonArray checkpoints || checkpoints.Count != scope.Length ||
            receipt["unverifiedCopies"] is not JsonArray copies || copies.Count != scope.Length ||
            !(ParseEvidence<AgentCleanupRetention[]>(receipt["retainedArtifacts"]) ?? []).SequenceEqual(plan.RetainedArtifacts ?? []))
            return false;
        for (var index = 0; index < scope.Length; index++)
        {
            var approved = scope[index];
            var disposition = plan.DispositionOf(approved.ArtifactRef);
            if (artifacts[index] is not JsonObject closed || ReceiptText(closed, "artifactRef") != approved.ArtifactRef ||
                ReceiptText(closed, "disposition") != "closed" || ParseEvidence<AgentDocumentState>(closed["document"]) != approved.Document)
                return false;
            var matches = disposition.Copy switch
            {
                AgentCleanupDisposition.Checked => checkpoints[index] is JsonObject checkpoint && copies[index] is null &&
                    ParseEvidence<AgentDocumentState>(checkpoint["document"]) == approved.Document &&
                    MatchesCheckpoint(checkpoint, approved.Document.DocumentRef, root, approved.Document.Type),
                AgentCleanupDisposition.Unverified => checkpoints[index] is null &&
                    MatchesUnverifiedCopy(copies[index], approved.Document.DocumentRef, Path.Combine(root, AgentUnverifiedCopy.CleanupFolder(index))),
                AgentCleanupDisposition.NoCopy => checkpoints[index] is null && copies[index] is null,
                _ => false,
            };
            if (!matches)
                return false;
        }
        return true;
    }

    private static bool MatchesCheckpoint(JsonObject receipt, string reference, string root, int type = 1)
    {
        var checkpoint = ParseEvidence<AgentDocumentCheckpoint>(receipt);
        if (checkpoint?.Document is not { Visible: true } document || document.Type != type || document.DocumentRef != reference ||
            string.IsNullOrWhiteSpace(document.Title) || string.IsNullOrWhiteSpace(document.Configuration) ||
            receipt["document"] is not JsonObject observed || observed["dirty"] is not JsonValue || observed["stamp"] is not JsonValue ||
            checkpoint.CheckpointId is not { Length: 43 } id || !id.StartsWith("checkpoint-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(id.AsSpan(11), "N", out _) || !IsSha256(checkpoint.Sha256) || !IsSha256(checkpoint.LiveContentSha256) ||
            checkpoint.RecoveryGuarantee != "manual-recovery-from-checked-copy" &&
                (type != 2 || checkpoint.RecoveryGuarantee != "manual-assembly-copy") || checkpoint.VerifiedChecks is not { Count: > 0 } ||
            checkpoint.ObservationGaps is null || string.IsNullOrWhiteSpace(checkpoint.CopyPath) ||
            !string.Equals(Path.GetExtension(checkpoint.CopyPath), type == 2 ? ".sldasm" : ".sldprt", StringComparison.OrdinalIgnoreCase) ||
            !PathIdentity.Comparer.Equals(Path.GetFileNameWithoutExtension(checkpoint.CopyPath), id) ||
            !PathIdentity.Comparer.Equals(Path.GetDirectoryName(checkpoint.CopyPath), Path.Combine(root, id)))
            return false;
        var persisted = ParseEvidence<AgentDocumentCheckpoint>(ReadEvidence(Path.Combine(root, id, "checkpoint.json")));
        return persisted is not null && persisted.CheckpointId == id && persisted.Document == document &&
            persisted.Sha256 == checkpoint.Sha256 && persisted.LiveContentSha256 == checkpoint.LiveContentSha256 &&
            persisted.RecoveryGuarantee == checkpoint.RecoveryGuarantee && persisted.SourceDisk == checkpoint.SourceDisk &&
            PathIdentity.Comparer.Equals(persisted.CopyPath, checkpoint.CopyPath) &&
            persisted.VerifiedChecks?.SequenceEqual(checkpoint.VerifiedChecks) == true &&
            persisted.ObservationGaps?.SequenceEqual(checkpoint.ObservationGaps) == true;
    }

    private static T? ParseEvidence<T>(JsonNode? evidence) where T : class
    {
        try { return evidence?.Deserialize<T>(JsonSerializerOptions.Web); }
        catch (JsonException) { return null; }
    }

    private static JsonObject? ReadEvidence(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return JsonNode.Parse(stream) as JsonObject;
        }
        catch (Exception error) when (IsLedgerFailure(error)) { return null; }
    }

    private ToolResult FinishScopedAct(RunningWrite running, ChangeStage stage, ToolResult report, bool canUndo = false,
        string? outcome = null)
    {
        var body = report.ToJson();
        var crossedAct = stage is ChangeStage.Acting or ChangeStage.Verifying;
        body["actDispatched"] = crossedAct;
        if (!report.Ok)
        {
            body["requestedWriteCompleted"] = false;
            body["stage"] ??= ChangeHistory.StageName(stage);
        }
        if (running.AgentPlan is { } planned)
        {
            body["route"] ??= planned.Route;
            body["planHash"] ??= running.Boundary?.PlanSha256 ?? planned.ComputeHash();
        }
        if (running.Agent is { } write)
        {
            body["writeContract"] = AgentWriteArguments.Contract;
            body["recoveryPolicy"] = write.RecoveryPolicy;
            body["recoveryGuarantee"] = crossedAct
                ? canUndo ? "backup-restore" :
                    body["recoveryGuarantee"]?.DeepClone() ?? (JsonNode?)JsonValue.Create("retain-artifacts")
                : "no-act";
            if (!report.Ok)
                AddStateDiagnostic(running, body, write);
        }
        if (!report.Ok && body["diagnostic"] is null)
        {
            var message = body["error"]?["message"]?.GetValue<string>() ?? "The worker did not verify this request.";
            var route = running.AgentPlan?.Route ?? (running.Agent is { } agent
                ? ReportedRoute(message) ?? IntendedRoute(agent.Effect, agent.NewDocument, agent.Params["fileName"]) :
                running.Cleanup is not null ? running.CleanupPlan?.Route ?? "owned-untitled-part-close" : "live-document-checkpoint");
            var targets = running.Agent?.Targets ?? (running.Cleanup is { } cleanup
                ? [.. cleanup.PriorChangeId is { } prior ? [prior] : Array.Empty<string>(), .. cleanup.ArtifactRefs]
                : running.CheckpointRef is { } reference ? [reference] : []);
            // Approval could have let the attempt proceed only when it stopped at the confirmation itself: the plan passed
            // preflight and the user declined, the confirmation expired or could not be shown, or the owner cancelled it.
            var atApproval = stage == ChangeStage.Confirming && report.Error is ErrorCode.NotConfirmed or ErrorCode.Cancelled;
            var next = crossedAct ? "Poll sw_change for evidence and inspect surviving state before planning a new attempt." :
                atApproval ? ApprovalNextStep(report.Error, message) :
                running.Cleanup is not null ? "Inspect the originating change with sw_change. Cleanup requires current ownership evidence for the exact artifact." :
                running.CheckpointRef is not null ? "Use sw_describe_document to identify the current live part and check checkpoint support for its scope." :
                "Check the failing prerequisite and submit a fresh preflight if the scope changes.";
            body["diagnostic"] = Diagnostic(running.Revision, route, targets,
                stage == ChangeStage.Confirming ? "approval" : crossedAct ? "verification" :
                    stage == ChangeStage.Backup && message.Contains("changed after", StringComparison.OrdinalIgnoreCase) ? "scope-drift" : "request",
                message, next, running.Agent?.OutputFolder, atApproval);
        }
        if (crossedAct && !report.Ok)
        {
            if (body["retainedArtifacts"] is null && body["findings"] is JsonArray findings)
                body["retainedArtifacts"] = new JsonArray([.. findings.OfType<JsonObject>()
                    .Where(finding => ReceiptText(finding, "kind") == "artifactRetained")
                    .GroupBy(finding => ReceiptText(finding, "path"), StringComparer.Ordinal)
                    .Select(group => group.Last())
                    .Select(finding => (JsonNode)new JsonObject
                    {
                        ["artifactRef"] = ReceiptText(finding, "path"),
                        ["detail"] = ReceiptText(finding, "detail"),
                    })]);
            if (Directory.Exists(Path.Combine(backupsDirectory, running.Id)))
                body["backupDir"] ??= Path.Combine(backupsDirectory, running.Id);
        }
        report = ToolResult.FromPersisted(body, report.Error);
        if (canUndo)
            report = WithUndoRoute(report, running.Id);
        if (crossedAct && running.AgentPlan is { Route: AgentWritePlan.CreatePart or AgentWritePlan.CreateAssembly })
            RememberOwnedCaptures(running);
        var final = changes.Finish(running.Id, stage,
            outcome ?? (report.Ok ? "success" : crossedAct ? "partial" :
                report.Error == ErrorCode.Cancelled ? "cancelled" : "failed"), canUndo, report).ToResult();
        lock (_gate)
            ReleaseFinishedAssemblyLifetime(running, final.Ok, body);
        return final;
    }

    // The attempt passed preflight and stopped at its confirmation: say why, and what the agent may do next.
    private static string ApprovalNextStep(ErrorCode? error, string message) =>
        error == ErrorCode.Cancelled
            ? "The change was cancelled while it waited for confirmation, by its owner or because its session ended. Submit it again only if it is still wanted."
            : message.EndsWith(DeclinedEnding, StringComparison.Ordinal)
            ? SafetyRefusals.DeclinedNextStep
            : message.EndsWith(ExpiredEnding, StringComparison.Ordinal)
            ? "The confirmation expired before the user answered. Tell the user, and submit again when they can answer the SW-Agent tray confirmation."
            : message.EndsWith(NotShownEnding, StringComparison.Ordinal)
            ? "SW-Agent could not show the confirmation. Ask the user to check that the SW-Agent tray is running, then submit again."
            : "The change stopped at confirmation. Ask the user before submitting it again.";

    private static void AddStateDiagnostic(RunningWrite running, JsonObject body, AgentWriteRequest write)
    {
        if (write.ExpectedState is not { } token || body["findings"] is not JsonArray findings)
            return;
        var stale = findings.OfType<JsonObject>().LastOrDefault(finding => ReceiptText(finding, "kind") == "staleState");
        if (stale is null || ReceiptText(stale, "detail") is not { } detail)
            return;
        var reason = body["error"]?["message"]?.GetValue<string>() ?? "The target state could not be verified.";
        body["diagnostic"] = Diagnostic(running.Revision,
            running.AgentPlan?.Route ?? IntendedRoute(write.Effect, write.NewDocument, write.Params["fileName"]),
            write.Targets, "stale-state", reason,
            "Run sw_query with observeDocument to remeasure and use the new stateToken in a fresh write request.", write.OutputFolder);
        body["expectedState"] = token;
        try
        {
            if (JsonNode.Parse(detail) is JsonObject evidence && ReceiptText(evidence, "expectedState") == token)
                body["observation"] = evidence["observed"]?.DeepClone();
        }
        catch (JsonException)
        {
            // The raw worker finding is retained when its detail is unavailable as structured JSON.
        }
    }

    private static string? ReportedRoute(string message)
    {
        var colon = message.IndexOf(':');
        if (colon <= 0)
            return null;
        return message[..colon] is AgentWritePlan.ClosedEdit or AgentWritePlan.LiveEdit or AgentWritePlan.LiveSave or AgentWritePlan.LiveAssemblyEdit or
            AgentWritePlan.CreatePart or AgentWritePlan.CreateAssembly or AgentWritePlan.FirstSave or AgentWritePlan.FirstSaveSet or AgentWritePlan.Export ? message[..colon] : null;
    }

    private static bool Flag(JsonObject? parent, string name) =>
        parent?[name] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    private static string IntendedRoute(AgentWriteArguments arguments) =>
        AgentFirstSaveSetScope.IsRequested(arguments.Effect, arguments.Parameters)
            ? AgentWritePlan.FirstSaveSet
            : IntendedRoute(arguments.Effect, arguments.NewDocument, arguments.Parameters["fileName"]);

    private static string IntendedRoute(string effect, string? newDocument, JsonNode? fileName) => effect switch
    {
        "edits-open-document" when newDocument == "assembly" => AgentWritePlan.CreateAssembly,
        "edits-open-document" when newDocument is not null => AgentWritePlan.CreatePart,
        "edits-open-document" => AgentWritePlan.LiveEdit,
        "modifies-models" => AgentWritePlan.ClosedEdit,
        _ when fileName is JsonValue assembly && assembly.TryGetValue<string>(out var name) && ClosedStepPlan.IsAssemblyLeaf(name) => AgentWritePlan.FirstSaveSet,
        _ when fileName is JsonValue value && value.TryGetValue<string>(out var leaf) && ClosedStepPlan.IsPartLeaf(leaf) => AgentWritePlan.FirstSave,
        _ => AgentWritePlan.Export,
    };

    private static ToolResult LegacyCreationDiagnostic(SupervisorSnapshot supervisor, string kind, string[] targets)
    {
        var blocker = WriteCapabilityStatus.AgentPartCreationBlocker(supervisor);
        var (reason, nextStep) = kind switch
        {
            "part" when blocker is null => (
                "Isolated part creation is available with writeContract: \"agent-v1\" and recoveryPolicy: \"agent-managed\". " +
                "On failure after creation, the study part is retained and named in the result. Use sw_cleanup_change to remove it.",
                "Resubmit the request with writeContract: \"agent-v1\" and recoveryPolicy: \"agent-managed\"."),
            "part" => (blocker!, WriteCapabilityStatus.UnavailableNextStep),
            _ => ($"Agent-v1 creation supports parts only. No legacy creation capability is available for {kind} documents.",
                "Check sw_status.writeCapabilities for supported document creation routes."),
        };
        // The legacy creation route is gone from this worker; the agent-v1 route is the replacement (diagnostic.nextStep).
        return WriteDiagnostic(supervisor.Connection?.Revision, AgentWritePlan.CreatePart, targets, "capability", reason, nextStep,
            ruleId: SafetyRules.PlumbingWorkerCapability);
    }

    internal static ToolResult WriteDiagnostic(string? revision, string route, string[] scope, string kind,
        string reason, string next, string? outputFolder = null, ErrorCode code = ErrorCode.PreflightFailed, string? capability = null,
        string? ruleId = null, string? ruleNextStep = null) =>
        AddWriteDiagnostic(SafetyRefusals.WithRule(ToolResult.Failure(code, reason), ruleId, ruleNextStep), revision, route, scope, kind,
            reason, next, outputFolder, capability);

    internal static ToolResult AddWriteDiagnostic(ToolResult result, string? revision, string route, string[] scope,
        string kind, string reason, string next, string? outputFolder = null, string? capability = null)
    {
        var diagnostic = Diagnostic(revision, route, scope, kind, reason, next, outputFolder);
        if (capability is not null)
            diagnostic["capability"] = capability;
        return result.WithField("actDispatched", JsonValue.Create(false)!).WithField("diagnostic", diagnostic);
    }

    private static JsonObject Diagnostic(string? revision, string route, string[] scope, string kind, string reason,
        string next, string? outputFolder, bool approvalCouldProceed = false) => new()
        {
            ["revision"] = revision,
            ["release"] = StepRevisionQualification.Release(revision),
            ["attemptedRoute"] = route,
            ["kind"] = kind,
            ["failingPrerequisite"] = reason,
            ["affectedScope"] = new JsonArray([.. scope.Select(target => (JsonNode?)JsonValue.Create(target))]),
            ["outputFolder"] = outputFolder,
            ["approvalCouldProceed"] = approvalCouldProceed,
            ["nextStep"] = next,
        };
}
