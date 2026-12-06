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
    internal sealed record Component(string Name, string SourcePath, string Destination, string? SetDocumentRef,
        WriteFileState? Disk);

    internal static AgentWritePlan Inspect(AgentWriteRequest request, AttachedInstance instance, DataRoot data,
        string revision, CancellationToken cancel)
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
        var evidence = new JsonObject();

        for (var index = 0; index < names.Length; index++)
        {
            var target = request.Targets[index];
            var name = names[index];
            using var live = AgentDocuments.Resolve(app, target);
            var state = live.State;
            if (state is not { Visible: true, Path.Length: 0, Configuration.Length: > 0 } ||
                live.Model.IsOpenedReadOnly() || request.ActiveConfiguration is { } expected && state.Configuration != expected)
                throw AgentWritePreflight.Block(route, $"'{target}' must be a visible, writable, untitled document in the approved configuration.");
            var owned = AgentDocuments.RequireFirstSaveOwner(app, state.DocumentRef, request.OwnerSessionId);
            AgentDocuments.RequireUniqueCloseAlias(liveInventory, state);

            if (live.Model is PartDoc && ClosedStepPlan.IsPartLeaf(name))
                AgentDocuments.RequireCheckpointPart(live.Model, state);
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
            targets[index] = new(target, destination, state, owned.ArtifactRef, owned.ChangeId);
            if (request.ExpectedState is not null)
                evidence["observation"] = AgentDocuments.RequireMeasurement(app, live, request).ToJson();
        }

        var scope = new AgentFirstSaveSetScope(folder, identity, outputTree, targets,
            targets.Sum(target => AgentDocuments.ArtifactCaptureMilliseconds(target.ArtifactRef) ?? 0));
        evidence["saveSet"] = scope.ToJson();
        var assembly = targets.SingleOrDefault(target => target.Document.Type == 2);
        if (assembly is not null)
        {
            using var live = AgentDocuments.Resolve(app, assembly.Document.DocumentRef);
            var components = ReadComponents(app, (AssemblyDoc)live.Model, scope, dataRoot, cancel);
            evidence["assemblyComponents"] = JsonSerializer.SerializeToNode(components, AgentWritePreflight.Wire);
            evidence["assemblySnapshot"] = JsonSerializer.SerializeToNode(
                AgentAssemblySnapshot.Read(live.Model, cancel), AgentWritePreflight.Wire);
        }

        foreach (var target in targets)
            RequireDestinationClosed(target.Destination, instance, assembly?.Document, cancel);

        WritePreflight.RequireBackupCapability(data, output.Identity, checked(outputTree.Sum(item => item.Length ?? 0) +
            targets.Sum(target => scope.Existing(target)?.Length ?? 0)));
        if (!liveInventory.ToHashSet().SetEquals(AgentDocuments.Inventory(app)))
            throw AgentWritePreflight.Block(route, "The selected live documents changed during inspection.");
        RequireNoOutputWrites();
        var plan = new AgentWritePlan(request, route, revision, true, "manual-checked-copy", null, null,
            request.ExpectedState is null ? null : (JsonObject?)JsonSerializer.SerializeToNode(targets[0].Document, AgentWritePreflight.Wire), evidence);
        _ = AgentFirstSaveSetScope.Read(plan);
        return plan;

        void RequireNoOutputWrites()
        {
            if (observation.Verify(cancel).Count != 0)
                throw AgentWritePreflight.Block(route, "The selected output tree changed during inspection.");
        }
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

    internal static void RequireDestinationClosed(string path, AttachedInstance instance,
        AgentDocumentState? inspectedAssembly, CancellationToken cancel)
    {
        // The exact owned assembly has a checked component inventory even before SaveAs gives it a path.
        // Its individual dependency rows still participate in the generic loaded-output exclusion.
        OpenDocument? row = inspectedAssembly is { Visible: true, Path.Length: 0, Type: 2 } assembly
            ? new OpenDocument("", assembly.Title, true)
            : null;
        WritePreflight.RequireSplitOutputClosed(path, instance, cancel, observeUntitledParts: true, inspectedUntitledAssembly: row);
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
