using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal static class AgentWritePreflight
{
    internal static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);

    internal static AgentWritePlan Inspect(AgentWriteRequest request, AttachedInstance instance, DataRoot data,
        CancellationToken cancel, string? saveSetChangeId = null, AgentFirstSaveSetScope? recheckSet = null,
        Action<AgentFirstSaveSetTarget?>? observingSetMember = null, StageTiming? saveSetTiming = null, OwnedStageGuard? saveSetStages = null,
        IStepScopeProbe? stepScope = null, AgentDocumentState? checkpointed = null,
        Action<AgentAssemblySnapshot>? observeAssembly = null,
        Func<AgentDocument, (bool, ReparseIdentity?, LoadedPartEdit?)>? standalone = null)
    {
        // SPEC/11 §2.3 item 1: where a check can continue past a relaxable rule that the request's waivable set allows, it records
        // a waiver here instead of throwing. The plan carries them, in its hash.
        var waivers = WaiverCollector.For(request);
        var stepExport = IsStepExport(request);
        var app = (ISldWorks)instance.App;
        if (request.Instance != new InstanceRef(instance.Pid, instance.Started))
            throw new IOException("The SolidWorks instance changed. Discover the new attachment first.");
        var revision = app.RevisionNumber();
        if (InteractivePrecheck.FindBusy(app, instance.Pid) is { } busy)
            throw new WritePreflight.BusyException($"SolidWorks cannot be inspected right now: {busy}");
        cancel.ThrowIfCancellationRequested();
        var evidence = new JsonObject();
        if (request.NewDocument is { } kind)
        {
            if (request.ExpectedState is not null)
                AgentDocuments.RequireMeasurement(app, null, request);
            if (kind == "assembly")
            {
                RequireRevision(AgentWritePlan.CreateAssembly);
                RequireManualRecovery(AgentWritePlan.CreateAssembly);
                return AgentAssemblyCreate.Inspect(request, instance, data, revision, cancel);
            }
            const string route = AgentWritePlan.CreatePart;
            if (kind != "part" || request.Effect != "edits-open-document" || request.Targets.Length != 0 ||
                request.OutputFolder is not null || request.ActiveConfiguration is not null)
                throw Block(route, "The isolated creation route requires a new part, no prior targets, and no file effects.");
            RequireRevision(route);
            RequireManualRecovery(route);
#if DEBUG
            if (AgentAcceptanceFixture.R3HeavyLease(request) is { } heavyLease)
            {
                var group = AgentAcceptanceFixture.InspectR3TemplateGroup(data, instance, heavyLease);
                if (AgentDocuments.Inventory(app).Length != 0 || app.GetDocumentCount() != 0)
                    throw Block(route, "The private heavy cleanup fixture requires an empty pinned CAD cohort.");
                using var directory = AgentAcceptanceFixture.PinR3Templates(group);
                foreach (var staged in group.Templates)
                    AgentAcceptanceFixture.RequireR3Template(directory, staged);
                evidence["r3HeavyTemplates"] = JsonSerializer.SerializeToNode(group.Templates, Wire);
                return new(request, route, revision, false, "retain-artifacts", null, null, null, evidence);
            }
#endif
            var template = Template(app);
            evidence["template"] = template;
            evidence["templateState"] = JsonSerializer.SerializeToNode(LivePartWritePreflight.ReadFile(template), Wire);
            return new(request, route, revision, false, "retain-artifacts", null, null, null, evidence);
        }

        if (AgentFirstSaveSetScope.IsRequested(request.Effect, request.Params))
        {
            RequireRevision(AgentWritePlan.FirstSaveSet);
            RequireManualRecovery(AgentWritePlan.FirstSaveSet);
            return AgentFirstSaveSet.Inspect(request, instance, data, revision, saveSetChangeId, recheckSet, observingSetMember, saveSetTiming, cancel, saveSetStages);
        }

        if (request.Targets is not [var target, ..])
            throw Block(request.Effect, "Supply exactly one independent part target for this route.");
        if (StepExportBatch.IsRequested(request.Effect, request.Params))
            return InspectExportBatch(request, instance, data, revision, waivers, stepScope, cancel);
        using var ui = new UiDocumentScope();
        var live = !Path.IsPathFullyQualified(target) || ui.Inventory(app).Any(document =>
            document.Path.Length != 0 && PathIdentity.Comparer.Equals(document.Path, target));
        using var resolved = live ? ResolveLive() : null;
        if (resolved?.Model is AssemblyDoc && request.Effect == "edits-open-document")
            return AgentAssemblyEditPreflight.Inspect(request, instance, data, resolved, cancel, observeAssembly);
        if (request.Targets.Length != 1)
            throw Block(request.Effect, "Supply exactly one independent part target for this route.");
        if (request.ExpectedState is not null)
            evidence["observation"] = AgentDocuments.RequireMeasurement(app, resolved, request).ToJson();
        // SPEC/11 §6.3 item 4: a STEP export whose live target is hidden, referenced by an open assembly or has external
        // references exports from the loaded model, without a checkpoint, once those rules are waived.
        var loadedExport = false;
        ReparseIdentity? reparse = null;
        // SPEC/11 §6.4: a live edit of a part that is hidden or referenced by visible open assemblies runs on the loaded model in
        // place once those rules are waived; its referencing assemblies are rebuilt and reported. SPEC/11 §6.5: on the live edit,
        // live save and first save routes, a checkpoint rule that is waived leaves the route a weaker recovery (weakened).
        LoadedPartEdit? referencing = null;
        var backupRoute = resolved is not null && !stepExport ? waivers : null;
        var weakened = false;
        if (resolved is not null)
        {
            // standalone: tests stand in for the walk, which needs running SolidWorks processes.
            (loadedExport, reparse, referencing) = standalone?.Invoke(resolved) ?? RequireStandaloneLive(resolved.Model, resolved.State.Path,
                instance, stepExport ? waivers : null, request.Effect == "modifies-models" ? waivers : null,
                request.Effect == "edits-open-document" ? waivers : null, cancel, request.Effect == "edits-open-document" ? request.Code : null);
            if (!loadedExport)
                weakened = RequireCheckpointPart(resolved, stepExport ? waivers : null, backupRoute, ref loadedExport);
            if (backupRoute is not null && !weakened)
                weakened = ProbeCheckpointContent(resolved, backupRoute, checkpointed, cancel);
            if (resolved.State.Path.Length != 0 && WritePreflight.Contains(WritePreflight.Resolve(data.Root), resolved.State.Path))
                throw Block(request.Effect, "The target is inside SW-Agent's private data. Save a separate user-owned copy first.",
                    SafetyRules.FloorPrivateDataRoot);
        }
        if (reparse is not null)
            evidence["reparse"] = JsonSerializer.SerializeToNode(reparse, Wire);
        var documentNode = resolved is null ? null : (JsonObject?)JsonSerializer.SerializeToNode(resolved.State, Wire);
        if (resolved is not null && request.ActiveConfiguration is { } expected && resolved.State.Configuration != expected)
            throw Block(request.Effect, "The declared configuration is not currently active. Activate it and submit fresh preflight.",
                SafetyRules.ContractActiveConfiguration);

        ProbeDiskObservation(app, ui, waivers,
            request.Effect == "modifies-models" && resolved is not null ? ui.Identify(resolved.Model).Identity : null);

        switch (request.Effect)
        {
            case "edits-open-document":
                RequireRevision(AgentWritePlan.LiveEdit);
                RequireManualRecovery(AgentWritePlan.LiveEdit);
                if (resolved is null || request.OutputFolder is not null)
                    throw Block(AgentWritePlan.LiveEdit, "Supply an explicitly open part reference and omit outputFolder.");
                AddDiskEvidence(resolved.State.Path);
                var discardsUnsaved = resolved.State.Dirty && request.Params["discardUnsaved"]?.GetValue<bool>() == true;
                if (discardsUnsaved)
                    evidence["discardUnsaved"] = true;
                if (referencing is not null)
                    evidence[LoadedPartEvidence] = JsonSerializer.SerializeToNode(referencing, Wire);
                // The unsaved state is kept by a plain copy when there is one; a clean saved part is its disk backup.
                var editLevel = !weakened ? null
                    : resolved.State.Dirty || resolved.State.Path.Length == 0 ? RecoveryLevels.UnverifiedCopy : RecoveryLevels.DiskBackup;
                return new(request, AgentWritePlan.LiveEdit, revision, discardsUnsaved, editLevel ?? CheckedCopy,
                    resolved.State.Path, null, documentNode, evidence, waivers.ToPlan(), editLevel);
            case "modifies-models":
                if (request.OutputFolder is not null)
                    throw Block(request.Effect, "The native model edit saves to its original path. Omit outputFolder.");
                if (resolved is not null)
                {
                    const string route = AgentWritePlan.LiveSave;
                    RequireRevision(route);
                    RequireManualRecovery(route);
                    var path = resolved.State.Path;
                    if (path.Length == 0 || ui.Active(app) != ui.Identify(resolved.Model))
                        throw Block(route, "Activate an explicitly targeted saved independent part before saving it.");
                    // Through a reparse point, the worker reads, pins and observes the file at its final path (SPEC/11 §6.7 item 2).
                    var diskPath = reparse?.Final ?? path;
                    AddDiskEvidence(diskPath);
                    var state = evidence["disk"]!.Deserialize<WriteFileState>(Wire)!;
                    if (resolved.State.Dirty && request.Params["discardUnsaved"]?.GetValue<bool>() == true)
                        evidence["discardUnsaved"] = true;
                    var parent = Path.GetDirectoryName(diskPath)!;
                    var directory = FileObjectIdentity.ReadDirectory(parent);
                    using var directoryPin = OutputDirectory.Pin(parent, directory);
                    if (directoryPin.Find(Path.GetFileName(diskPath)) != ClosedStepAct.Identity(state.Identity))
                        throw Block(route, "The saved path does not identify the exact approved ordinary file.");
                    WritePreflight.RequireBackupCapability(data, directory, checked(state.Length * 3));
                    evidence["outputIdentity"] = JsonSerializer.SerializeToNode(StepOutputInventory.Wire(directory), Wire);
                    // SPEC/11 §6.5: without a checkpoint, the live save keeps the backup of the file it replaces.
                    return new(request, route, revision, true, weakened ? RecoveryLevels.DiskBackup : CheckedCopy, path, path, documentNode,
                        evidence, waivers.ToPlan(), weakened ? RecoveryLevels.DiskBackup : null);
                }
                RequireRevision(AgentWritePlan.ClosedEdit);
                var native = new WritePreflightRequest(request.Instance, [target], Path.GetDirectoryName(target)!,
                    Path.GetFileName(target), new ClosedPartEdit());
                var nativeInputs = ReadInputs(WritePreflight.Inspect(native, instance, data.Root, true, cancel,
                    allowNativeClosure: false, observeUntitledParts: true));
                RequireSavedConfiguration(nativeInputs.Source, AgentWritePlan.ClosedEdit);
                return new(request, AgentWritePlan.ClosedEdit, revision, true, "backup-restore",
                    nativeInputs.Source, nativeInputs.Source, null, evidence);
            default:
                var output = request.OutputFolder ?? throw Block(request.Effect, "Supply an existing outputFolder.");
                var leaf = request.Params["fileName"]?.GetValue<string>()
                    ?? throw Block(request.Effect, "Supply the output leaf in params.fileName.");
                if (ClosedStepPlan.IsPartLeaf(leaf))
                {
                    const string route = AgentWritePlan.FirstSave;
                    RequireRevision(route);
                    RequireManualRecovery(route);
                    if (resolved is null || !string.IsNullOrEmpty(resolved.State.Path))
                        throw Block(route, "The first native save requires an explicitly targeted untitled part.");
                    AgentDocuments.RequireNoForeignFirstSaveOwner(resolved.State, request.OwnerSessionId);
                    if (ui.Active(app) != ui.Identify(resolved.Model))
                        throw Block(route, "Activate the exact untitled part before submitting first save.");
                    output = WritePreflight.ResolveDeclaredPath(output, "Output folder");
                    var dataRoot = WritePreflight.Resolve(data.Root);
                    if (WritePreflight.Contains(output, dataRoot) || WritePreflight.Contains(dataRoot, output))
                        throw Block(route, "The output folder intersects the private backup root.", SafetyRules.FloorPrivateDataRoot);
                    var outputIdentity = FileObjectIdentity.ReadDirectory(output);
                    using var directory = OutputDirectory.Pin(output, outputIdentity);
                    var destination = Path.Combine(output, leaf);
                    var protectedFiles = new HashSet<FileObjectIdentity>();
                    var inventory = WritePreflight.Inventory(output, protectedFiles, cancel);
                    if (inventory.Any(item => PathIdentity.Comparer.Equals(item.Path, Path.Combine(output, "~$" + leaf))))
                        throw Block(route, "The selected native filename already has a lock entry. Close its owning SolidWorks document or choose another filename.");
                    if (inventory.Any(item => !item.Directory && PathIdentity.Comparer.Equals(item.Path, destination)))
                        WritePreflight.RequireFileAvailable(destination);
                    using var observations = FileWriteObservation.ArmTree(
                        inventory.Where(entry => !entry.Directory).Select(entry => entry.Path),
                        inventory.Where(entry => entry.Directory).Select(entry => entry.Path).Prepend(output), cancel);
                    observations.CaptureBaseline(cancel);
                    var outputTree = StepOutputInventory.Read(directory, protectedFiles, cancel);
                    var currentOutput = outputTree.SingleOrDefault(item => PathIdentity.Comparer.Equals(item.RelativePath, leaf));
                    if (currentOutput is { IsDirectory: true })
                        throw Block(route, "The native destination is an existing directory.");
                    if (currentOutput is not null && request.Params["overwrite"]?.GetValue<bool>() != true)
                        throw Block(route, "The destination is occupied. Declare params.overwrite=true or choose a vacant native filename.",
                            SafetyRules.FloorOverwriteUndeclared);
                    var advice = WritePreflight.RequireFirstSaveDestination(destination, instance, new(resolved.Model), cancel).Advice();
                    if (advice.Length != 0)
                        evidence[AgentWritePlan.DestinationAdviceEvidence] = new JsonArray([.. advice.Select(line => (JsonNode?)JsonValue.Create(line))]);
                    WritePreflight.RequireBackupCapability(data, outputIdentity, checked(outputTree.Sum(entry => entry.Length ?? 0) +
                        (currentOutput?.Length ?? 0)));
                    if (observations.Verify(cancel).Count != 0)
                        throw Block(route, "The selected output or its directory changed during preflight.");
                    evidence["outputIdentity"] = JsonSerializer.SerializeToNode(StepOutputInventory.Wire(outputIdentity), Wire);
                    evidence["outputTree"] = JsonSerializer.SerializeToNode(outputTree, Wire);
                    // SPEC/11 §6.5: without a checkpoint the first save starts from an unverified copy, and the copy and the saved
                    // file are compared by body count and solid only.
                    return weakened
                        ? new(request, route, revision, true, RecoveryLevels.UnverifiedCopy, null, destination, documentNode, evidence, waivers.ToPlan(),
                            RecoveryLevels.UnverifiedCopy, RecoveryLevels.VerificationReduced, ReducedFirstSaveComparisons)
                        : new(request, route, revision, true, CheckedCopy, null, destination, documentNode, evidence, waivers.ToPlan());
                }
                if (!ClosedStepPlan.IsStepLeaf(leaf) || resolved is not null && string.IsNullOrEmpty(resolved.State.Path))
                    throw Block(AgentWritePlan.Export, "The supported export is a STEP leaf from an independent saved native part.");
                if (request.Params["stepProtocol"] is { } protocol && protocol.GetValue<int>() is not (203 or 214))
                    throw Block(AgentWritePlan.Export, "STEP export supports explicit AP203 or AP214.");
                RequireRevision(AgentWritePlan.Export);
                var inspected = InspectStepSource(app, instance, data, request, resolved, target, output, leaf, loadedExport, waivers,
                    stepScope, cancel);
                var files = ReadInputs(inspected.Report);
                if (inspected.Loaded is { } loadedEvidence)
                    evidence["loadedExport"] = loadedEvidence;
                if (waivers.Has(SafetyRules.ProofExportOwnership))
                    evidence[OwnershipGapsEvidence] = inspected.Report["ownershipGaps"]?.DeepClone();
                return new(request, AgentWritePlan.Export, revision, true, "backup-restore",
                    files.Source, Path.Combine(files.OutputFolder, files.FileName), documentNode, evidence, waivers.ToPlan());
        }

        void RequireRevision(string route)
        {
            if (StepRevisionQualification.Refusal(revision, route) is { } refusal)
                throw Block(route, refusal, StepRevisionQualification.RefusalRule(revision, route));
        }

        AgentDocument ResolveLive()
        {
            try { return AgentDocuments.Resolve(app, target); }
            catch (IOException error) when (request.ExpectedState is { } expected &&
                error is AgentDocuments.UnavailableDocumentException or AgentDocuments.InconsistentMeasurementException)
            {
                throw new StaleMeasurementException(expected, null, "The target could not be resolved to one stable live part.");
            }
        }

        void RequireSavedConfiguration(string path, string route)
        {
            if (request.ActiveConfiguration is { } expected && app.GetActiveConfigurationName(path) != expected)
                throw Block(route, $"The saved part does not have '{expected}' active. Save it with that configuration active and submit fresh preflight.");
        }

        ClosedStepInputs ReadInputs(JsonObject report)
        {
            var node = report["closedStepInputs"] ?? throw Block(request.Effect, "File protection evidence is missing.");
            evidence["files"] = node.DeepClone();
            return ClosedStepInputs.Read(node) ?? throw Block(request.Effect, "File protection evidence is incomplete.");
        }

        void AddDiskEvidence(string path)
        {
            if (!string.IsNullOrEmpty(path))
                evidence["disk"] = JsonSerializer.SerializeToNode(LivePartWritePreflight.ReadFile(path), Wire);
        }

        void RequireManualRecovery(string route)
        {
            if (request.RecoveryPolicy != "agent-managed")
                throw Block(route, "Verified automatic reversal is unavailable. Submit a new explicitly authorized agent-managed attempt.",
                    SafetyRules.ContractVerifiedOnly);
        }
    }

    /// <summary>The plan evidence of a STEP export batch (SPEC/11 §6.3 item 5).</summary>
    internal const string BatchEvidence = "batch";

    /// <summary>
    /// The ownership gaps a waived proof.export-ownership covers (SPEC/11 §6.3): what the preflight could not inspect. The publish
    /// check refuses anything beyond them.
    /// </summary>
    internal const string OwnershipGapsEvidence = "ownershipGaps";

    /// <summary>The waived ownership gaps of a plan's evidence, or null when proof.export-ownership is not waived.</summary>
    /// <param name="plan">The plan.</param>
    /// <param name="evidence">The evidence that holds them: the plan's, or a batch's.</param>
    /// <returns>The gaps.</returns>
    internal static string[]? WaivedOwnershipGaps(AgentWritePlan plan, JsonObject evidence) =>
        !plan.Waives(SafetyRules.ProofExportOwnership) ? null
            : evidence[OwnershipGapsEvidence] is JsonArray gaps ? [.. gaps.Select(gap => gap!.GetValue<string>())] : [];

    /// <summary>
    /// The recovery of a STEP export batch: none automatic. It writes new files only; SW-Agent has no undo that deletes them yet, so
    /// the result lists each published file with its SHA-256 for the user to remove by hand (SPEC/11 §6.5 <c>delete-outputs</c> is
    /// not built).
    /// </summary>
    internal const string BatchRecovery = "none";

    // SPEC/11 §6.3 item 5: up to 32 targets in one change, with scope.export-batch waived. Each target is inspected as a single
    // export is (file scope, STEP scope, its own waivers); a live target always exports from its loaded model, since one
    // checkpoint per target is not what a batch needs. The destinations must be vacant, so the batch replaces nothing; it has no
    // verified restore and no automatic recovery: the result lists the new files for manual removal.
    private static AgentWritePlan InspectExportBatch(AgentWriteRequest request, AttachedInstance instance, DataRoot data, string revision,
        WaiverCollector waivers, IStepScopeProbe? stepScope, CancellationToken cancel)
    {
        const string route = AgentWritePlan.Export;
        string[] leaves;
        try { leaves = StepExportBatch.FileNames(request); }
        catch (ArgumentException error) { throw Block(route, error.Message); }
        if (StepRevisionQualification.Refusal(revision, route) is { } refusal)
            throw Block(route, refusal, StepRevisionQualification.RefusalRule(revision, route));
        if (request.RecoveryPolicy != "agent-managed")
            throw Block(route, "A STEP export batch has no verified automatic reversal: it writes new files, which are removed by hand if unwanted. Submit it with recoveryPolicy agent-managed.",
                SafetyRules.ContractVerifiedOnly);
        if (request.ExpectedState is not null || request.ActiveConfiguration is not null)
            throw Block(route, "A STEP export batch takes no expectedState or activeConfiguration; each part exports its active configuration.");
        if (request.Params["stepProtocol"] is { } protocol && protocol.GetValue<int>() is not (203 or 214))
            throw Block(route, "STEP export supports explicit AP203 or AP214.");
        if (!waivers.TryWaive(SafetyRules.ScopeExportBatch, request.Targets,
                $"This change exports {request.Targets.Length} parts to new STEP files. A target that fails is reported on its own and does not undo the others."))
            throw Block(route, "Supply exactly one independent part target for this route.", SafetyRules.ScopeExportBatch);
        var output = request.OutputFolder ?? throw Block(request.Effect, "Supply an existing outputFolder.");
        var app = (ISldWorks)instance.App;
        using var ui = new UiDocumentScope();
        var items = new JsonArray();
        WriteOutputEntry[]? tree = null;
        WriteFileIdentity? outputIdentity = null;
        string? outputFolder = null;
        var sources = new HashSet<string>(PathIdentity.Comparer);
        var gaps = new List<string>();
        for (var index = 0; index < request.Targets.Length; index++)
        {
            cancel.ThrowIfCancellationRequested();
            var target = request.Targets[index];
            var leaf = leaves[index];
            var live = !Path.IsPathFullyQualified(target) || ui.Inventory(app).Any(document =>
                document.Path.Length != 0 && PathIdentity.Comparer.Equals(document.Path, target));
            using var resolved = live ? AgentDocuments.Resolve(app, target) : null;
            if (resolved is not null)
            {
                _ = RequireStandaloneLive(resolved.Model, resolved.State.Path, instance, waivers, null, null, cancel);
                if (string.IsNullOrEmpty(resolved.State.Path))
                    throw Block(route, $"Target '{target}' is untitled. The supported export is a STEP leaf from a saved native part.");
                if (WritePreflight.Contains(WritePreflight.Resolve(data.Root), resolved.State.Path))
                    throw Block(route, $"Target '{target}' is inside SW-Agent's private data.", SafetyRules.FloorPrivateDataRoot);
            }
            else if (!ClosedStepPlan.IsPartLeaf(Path.GetFileName(target)))
                throw Block(route, $"Target '{target}' is not a saved native part.");
            var (report, loaded) = InspectStepSource(app, instance, data, request, resolved, target, output, leaf, resolved is not null,
                waivers, stepScope, cancel);
            var files = ClosedStepInputs.Read(report["closedStepInputs"]!)!;
            gaps.AddRange(report["ownershipGaps"]?.AsArray().Select(gap => gap!.GetValue<string>()) ?? []);
            if (!sources.Add(files.Source))
                throw Block(route, $"Target '{target}' is the same part as an earlier target.", SafetyRules.FloorPathIdentity);
            if (files.ExistingOutput is not null)
                throw Block(route, $"The destination '{Path.Combine(files.OutputFolder, leaf)}' is occupied. A STEP export batch writes new files only; choose a vacant file name.",
                    SafetyRules.FloorOverwriteUndeclared);
            // Every target shares one output folder and the tree observed for it.
            outputFolder ??= files.OutputFolder;
            outputIdentity ??= files.OutputIdentity;
            tree ??= [.. files.OutputTree ?? []];
            if (!PathIdentity.Comparer.Equals(outputFolder, files.OutputFolder) || outputIdentity != files.OutputIdentity ||
                !tree.SequenceEqual(files.OutputTree ?? []))
                throw Block(route, "The output folder changed while the batch was inspected.", SafetyRules.FloorPathIdentity);
            var item = new JsonObject
            {
                ["target"] = target,
                ["fileName"] = leaf,
                ["files"] = (files with { OutputTree = null }).ToJson(),
            };
            if (resolved is not null)
            {
                item["document"] = JsonSerializer.SerializeToNode(resolved.State, Wire);
                item["loadedExport"] = loaded;
            }
            items.Add(item);
        }
        ProbeDiskObservation(app, ui, waivers, liveSaveTarget: null);
        var evidence = new JsonObject
        {
            [BatchEvidence] = new JsonObject
            {
                ["outputFolder"] = outputFolder,
                ["outputIdentity"] = JsonSerializer.SerializeToNode(outputIdentity, Wire),
                ["outputTree"] = JsonSerializer.SerializeToNode(tree, Wire),
                ["targets"] = items,
            },
        };
        if (waivers.Has(SafetyRules.ProofExportOwnership))
            evidence[BatchEvidence]![OwnershipGapsEvidence] = new JsonArray([.. gaps.Distinct(PathIdentity.Comparer).Select(gap => (JsonNode?)JsonValue.Create(gap))]);
        return new(request, route, revision, true, BatchRecovery, null, null, null, evidence, waivers.ToPlan());
    }

    // The file scope and STEP scope of one export source (SPEC/11 §6.3): the saved file's fingerprint and output tree, the
    // equation and external-reference checks, read-only and in every mode, and for a loaded-model export the part's identity and
    // solid body count. A live target is read in place; a closed one through the probe.
    private static (JsonObject Report, JsonObject? Loaded) InspectStepSource(ISldWorks app, AttachedInstance instance, DataRoot data,
        AgentWriteRequest request, AgentDocument? resolved, string target, string output, string leaf, bool loadedExport,
        WaiverCollector waivers, IStepScopeProbe? stepScope, CancellationToken cancel)
    {
        var source = resolved?.State.Path ?? target;
        var export = new WritePreflightRequest(request.Instance, [source], output, leaf, ClosedTargetsOnly: resolved is null);
        var report = resolved is null
            ? WritePreflight.Inspect(export, instance, data.Root, true, cancel, observeUntitledParts: true, waivers: waivers)
            : loadedExport
                ? WritePreflight.InspectAgentLoadedExport(export, instance, data.Root, source, waivers, cancel)
                : WritePreflight.InspectAgentLiveExport(export, instance, data.Root, source, cancel, waivers);
        var files = ClosedStepInputs.Read(report["closedStepInputs"] ?? throw Block(request.Effect, "File protection evidence is missing."))
            ?? throw Block(request.Effect, "File protection evidence is incomplete.");
        if (resolved is null && request.ActiveConfiguration is { } expected && app.GetActiveConfigurationName(files.Source) != expected)
            throw Block(AgentWritePlan.Export, $"The saved part does not have '{expected}' active. Save it with that configuration active and submit fresh preflight.");
        var scope = resolved is not null ? StepExportScope.Read(resolved.Model)
            : (stepScope ?? throw Block(AgentWritePlan.Export, "The STEP scope probe is unavailable.")).Read(files.Source, files.SourceState, cancel);
        scope.RequireEquationScope(files.Source, waivers);
        if (!loadedExport)
            return (report, null);
        if (scope.ExternalReferences != 0)
        {
            var referenced = ComObjects.AsStrings(app.GetDocumentDependencies2(files.Source, false, true, false))
                .Where((_, index) => index % 2 != 0).ToArray();
            var names = referenced.Length == 0 ? $"{scope.ExternalReferences} external references"
                : string.Join(", ", referenced.Select(file => $"'{file}'"));
            if (!waivers.TryWaive(SafetyRules.ScopeStepExternalReferences, [files.Source, .. referenced],
                    $"'{files.Source}' references {names}. The STEP file holds the in-context geometry as it is loaded now."))
                throw Block(AgentWritePlan.Export, $"Target '{files.Source}' has external dependencies: {names}.",
                    SafetyRules.ScopeStepExternalReferences);
        }
        return (report, new JsonObject
        {
            ["documentRef"] = resolved!.State.DocumentRef,
            ["solidBodies"] = StepBodyCount.Solids(resolved.Model),
            ["dirty"] = resolved.State.Dirty,
        });
    }

    // SPEC/11 §6.7 item 1: with the disk observation rule waivable, find the open documents an oplock cannot observe now, so the
    // waiver is in the plan; the act fingerprints them instead. In Guarded the act refuses them, as it always has. The act checks
    // the same set (AgentWriteAct.ProtectedPaths) and needs an act waiver only for a document this probe did not see.
    private static void ProbeDiskObservation(ISldWorks app, UiDocumentScope ui, WaiverCollector waivers, Guid? liveSaveTarget)
    {
        if (!waivers.Allows(SafetyRules.ProofWriteDiskObservation))
            return;
        var unobservable = ProtectedFileObservation.Unobservable(AgentWriteAct.ProtectedPaths(ui.Inventory(app), liveSaveTarget));
        if (unobservable.Count != 0)
            waivers.TryWaive(SafetyRules.ProofWriteDiskObservation, unobservable.Select(item => item.Path),
                "These open documents cannot be observed by an oplock, so they are compared by size, modified time and hash instead: " +
                string.Join("; ", unobservable.Select(item => $"'{item.Path}' ({item.Reason})")));
    }

    internal static IOException Block(string route, string reason) => new($"{route}: {reason}");

    /// <summary>A refusal of <paramref name="route"/> that carries its classified safety rule (SPEC/11 §2.2).</summary>
    internal static IOException Block(string route, string reason, string? ruleId) =>
        ruleId is null ? Block(route, reason) : SafetyRules.Attach(Block(route, reason), ruleId);

    internal static string Template(ISldWorks app)
    {
        var template = app.GetDocumentTemplate((int)swDocumentTypes_e.swDocPART, "", 0, 0, 0);
        if (!File.Exists(template) || !string.Equals(Path.GetExtension(template), ".prtdot", StringComparison.OrdinalIgnoreCase))
            throw Block(AgentWritePlan.CreatePart, "Configure an available default SolidWorks part template.");
        return WritePreflight.ResolveDeclaredPath(template, "Default part template");
    }

    /// <summary>Whether the request is a STEP export: writes-new-files to a STEP leaf.</summary>
    internal static bool IsStepExport(AgentWriteRequest request) =>
        request is { Effect: "writes-new-files", NewDocument: null } &&
        request.Params["fileName"] is JsonValue leaf && leaf.TryGetValue<string>(out var name) && ClosedStepPlan.IsStepLeaf(name);

    // The live target must be one visible, writable, independently owned part with no external references. On the STEP export
    // route (export not null), SPEC/11 §6.3 item 4 makes three of these waivable: a hidden target, a target an open assembly
    // references and (because the export then takes no checkpoint) external references. It returns whether the export goes
    // down that relaxed path, from the loaded model. On the live edit route (liveEdit not null), SPEC/11 §6.4 makes a hidden
    // target and a target visible open assemblies reference waivable: it returns the referencing assemblies the act rebuilds, and
    // the open documents derived from the target (S6 finding 2: an inserted or mirrored part, a sub-assembly that holds it), which
    // count as referencing documents there; external references are left to the checkpoint's own rule (§6.5). Elsewhere those
    // refusals carry no relaxed path.
    // reparseWaivers: the live save's waivers, whose route resolves a model path through a reparse point (SPEC/11 §6.7 item 2).
    private static (bool Loaded, ReparseIdentity? Reparse, LoadedPartEdit? Referencing) RequireStandaloneLive(ModelDoc2 model,
        string path, AttachedInstance instance, WaiverCollector? export, WaiverCollector? reparseWaivers, WaiverCollector? liveEdit,
        CancellationToken cancel, string? editCode = null)
    {
        ReparseIdentity? reparse = null;
        var name = string.IsNullOrEmpty(path) ? model.GetTitle() : path;
        var loaded = false;
        var hiddenEdit = false;
        var relaxing = export ?? liveEdit;
        const string notStandalone = "The live target must be one visible, writable part.";
        if (model is not PartDoc)
            throw Block("live-part", notStandalone);
        if (!model.Visible)
        {
            if (export?.TryWaive(SafetyRules.ScopeLiveTargetHidden, [name],
                    $"'{name}' is loaded hidden by an open assembly. It is exported from the loaded model by a copy, without becoming visible.") == true)
                loaded = true;
            else if (liveEdit?.Allows(SafetyRules.ScopeLiveTargetHidden) == true && HiddenModelEdits.Find(editCode) is { Length: > 0 } calls)
                // SPEC/11 §6.4, #12 incident 2: sketch and in-context editors on a hidden model can crash SolidWorks.
                throw SafetyRules.MarkNoRelaxedPath(Block("live-part",
                    $"'{name}' is loaded hidden by an open assembly. A hidden part is edited in place only through Kit.Batch, dimension and " +
                    $"feature-definition APIs, and this snippet calls {string.Join(", ", calls)}, which can crash SolidWorks on a hidden model. " +
                    "Open the part in its own window and submit the edit again, or change it without the sketch editor.", SafetyRules.ScopeLiveTargetHidden));
            else if (liveEdit?.TryWaive(SafetyRules.ScopeLiveTargetHidden, [name],
                    $"'{name}' is loaded hidden by an open assembly. The edit runs on the loaded model in place, without making it visible.") == true)
                hiddenEdit = true;
            else
                throw Relaxable(Block("live-part", notStandalone, SafetyRules.ScopeLiveTargetHidden), relaxing);
        }
        if (model.IsOpenedReadOnly())
            throw Block("live-part", notStandalone, SafetyRules.ScopeLiveTargetReadOnly);
        var extension = model.Extension;
        try
        {
            // The loaded-model export takes no checkpoint, so the checkpoint's limit does not apply to it; the STEP scope probe
            // reports the references instead (scope.step-external-references). A live edit meets the same limit through the
            // checkpoint's preconditions, where a waived rule weakens its recovery (SPEC/11 §6.5).
            if (!loaded && liveEdit is null && extension.ListExternalFileReferencesCount() is var references and not 0)
            {
                if (export?.TryWaive(SafetyRules.BackupCheckpointExternalReferences, [name],
                        $"'{name}' has {references} external references, which the live checkpoint cannot capture. It is exported from the loaded model without a checkpoint.") != true)
                    throw Relaxable(Block("live-part", "The part has external references and requires closure checkpoint support.",
                        SafetyRules.BackupCheckpointExternalReferences), export);
                loaded = true;
            }
        }
        finally { ComObjects.Release(extension); }
        if (string.IsNullOrEmpty(path))
        {
            if (hiddenEdit)
                throw Block("live-part", "An untitled part loaded hidden by an assembly cannot be edited in place.");
            return (loaded, null, null);
        }
        if (reparseWaivers is not null)
            reparse = ReparsePaths.Resolve(path, "Live part", reparseWaivers);
        else if (!PathIdentity.Comparer.Equals(path, WritePreflight.ResolveDeclaredPath(path, "Live part")))
            throw Block("live-part", "The canonical live part path could not be established.", SafetyRules.FloorPathIdentity);
        var ownership = WriteOwnership.Capture(instance, cancel);
        var scope = DocumentWritePreflight.Classify([path], instance.Pid, ownership.Instances, ownership.Problems).Single();
        var current = ownership.Instances.Single(value => value.Pid == instance.Pid);
        var referencing = scope.State is DocumentWritePreflight.State.Visible or DocumentWritePreflight.State.Loaded
            ? DocumentWritePreflight.DescribeReferencingDocuments([scope], current) : [];
        var parents = LoadedPartEdit.Holders(path, current);
        // S6 finding 2: on the live edit route, an open document derived from the part (an inserted or mirrored part, a sub-assembly
        // that holds it) changes with it, so it references the part as a holder does.
        var (dependents, rebuildOrder) = liveEdit is null || scope.State is not (DocumentWritePreflight.State.Visible or DocumentWritePreflight.State.Loaded)
            ? ([], null) : LoadedPartEdit.FindDependents((ISldWorks)instance.App, path, parents, cancel);
        if (scope.State == DocumentWritePreflight.State.Visible && ownership.Problems.Length == 0 && referencing.Length == 0)
        {
            // No assembly or drawing holds the part (SPEC/11 §6.4 item 7). Guarded edited such a part before and left its derived
            // documents as they were (the S6 follow-up's base run), so it still does, and reports them as stale. Ask and Auto rebuild
            // them under the waiver, as for a referencing assembly.
            if (dependents.Length == 0)
                return (loaded, reparse, null);
            if (liveEdit!.TryWaive(SafetyRules.ProofLiveTargetReferenced, [name, .. dependents.Select(LoadedPartEdit.NameOf)],
                    $"'{name}' has open documents derived from it: {string.Join(", ", dependents.Select(LoadedPartEdit.NameOf))}. Each is rebuilt " +
                    "once after the edit and reported as dirtied, and its structure and health are compared before and after."))
                return (loaded, reparse, new LoadedPartEdit([], dependents, rebuildOrder));
            return (loaded, reparse, new LoadedPartEdit([], dependents, LeaveDependents: true));
        }
        if (scope.State is DocumentWritePreflight.State.Foreign or DocumentWritePreflight.State.ForeignUnloaded)
            throw Block("live-part", Observed(), SafetyRules.FloorForeignInstance);
        // Before any relaxed path of the edit route: none of them takes a drawing (a Guarded refusal must not offer one).
        if (liveEdit is not null && ownership.Problems.Length == 0)
            LoadedPartEdit.RefuseDrawingHolders(name, parents, () => AgentDocuments.Inventory((ISldWorks)instance.App),
                liveEdit.Allows(SafetyRules.ProofLiveTargetReferenced));
        string Observed()
        {
            var derivedText = dependents.Length == 0 ? "" :
                $" Open documents that depend on it: {string.Join(", ", dependents.Select(document => document.Path.Length != 0 ? document.Path : document.Title))}.";
            return $"The part must be independently owned. Observed {scope.Display}.{derivedText}";
        }
        var observed = Observed();
        // Only a part a visible document loads may be exported from its loaded model or edited in place; an invisible document
        // nothing visible references stays on the floor (SW File Manager's, DESIGN §12.1).
        if ((export is not null && loaded || hiddenEdit) && scope.State is DocumentWritePreflight.State.Hidden or DocumentWritePreflight.State.Unknown)
            throw Block("live-part", $"{observed} Only a part an open document loads can be {(hiddenEdit ? "edited in place" : "exported from its loaded model")}.",
                scope.State == DocumentWritePreflight.State.Hidden ? SafetyRules.FloorForeignHiddenDocument : null);
        var holders = referencing.Length != 0 ? string.Join(", ", referencing) : scope.Detail ?? "an open document";
        if (dependents.Length != 0)
            holders = (referencing.Length != 0 || scope.Detail is not null ? holders + ", and " : "") +
                string.Join(", ", dependents.Select(LoadedPartEdit.NameOf)) + " that depend" + (dependents.Length == 1 ? "s" : "") + " on it";
        if (export?.TryWaive(SafetyRules.ProofLiveTargetReferenced, [name],
                $"'{name}' is referenced by {holders}{(ownership.Problems.Length == 0 ? "" : $" ({string.Join(" ", ownership.Problems)})")}. The export reads the loaded model and leaves its holders unchanged.") == true)
            return (true, reparse, null);
        // A live edit needs every holder known: it rebuilds each one. Another SolidWorks session that cannot be inspected might
        // hold the part too, which stays a refusal without a relaxed path.
        // The waiver is decided before the holders are resolved, so a Guarded refusal keeps proof.live-target-referenced.
        if (liveEdit?.Allows(SafetyRules.ProofLiveTargetReferenced) == true && ownership.Problems.Length == 0 &&
            parents.Length + dependents.Length > 0)
        {
            AgentDocumentState[] assemblies;
            try { assemblies = LoadedPartEdit.Resolve((ISldWorks)instance.App, parents); }
            catch (IOException unresolved)
            {
                throw SafetyRules.MarkNoRelaxedPath(SafetyRules.Attach(unresolved, SafetyRules.ProofLiveTargetReferenced));
            }
            if (liveEdit.TryWaive(SafetyRules.ProofLiveTargetReferenced, [name, .. parents, .. dependents.Select(LoadedPartEdit.NameOf)],
                    $"'{name}' is referenced by {holders}. The edit runs on the loaded model in place; each referencing document is rebuilt once " +
                    "and reported as dirtied, and its structure and health are compared before and after."))
                return (false, reparse, new LoadedPartEdit(assemblies, dependents.Length == 0 ? null : dependents, rebuildOrder));
        }
        if (hiddenEdit)
            throw Relaxable(Block("live-part", observed, SafetyRules.ProofLiveTargetReferenced), liveEdit);
        throw Relaxable(Block("live-part", observed, SafetyRules.ProofLiveTargetReferenced), relaxing);
    }

    // A refusal whose relaxed path exists only on the export route: on another route it says it has none.
    private static IOException Relaxable(IOException refusal, WaiverCollector? export) =>
        export is null ? SafetyRules.MarkNoRelaxedPath(refusal) : refusal;

    // The live checkpoint's preconditions. On the export route, external references the checkpoint cannot capture send the export
    // down the loaded-model path when waived (SPEC/11 §6.3 item 4). On the live edit, live save and first save routes (backup not
    // null), a waived precondition leaves the route a weaker recovery (SPEC/11 §6.5): it returns true. Elsewhere they refuse
    // without a relaxed path.
    private static bool RequireCheckpointPart(AgentDocument resolved, WaiverCollector? export, WaiverCollector? backup, ref bool loadedExport)
    {
        try
        {
            AgentDocuments.RequireCheckpointPart(resolved.Model, resolved.State);
            return false;
        }
        catch (IOException error) when (SafetyRules.RuleOf(error) is SafetyRules.BackupCheckpointExternalReferences or
            SafetyRules.BackupCheckpointPreconditions)
        {
            var target = resolved.State.Path.Length != 0 ? resolved.State.Path : resolved.State.Title;
            var external = SafetyRules.RuleOf(error) == SafetyRules.BackupCheckpointExternalReferences;
            if (external && export?.TryWaive(error, target) == true)
            {
                loadedExport = true;
                return false;
            }
            if (backup?.TryWaive(SafetyRules.RuleOf(error)!, [target], error.Message + " " + WeakerBackupNote) == true)
                return true;
            if (backup is null && (export is null || !external))
                SafetyRules.MarkNoRelaxedPath(error);
            throw;
        }
    }

    // SPEC/11 §2.3 item 3, §6.5: the checkpoint's structural read, without saving a copy, so geometry the comparison cannot verify is
    // found before approval and becomes a preflight waiver. It runs only where the backup class is waivable: in Guarded the
    // checkpoint itself still refuses it in the act, as before. Returns whether the route is weakened. checkpointed: the state of the
    // document the repeating act holds a verified checkpoint of; that read has just answered this question for the same state
    // (SPEC/12), and any later change is refused by the session comparison before Acting.
    internal static bool ProbeCheckpointContent(AgentDocument resolved, WaiverCollector backup, AgentDocumentState? checkpointed,
        CancellationToken cancel)
    {
        if (resolved.State == checkpointed ||
            !backup.Allows(SafetyRules.BackupCheckpointUnverifiableGeometry) || resolved.State.Configuration is not { } configuration)
            return false;
        try
        {
            _ = AgentDocuments.ReadCaptureContent(resolved.Model, configuration, cancel);
            return false;
        }
        catch (IOException unverifiable) when (SafetyRules.RuleOf(unverifiable) == SafetyRules.BackupCheckpointUnverifiableGeometry)
        {
            var target = resolved.State.Path.Length != 0 ? resolved.State.Path : resolved.State.Title;
            return backup.TryWaive(SafetyRules.BackupCheckpointUnverifiableGeometry, [target], unverifiable.Message + " " + WeakerBackupNote);
        }
    }

    /// <summary>
    /// The recovery guarantee of a live route that keeps its verified checkpoint. A plan with a weaker level states that level as its
    /// guarantee instead (SPEC/11 §6.5), so no plan claims a checked copy it does not take.
    /// </summary>
    internal const string CheckedCopy = AgentWritePlan.CheckedCopyGuarantee;

    private const string WeakerBackupNote = "The change keeps a weaker recovery instead of a verified checkpoint, and the result names it.";

    /// <summary>The comparisons a first save with an unverified copy leaves out (SPEC/11 §6.5); the body count and solid still compare.</summary>
    internal static readonly string[] ReducedFirstSaveComparisons = ["featureSketchAndBodyEvidenceMatched", "copySketchContent", "savedSketchContent"];

    /// <summary>The plan evidence of a live edit of a part referenced by open assemblies (SPEC/11 §6.4).</summary>
    internal const string LoadedPartEvidence = "loadedPart";
}
