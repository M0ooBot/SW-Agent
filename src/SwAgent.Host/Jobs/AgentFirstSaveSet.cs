using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal static class AgentFirstSaveSet
{
    // Bound transient evidence before admitting it for later deserialization.
    internal const int MaxPreflightContentBytes = 128 * 1024 * 1024;

    internal sealed record Component(string Name, string SourcePath, string Destination, string? SetDocumentRef,
        WriteFileState? Disk);

    internal static AgentWritePlan Inspect(AgentWriteRequest request, AttachedInstance instance, DataRoot data,
        string revision, string? changeId, AgentFirstSaveSetScope? recheck,
        Action<AgentFirstSaveSetTarget?>? observingMember, StageTiming? timing, CancellationToken cancel, OwnedStageGuard? stages = null)
    {
        const string route = AgentWritePlan.FirstSaveSet;
        if (StepRevisionQualification.Refusal(revision, route) is { } refusal)
            throw AgentWritePreflight.Block(route, refusal, StepRevisionQualification.RefusalRule(revision, route));
        var app = (ISldWorks)instance.App;
        var names = AgentFirstSaveSetScope.FileNames(request);
        if (request.OutputFolder is not { } declared || string.IsNullOrWhiteSpace(request.OwnerSessionId) ||
            request.ExpectedState is not null && request.Targets.Length != 1)
            throw AgentWritePreflight.Block(route, "The set requires a session owner, an existing output folder and explicit live targets.");
        var folder = WritePreflight.ResolveDeclaredPath(declared, "Output folder");
        var dataRoot = WritePreflight.Resolve(data.Root);
        if (WritePreflight.Contains(folder, dataRoot) || WritePreflight.Contains(dataRoot, folder))
            throw AgentWritePreflight.Block(route, "The output folder intersects private backup data.", SafetyRules.FloorPrivateDataRoot);
        using var output = OutputDirectory.Pin(folder, FileObjectIdentity.ReadDirectory(folder));
        var identity = StepOutputInventory.Wire(output.Identity);
        var inventory = WritePreflight.Inventory(folder, new HashSet<FileObjectIdentity>(), cancel);
        using var observation = FileWriteObservation.ArmTree(
            inventory.Where(entry => !entry.Directory).Select(entry => entry.Path),
            inventory.Where(entry => entry.Directory).Select(entry => entry.Path).Prepend(folder), cancel);
        observation.CaptureBaseline(cancel);
        var outputTree = StepOutputInventory.Read(output, new HashSet<FileObjectIdentity>(), cancel, allowObservedBackup: true,
            validateBeforeRead: current =>
            {
                RequireSameCoverage(inventory, current);
                RequireNoOutputWrites();
            });
        RequireNoOutputWrites();
        var liveInventory = AgentDocuments.Inventory(app);
        var targets = new AgentFirstSaveSetTarget[names.Length];
        // SPEC/11 §6.5 (#22): a member whose geometry the checkpoint comparison cannot verify is found here, before the first
        // destination is written, and saves with an unverified copy and reduced verification once the backup rule is waived.
        var waivers = WaiverCollector.For(request);
        var evidence = new JsonObject();
        var content = new Dictionary<string, string>(StringComparer.Ordinal);

        for (var index = 0; index < names.Length; index++)
        {
            stages?.Start("inspectMember", OwnedStagePlan.TargetRef(index));
            var target = request.Targets[index];
            var name = names[index];
            var approved = recheck?.Targets[index];
            observingMember?.Invoke(approved);
            using var live = AgentDocuments.Resolve(app, target);
            var state = live.State;
            if (approved is not null && state.DocumentRef != approved.Document.DocumentRef)
                throw AgentWritePreflight.Block(route,
                    $"Save-set member {approved.Document.DocumentRef} ('{approved.Document.Title}') no longer resolves to its exact live document.");
            if (state is not { Visible: true, Path.Length: 0, Configuration: { Length: > 0 } configuration } ||
                live.Model.IsOpenedReadOnly() || request.ActiveConfiguration is { } expected && state.Configuration != expected)
                throw AgentWritePreflight.Block(route, $"'{target}' must be a visible, writable, untitled document in the approved configuration.");
            var owned = AgentDocuments.RequireFirstSaveOwner(app, state.DocumentRef, request.OwnerSessionId);
            AgentDocuments.RequireUniqueCloseAlias(liveInventory, state);
            if (approved is not null)
                state = RecheckState(state, approved.Document);

            AgentFirstSaveSetPartEvidence? partEvidence = null;
            string? memberLevel = null;
            if (live.Model is PartDoc part && ClosedStepPlan.IsPartLeaf(name))
            {
                if (approved?.RecoveryLevel is not null)
                {
                    // An unverified member has no content proof to absorb a stamp change, so its exact state must hold; the probe
                    // runs again to reproduce the preflight waiver.
                    if (state != approved.Document)
                        throw AgentWritePreflight.Block(route,
                            $"Save-set member {state.DocumentRef} ('{approved.Document.Title}') changed after preflight.");
                    memberLevel = ProbeUnverified(live.Model, state, configuration, waivers, cancel) ? approved.RecoveryLevel
                        : throw AgentWritePreflight.Block(route,
                            $"Save-set member {state.DocumentRef} ('{approved.Document.Title}') no longer needs the unverified copy its plan approved.");
                }
                else if (recheck is null)
                {
                    try
                    {
                        var member = timing?.At(state.DocumentRef);
                        using var inspected = member?.Measure("inspectPart");
                        AgentDocuments.RequireCheckpointPart(live.Model, state);
                        var baseline = member.Time("readContent",
                            () => AgentDocuments.ReadCheckpointContent(live.Model, configuration, cancel, ownedArtifact: true));
                        var count = member.Time("bodyCount", () => AgentDocuments.BodyCount(part));
                        using var geometry = count == 0 ? null : member.Time("captureGeometry", () => LiveStepGeometry.Capture(part));
                        partEvidence = new(AgentDocuments.ContentHash(baseline), count);
                        content.Add(state.DocumentRef, baseline);
                    }
                    catch (IOException failure) when (WaiveUnverified(failure, state, waivers))
                    {
                        memberLevel = RecoveryLevels.UnverifiedCopy;
                    }
                    catch (IOException failure)
                    {
                        throw new IOException($"{route}: Save-set member {state.DocumentRef} ('{state.Title}'): {failure.Message}", failure);
                    }
                }
                else if (approved is not null)
                {
                    // Compare the actual stamp and dirty flag in the pre-pass alongside the Exact content.
                    partEvidence = approved.PartEvidence;
                    if (state != approved.Document)
                        throw AgentWritePreflight.Block(route,
                            $"Save-set member {state.DocumentRef} ('{approved.Document.Title}') changed identity or configuration.");
                }
            }
            else if (live.Model is not AssemblyDoc || !ClosedStepPlan.IsAssemblyLeaf(name) ||
                ComObjects.AsStrings(live.Model.GetConfigurationNames()) is not [var config] || config != state.Configuration)
                throw AgentWritePreflight.Block(route, $"'{target}' needs a matching native leaf and a supported document configuration.");

            var alias = Path.GetFileNameWithoutExtension(name);
            if (liveInventory.Any(item => item.DocumentRef != state.DocumentRef &&
                (PathIdentity.Comparer.Equals(Path.GetFileNameWithoutExtension(item.Title), alias) ||
                 PathIdentity.Comparer.Equals(Path.GetFileNameWithoutExtension(item.Path), alias))))
                throw AgentWritePreflight.Block(route, $"'{name}' aliases another open SolidWorks document.", SafetyRules.FloorSameNameDocument);

            var destination = Path.Combine(folder, name);
            var prior = outputTree.SingleOrDefault(entry => PathIdentity.Comparer.Equals(entry.RelativePath, name));
            if (outputTree.Any(entry => PathIdentity.Comparer.Equals(entry.RelativePath, "~$" + name)) ||
                prior is not null && (prior.IsDirectory || request.Params["overwrite"]?.GetValue<bool>() != true))
                throw AgentWritePreflight.Block(route, $"'{destination}' must have no lock entry, and replacement requires explicit overwrite.",
                    prior is { IsDirectory: false } && request.Params["overwrite"]?.GetValue<bool>() != true ? SafetyRules.FloorOverwriteUndeclared : null);
            if (prior is not null)
                WritePreflight.RequireFileAvailable(destination);
            targets[index] = new(target, destination, state, owned.ArtifactRef, owned.ChangeId, partEvidence, memberLevel);
            if (request.ExpectedState is not null)
                evidence["observation"] = AgentDocuments.RequireMeasurement(app, live, request).ToJson();
        }

        // Keep the recorded approval evidence stable during act recheck. Each phase's
        // stage allowance is independently priced by the bridge from its capture index.
        var captureCosts = targets.Select(target => AgentDocuments.ArtifactCaptureMilliseconds(target.ArtifactRef)).ToArray();
        var scope = new AgentFirstSaveSetScope(folder, identity, outputTree, targets,
            captureCosts.Any(cost => cost is null) ? null : captureCosts.Sum());
        evidence["saveSet"] = scope.ToJson();
        var assembly = targets.SingleOrDefault(target => target.Document.Type == 2);
        observingMember?.Invoke(assembly);
        if (assembly is not null)
        {
            stages?.Start("inspectAssembly", OwnedStagePlan.TargetRef(Array.IndexOf(targets, assembly)));
            using var live = AgentDocuments.Resolve(app, assembly.Document.DocumentRef);
            var components = ReadComponents(app, (AssemblyDoc)live.Model, scope, dataRoot, cancel);
            evidence["assemblyComponents"] = JsonSerializer.SerializeToNode(components, AgentWritePreflight.Wire);
            evidence["assemblySnapshot"] = JsonSerializer.SerializeToNode(
                AgentAssemblySnapshot.Read(live.Model, cancel), AgentWritePreflight.Wire);
        }

        var advice = new List<string>();
        for (var index = 0; index < targets.Length; index++)
        {
            stages?.Start("inspectDestination", OwnedStagePlan.TargetRef(index));
            var target = targets[index];
            observingMember?.Invoke(target);
            using var source = AgentDocuments.Resolve(app, target.Document.DocumentRef);
            using var parent = assembly is null ? null : AgentDocuments.Resolve(app, assembly.Document.DocumentRef);
            advice.AddRange(RequireDestinationClosed(target.Destination, instance, new(source.Model, parent?.Model), assembly?.Document,
                cancel).Advice());
        }
        if (advice.Count != 0)
            evidence[AgentWritePlan.DestinationAdviceEvidence] = new JsonArray([.. advice.Distinct(StringComparer.Ordinal).Select(line => (JsonNode?)JsonValue.Create(line))]);
        observingMember?.Invoke(null);
        stages?.Start("writeManifest");

        WritePreflight.RequireBackupCapability(data, output.Identity, checked(outputTree.Sum(item => item.Length ?? 0) +
            targets.Sum(target => scope.Existing(target)?.Length ?? 0)));
        if (!liveInventory.ToHashSet().SetEquals(AgentDocuments.Inventory(app)))
            throw AgentWritePreflight.Block(route, "The selected live documents changed during inspection.");
        RequireNoOutputWrites();
        var unverified = targets.Any(target => target.RecoveryLevel is not null);
        var plan = new AgentWritePlan(request, route, revision, true,
            unverified ? RecoveryLevels.UnverifiedCopy : AgentWritePlan.CheckedCopyGuarantee, null, null,
            request.ExpectedState is null ? null : (JsonObject?)JsonSerializer.SerializeToNode(targets[0].Document, AgentWritePreflight.Wire), evidence,
            waivers.ToPlan(), unverified ? RecoveryLevels.UnverifiedCopy : null, unverified ? RecoveryLevels.VerificationReduced : null,
            unverified ? ReducedMemberComparisons : null);
        _ = AgentFirstSaveSetScope.Read(plan, requirePartEvidence: true);
        if (recheck is null && content.Count != 0)
        {
            var directory = AgentFirstSaveSetScope.PreflightDirectory(dataRoot, changeId ?? "");
            using var root = OutputDirectory.Pin(dataRoot, FileObjectIdentity.ReadDirectory(dataRoot));
            using var preflight = root.CreateChild(AgentFirstSaveSetScope.PreflightFolderName, allowExisting: true);
            using var approved = preflight.CreateChild(Path.GetFileName(directory));
            using var stored = timing?.Measure("storePrivateContent");
            var bytes = JsonSerializer.SerializeToUtf8Bytes(content, AgentWritePreflight.Wire);
            if (bytes.Length > MaxPreflightContentBytes)
                throw AgentWritePreflight.Block(route, "The set exceeds the private part-content limit.");
            AtomicFile.Write(Path.Combine(approved.Path, AgentFirstSaveSetScope.PreflightContentName), bytes);
        }
        return plan;

        void RequireNoOutputWrites()
        {
            if (observation.Verify(cancel).Count != 0)
                throw AgentWritePreflight.Block(route, "The selected output tree changed during inspection.");
        }
    }

    /// <summary>The comparisons an unverified save-set member leaves out (SPEC/11 §6.5); its body count and solid still compare.</summary>
    internal static readonly string[] ReducedMemberComparisons = ["memberSketchAndFeatureContent", "copySketchContent", "savedSketchContent"];

    // The checkpoint's own probe for one approved unverified member at the act's recheck, read-only: its preconditions and the exact
    // content read must meet the same waived backup rule again, so the recheck reproduces the preflight waiver.
    private static bool ProbeUnverified(ModelDoc2 model, AgentDocumentState state, string configuration, WaiverCollector waivers,
        CancellationToken cancel)
    {
        if (!waivers.Allows(SafetyRules.BackupCheckpointUnverifiableGeometry) && !waivers.Allows(SafetyRules.BackupCheckpointPreconditions))
            return false;
        try
        {
            AgentDocuments.RequireCheckpointPart(model, state);
            _ = AgentDocuments.ReadCheckpointContent(model, configuration, cancel, ownedArtifact: true);
            return false;
        }
        catch (IOException unverifiable) when (WaiveUnverified(unverifiable, state, waivers))
        {
            return true;
        }
    }

    // Waives the backup rule a member's checkpoint probe met: geometry the comparison cannot verify, or a checkpoint precondition.
    private static bool WaiveUnverified(IOException failure, AgentDocumentState state, WaiverCollector waivers)
    {
        var rule = LivePartStructure.IsUnverifiableGeometry(failure) ? SafetyRules.BackupCheckpointUnverifiableGeometry : SafetyRules.RuleOf(failure);
        return rule is SafetyRules.BackupCheckpointUnverifiableGeometry or SafetyRules.BackupCheckpointPreconditions or
                SafetyRules.BackupCheckpointExternalReferences &&
            waivers.TryWaive(rule, [state.Title],
                $"Save-set member '{state.Title}': {failure.Message} It saves from an unverified copy, and its copy and saved file are compared by body count and solid only.");
    }

    internal static void RequireSameCoverage(IReadOnlyList<WritePreflight.OutputEntry> armed,
        IReadOnlyList<WritePreflight.OutputEntry> current)
    {
        if (armed.Count != current.Count || armed.Zip(current).Any(pair =>
                !PathIdentity.Comparer.Equals(pair.First.Path, pair.Second.Path) || pair.First.Directory != pair.Second.Directory ||
                pair.First.Identity != pair.Second.Identity))
            throw AgentWritePreflight.Block(AgentWritePlan.FirstSaveSet,
                "The file and directory coverage changed before the output tree could be hashed.");
    }

    internal static AgentDocumentState RecheckState(AgentDocumentState observed, AgentDocumentState approved) =>
        observed.Type == 1 ? observed with { Dirty = approved.Dirty, Stamp = approved.Stamp } : observed;

    internal static FirstSaveDestinationResult RequireDestinationClosed(string path, AttachedInstance instance, FirstSaveSource save,
        AgentDocumentState? inspectedAssembly, CancellationToken cancel)
    {
        // The exact owned assembly has a checked component inventory even before SaveAs gives it a path.
        // Its individual dependency rows still participate in the generic loaded-output exclusion.
        OpenDocument? row = inspectedAssembly is { Visible: true, Path.Length: 0, Type: 2 } assembly
            ? new OpenDocument("", assembly.Title, true)
            : null;
        return WritePreflight.RequireFirstSaveDestination(path, instance, save, cancel, inspectedUntitledAssembly: row);
    }

    internal static Component[] ReadComponents(ISldWorks app, AssemblyDoc assembly, AgentFirstSaveSetScope scope,
        string dataRoot, CancellationToken cancel)
    {
        var destinations = scope.Targets.Select(target => target.Destination).ToHashSet(PathIdentity.Comparer);
        var files = new Dictionary<string, WriteFileState>(PathIdentity.Comparer);
        var raw = ComObjects.AsArray(assembly.GetComponents(false));
        var result = new List<Component>(raw.Length);
        try
        {
            foreach (var item in raw)
            {
                cancel.ThrowIfCancellationRequested();
                if (item is not Component2 component || component.IsVirtual)
                    throw new IOException("The assembly contains an unsupported virtual or non-part occurrence.");
                var name = component.Name2;
                var path = component.GetPathName() ?? "";
                var model = component.GetModelDoc2();
                try
                {
                    if (model is PartDoc && model is ModelDoc2 part)
                    {
                        var state = AgentDocuments.Observe(app, part);
                        if (scope.Targets.SingleOrDefault(target => target.Document.DocumentRef == state.DocumentRef &&
                            target.Document.Type == 1) is { } member)
                        {
                            result.Add(new(name, path, member.Destination, state.DocumentRef, null));
                            continue;
                        }
                    }
                    if (!Path.IsPathFullyQualified(path) || !ClosedStepPlan.IsPartLeaf(Path.GetFileName(path)) ||
                        model is ModelDoc2 and not PartDoc)
                        throw new IOException($"Occurrence '{name}' must reference a saved native part or an untitled part in the set.");
                    var canonical = WritePreflight.ResolveDeclaredPath(path, $"Part for occurrence '{name}'");
                    if (!PathIdentity.Comparer.Equals(path, canonical) || destinations.Contains(canonical) ||
                        WritePreflight.Contains(dataRoot, canonical))
                        throw new IOException($"Occurrence '{name}' does not have a distinct user-owned saved part path.");
                    if (!files.TryGetValue(canonical, out var disk))
                        files[canonical] = disk = LivePartWritePreflight.ReadFile(canonical);
                    result.Add(new(name, canonical, canonical, null, disk));
                }
                finally { ComObjects.Release(model); }
            }
        }
        finally
        {
            foreach (var item in raw)
                ComObjects.Release(item);
        }
        return [.. result.OrderBy(item => item.Name, StringComparer.Ordinal)];
    }
}
