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
        Action<AgentFirstSaveSetTarget?>? observingSetMember = null, StageTiming? saveSetTiming = null, OwnedStageGuard? saveSetStages = null)
    {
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
        using var ui = new UiDocumentScope();
        var live = !Path.IsPathFullyQualified(target) || ui.Inventory(app).Any(document =>
            document.Path.Length != 0 && PathIdentity.Comparer.Equals(document.Path, target));
        using var resolved = live ? ResolveLive() : null;
        if (resolved?.Model is AssemblyDoc && request.Effect == "edits-open-document")
            return AgentAssemblyEditPreflight.Inspect(request, instance, data, resolved, cancel);
        if (request.Targets.Length != 1)
            throw Block(request.Effect, "Supply exactly one independent part target for this route.");
        if (request.ExpectedState is not null)
            evidence["observation"] = AgentDocuments.RequireMeasurement(app, resolved, request).ToJson();
        if (resolved is not null)
        {
            RequireStandaloneLive(resolved.Model, resolved.State.Path, instance, cancel);
            AgentDocuments.RequireCheckpointPart(resolved.Model, resolved.State);
            if (resolved.State.Path.Length != 0 && WritePreflight.Contains(WritePreflight.Resolve(data.Root), resolved.State.Path))
                throw Block(request.Effect, "The target is inside SW-Agent's private data. Save a separate user-owned copy first.",
                    SafetyRules.FloorPrivateDataRoot);
        }
        var documentNode = resolved is null ? null : (JsonObject?)JsonSerializer.SerializeToNode(resolved.State, Wire);
        if (resolved is not null && request.ActiveConfiguration is { } expected && resolved.State.Configuration != expected)
            throw Block(request.Effect, "The declared configuration is not currently active. Activate it and submit fresh preflight.",
                SafetyRules.ContractActiveConfiguration);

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
                return new(request, AgentWritePlan.LiveEdit, revision, discardsUnsaved, "manual-checked-copy",
                    resolved.State.Path, null, documentNode, evidence);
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
                    AddDiskEvidence(path);
                    var state = evidence["disk"]!.Deserialize<WriteFileState>(Wire)!;
                    if (resolved.State.Dirty && request.Params["discardUnsaved"]?.GetValue<bool>() == true)
                        evidence["discardUnsaved"] = true;
                    var parent = Path.GetDirectoryName(path)!;
                    var directory = FileObjectIdentity.ReadDirectory(parent);
                    using var directoryPin = OutputDirectory.Pin(parent, directory);
                    if (directoryPin.Find(Path.GetFileName(path)) != ClosedStepAct.Identity(state.Identity))
                        throw Block(route, "The saved path does not identify the exact approved ordinary file.");
                    WritePreflight.RequireBackupCapability(data, directory, checked(state.Length * 3));
                    evidence["outputIdentity"] = JsonSerializer.SerializeToNode(StepOutputInventory.Wire(directory), Wire);
                    return new(request, route, revision, true, "manual-checked-copy", path, path, documentNode, evidence);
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
                    WritePreflight.RequireSplitOutputClosed(destination, instance, cancel, observeUntitledParts: true);
                    WritePreflight.RequireBackupCapability(data, outputIdentity, checked(outputTree.Sum(entry => entry.Length ?? 0) +
                        (currentOutput?.Length ?? 0)));
                    if (observations.Verify(cancel).Count != 0)
                        throw Block(route, "The selected output or its directory changed during preflight.");
                    evidence["outputIdentity"] = JsonSerializer.SerializeToNode(StepOutputInventory.Wire(outputIdentity), Wire);
                    evidence["outputTree"] = JsonSerializer.SerializeToNode(outputTree, Wire);
                    return new(request, route, revision, true, "manual-checked-copy", null, destination, documentNode, evidence);
                }
                if (!ClosedStepPlan.IsStepLeaf(leaf) || resolved is not null && string.IsNullOrEmpty(resolved.State.Path))
                    throw Block(AgentWritePlan.Export, "The supported export is a STEP leaf from an independent saved native part.");
                if (request.Params["stepProtocol"] is { } protocol && protocol.GetValue<int>() is not (203 or 214))
                    throw Block(AgentWritePlan.Export, "STEP export supports explicit AP203 or AP214.");
                RequireRevision(AgentWritePlan.Export);
                var source = resolved?.State.Path ?? target;
                var export = new WritePreflightRequest(request.Instance, [source], output, leaf, ClosedTargetsOnly: resolved is null);
                var files = ReadInputs(resolved is null ? WritePreflight.Inspect(export, instance, data.Root, true, cancel,
                    observeUntitledParts: true) :
                    WritePreflight.InspectAgentLiveExport(export, instance, data.Root, source, cancel));
                if (resolved is null)
                    RequireSavedConfiguration(files.Source, AgentWritePlan.Export);
                return new(request, AgentWritePlan.Export, revision, true, "backup-restore",
                    files.Source, Path.Combine(files.OutputFolder, files.FileName), documentNode, evidence);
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

    private static void RequireStandaloneLive(ModelDoc2 model, string path, AttachedInstance instance, CancellationToken cancel)
    {
        if (model is not PartDoc || !model.Visible || model.IsOpenedReadOnly())
            throw Block("live-part", "The live target must be one visible, writable part.",
                model is not PartDoc ? null : !model.Visible ? SafetyRules.ScopeLiveTargetHidden : SafetyRules.ScopeLiveTargetReadOnly);
        var extension = model.Extension;
        try
        {
            if (extension.ListExternalFileReferencesCount() != 0)
                throw Block("live-part", "The part has external references and requires closure checkpoint support.",
                    SafetyRules.BackupCheckpointExternalReferences);
        }
        finally { ComObjects.Release(extension); }
        if (string.IsNullOrEmpty(path))
            return;
        if (!PathIdentity.Comparer.Equals(path, WritePreflight.ResolveDeclaredPath(path, "Live part")))
            throw Block("live-part", "The canonical live part path could not be established.", SafetyRules.FloorPathIdentity);
        var ownership = WriteOwnership.Capture(instance, cancel);
        var scope = DocumentWritePreflight.Classify([path], instance.Pid, ownership.Instances, ownership.Problems).Single();
        var current = ownership.Instances.Single(value => value.Pid == instance.Pid);
        if (scope.State != DocumentWritePreflight.State.Visible || ownership.Problems.Length != 0 ||
            DocumentWritePreflight.DescribeReferencingDocuments([scope], current).Length != 0)
            throw Block("live-part", $"The part must be independently owned. Observed {scope.Display}.",
                scope.State is DocumentWritePreflight.State.Foreign or DocumentWritePreflight.State.ForeignUnloaded
                    ? SafetyRules.FloorForeignInstance : SafetyRules.ProofLiveTargetReferenced);
    }
}
