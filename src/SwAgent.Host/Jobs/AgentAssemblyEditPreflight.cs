using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Host.Connection;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

internal sealed record AssemblyEditOptions(bool PreserveExisting, bool ExpectNoNetChange, bool DiscardUnsaved,
    string[] MayChange, double TransformTolerance)
{
    internal static AssemblyEditOptions Read(JsonObject parameters)
    {
        var tolerance = AgentAssemblySnapshot.DefaultTolerance;
        if (parameters.ContainsKey("transformTolerance") &&
            (parameters["transformTolerance"] is not JsonValue number || !number.TryGetValue<double>(out tolerance) ||
                !double.IsFinite(tolerance) || tolerance < 0))
            throw new ArgumentException("params.transformTolerance must be a finite non-negative number.");
        var mayChange = Array.Empty<string>();
        if (parameters.ContainsKey("mayChange"))
        {
            if (parameters["mayChange"] is not JsonArray items || items.Any(item =>
                    item is not JsonValue value || !value.TryGetValue<string>(out var token) || string.IsNullOrEmpty(token)))
                throw new ArgumentException("params.mayChange must be an array of component identities.");
            mayChange = items.Select(item => item!.GetValue<string>()).Distinct(StringComparer.Ordinal).ToArray();
        }
        return new(Boolean("preserveExisting"), Boolean("expectNoNetChange"), Boolean("discardUnsaved"), mayChange, tolerance);

        bool Boolean(string name) => !parameters.ContainsKey(name) ? false :
            parameters[name] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag :
            throw new ArgumentException($"params.{name} must be a boolean.");
    }
}

internal sealed record AssemblyEditFile(string Path, WriteFileState State);

internal static class AgentAssemblyEditPreflight
{
    internal static AgentWritePlan Inspect(AgentWriteRequest request, AttachedInstance instance, DataRoot data,
        AgentDocument resolved, CancellationToken cancel, Action<AgentAssemblySnapshot>? observe = null)
    {
        const string route = AgentWritePlan.LiveAssemblyEdit;
        var app = (ISldWorks)instance.App;
        string revision = app.RevisionNumber();
        if (StepRevisionQualification.Refusal(revision, route) is { } refusal)
            throw AgentWritePreflight.Block(route, refusal, StepRevisionQualification.RefusalRule(revision, route));
        if (request.RecoveryPolicy != "agent-managed" || request.OutputFolder is not null)
            throw AgentWritePreflight.Block(route, "Live assembly edits require agent-managed recovery and no output folder.",
                request.RecoveryPolicy != "agent-managed" ? SafetyRules.ContractVerifiedOnly : null);
        if (resolved.Model is not AssemblyDoc assembly || !resolved.State.Visible || resolved.Model.IsOpenedReadOnly() ||
            string.IsNullOrEmpty(resolved.State.Configuration))
            throw AgentWritePreflight.Block(route, "Supply an open, visible and writable native assembly.");
        if (request.ActiveConfiguration is { } expected && expected != resolved.State.Configuration)
            throw AgentWritePreflight.Block(route, "Activate the declared assembly configuration before submitting the edit.",
                SafetyRules.ContractActiveConfiguration);
        var privateRoot = WritePreflight.Resolve(data.Root);
        if (resolved.State.Path.Length != 0 && WritePreflight.Contains(privateRoot, resolved.State.Path))
            throw AgentWritePreflight.Block(route, "The target is inside private worker data.", SafetyRules.FloorPrivateDataRoot);
        var options = AssemblyEditOptions.Read(request.Params);
        if (assembly.GetLightWeightComponentCount() > 0)
            throw AgentWritePreflight.Block(route, ResolveLightweight, SafetyRules.BackupAssemblyCheckpoint);
        var snapshot = AgentAssemblySnapshot.Read(resolved.Model, cancel);
        observe?.Invoke(snapshot);
        if (snapshot.VerifiedStructureBlocker() is { } structuralReason)
            throw AgentWritePreflight.Block(route, structuralReason, SafetyRules.BackupAssemblyCheckpoint);
        if (LightweightBlocker(snapshot) is { } lightweight)
            throw AgentWritePreflight.Block(route, lightweight, SafetyRules.BackupAssemblyCheckpoint);
        var allowedMoves = new List<string>(options.MayChange.Length);
        using (var reads = new AssemblyReads())
        {
            var extension = reads.Keep(resolved.Model.Extension);
            var model = (AssemblyDoc)resolved.Model;
            OccurrenceIdentityIndex<Component2>? suppressed = null;
            var byName = snapshot.Components.ToDictionary(item => item.Name, StringComparer.Ordinal);
            foreach (var identity in options.MayChange)
            {
                var nativeToken = AssemblyObjectReference.Decode(identity, resolved.State.DocumentRef, "component");
                if (AgentAssemblySnapshot.ResolveOccurrence(model, extension, nativeToken, reads, FindSuppressed) is not Component2 native ||
                    !byName.TryGetValue(native.Name2, out var allowed) ||
                    !AgentAssemblySnapshot.SameIdentity(extension, allowed.Identity, nativeToken))
                    throw AgentWritePreflight.Block(route, "params.mayChange contains a component identity absent from the assembly.");
                allowedMoves.Add(allowed.Identity);
            }

            Component2? FindSuppressed(string identity) =>
                (suppressed ??= AgentAssemblySnapshot.SuppressedOccurrences(model, extension, reads)).Find(identity);
        }
        var componentInputs = AgentAssemblyCreate.InspectInputs(request.Targets.Skip(1), instance, data, route, cancel);
        var openPaths = AgentDocuments.Inventory(app).Select(item => item.Path).ToHashSet(PathIdentity.Comparer);
        var unloaded = snapshot.Components.Where(component => !component.Virtual && component.DocumentDirty is null &&
                !openPaths.Contains(component.Path)).Select(component => component.Path).Distinct(PathIdentity.Comparer).ToArray();
        if (unloaded.Length != 0)
        {
            var workingDirectory = app.GetCurrentWorkingDirectory();
            try
            {
                foreach (var path in unloaded)
                {
                    cancel.ThrowIfCancellationRequested();
                    _ = WritePreflight.ResolveDeclaredPath(path, "Unloaded occurrence");
                    WritePreflight.RequireClosedIndependentPart(app, path);
                }
            }
            finally { AgentAssemblyCreate.RestoreWorkingDirectory(app, workingDirectory); }
        }
        var paths = snapshot.Components.Where(component => !component.Virtual).Select(component => component.Path)
            .Append(resolved.State.Path).Concat(componentInputs.Select(input => input.Path))
            .Where(path => path.Length != 0).Distinct(PathIdentity.Comparer).Order(PathIdentity.Comparer).ToArray();
        var files = paths.Select(path =>
        {
            cancel.ThrowIfCancellationRequested();
            return new AssemblyEditFile(path, LivePartWritePreflight.ReadFile(path));
        }).ToArray();
        var unprotected = snapshot.Components.Where(component => component.DocumentDirty == true)
            .Select(component => component.Name).ToArray();
        // SPEC/11 §6.4 item 6 (#64 reviews): a snippet that names a way to reach a component's document gets a live copy of every loaded
        // saved part with unsaved changes before it runs, in every mode: such a part cannot be reloaded to its state before the edit.
        // The same scan withdraws the in-context excuse at act. The plan binds each copied part's live state, which the act's copy checks
        // before it saves.
        var reaching = ComponentDocumentAccess.Find(request.Code);
        var inventory = AgentDocuments.Inventory(app);
        var windowless = Windowless(app, inventory);
        // Only what this assembly's components are or load can be closed by the edit: another assembly's parts stay.
        IReadOnlyCollection<string> closable = windowless.Count == 0 ? [] :
            AgentWriteAct.Unloadable(snapshot.Components.Where(component => !component.Virtual).Select(component => component.Path),
                LoadedPartEdit.ReadDependencies(app, cancel).Select(node => (node.State.Path, node.Dependencies)));
        // An assembly's equations or design table can suppress a component from a value the snippet sets.
        var unloads = !ComponentUnloadFreeCalls.Only(request.Code) || snapshot.Equations.Length != 0 || HasDesignTable(resolved.Model);
        var (copied, unlisted) = ComponentCopies(snapshot.Components, inventory, windowless.Contains, closable, reaching.Length != 0, unloads);
        var skipped = unloads ? 0 : ComponentCopies(snapshot.Components, inventory, windowless.Contains, closable, reaching.Length != 0, true)
            .Listed.Length - copied.Length;
        // Twice the expected size free on the backup volume, like the other backup routes.
        var copyBytes = copied.Select(document => document.Path).Concat(unlisted).Sum(UnrestrictedSnippetAct.SizeOf);
        if (copied.Length + unlisted.Length != 0 && UnrestrictedSnippetAct.NoRoom(data.Root, copyBytes,
                "live copies of the loaded parts with unsaved changes") is { } noRoom)
            throw AgentWritePreflight.Block(route, noRoom, SafetyRules.BackupAssemblyComponentCopy);

        // Third review, finding A: the loaded parts whose saved file SolidWorks holds against other writers, the first proof that the file
        // is the version loaded, which the act needs before it reloads a part to restore it (AgentWriteAct.RestoreBlocker). Only a part this
        // SolidWorks loaded writable is probed (fourth review, finding 2).
        string[] held = [.. snapshot.Components.Where(component => !component.Virtual && component.Path.Length != 0).Select(component => component.Path)
            .Concat(componentInputs.Where(input => input.Live is not null).Select(input => input.Path))
            .Where(openPaths.Contains).Distinct(PathIdentity.Comparer).Where(path =>
            {
                using var part = AgentDocuments.Resolve(app, path);
                return ProtectedPartReload.HeldAtPlan(part.Model.IsOpenedReadOnly(), path);
            }).Order(PathIdentity.Comparer)];

        var wire = AgentWritePreflight.Wire;
        var evidence = new JsonObject
        {
            ["assemblySnapshotSha256"] = snapshot.Fingerprint(),
            ["assemblyAllowedMoves"] = JsonSerializer.SerializeToNode(allowedMoves, wire),
            ["assemblyFiles"] = JsonSerializer.SerializeToNode(files, wire),
            ["componentInputs"] = JsonSerializer.SerializeToNode(componentInputs, wire),
            ["unprotected"] = JsonSerializer.SerializeToNode(unprotected, wire),
        };
        if (reaching.Length != 0)
            evidence[ComponentAccessEvidence] = JsonSerializer.SerializeToNode(reaching, wire);
        if (held.Length != 0)
            evidence[HeldComponentsEvidence] = JsonSerializer.SerializeToNode(held, wire);
        if (copied.Length != 0)
            evidence[ComponentCopiesEvidence] = JsonSerializer.SerializeToNode(copied, wire);
        if (unlisted.Length != 0)
            evidence[UnlistedCopiesEvidence] = JsonSerializer.SerializeToNode(unlisted, wire);
        if (copied.Length + unlisted.Length != 0)
            evidence[ComponentCopyBytesEvidence] = copyBytes;
        if (skipped != 0)
            evidence[SkippedCopiesEvidence] = skipped;
        if (request.ExpectedState is not null)
            evidence["observation"] = AgentDocuments.RequireMeasurement(app, resolved, request).ToJson();
        if (options.DiscardUnsaved)
            evidence["discardUnsaved"] = true;
        return new(request, route, revision, options.DiscardUnsaved, "manual-assembly-copy",
            resolved.State.Path, null, (JsonObject)JsonSerializer.SerializeToNode(resolved.State, wire)!, evidence);
    }
    /// <summary>The size of the saved files of the parts that get a live copy, shown in the review.</summary>
    internal const string ComponentCopyBytesEvidence = "componentCopyBytes";

    /// <summary>The paths of changed components missing from the document list, copied through the component's model.</summary>
    internal const string UnlistedCopiesEvidence = "componentCopiesUnlisted";

    /// <summary>How many copies of windowless documents were left out because the snippet can unload nothing.</summary>
    internal const string SkippedCopiesEvidence = "componentCopiesSkipped";

    private static bool HasDesignTable(ModelDoc2 model)
    {
        var extension = model.Extension;
        try { return extension.HasDesignTable(); }
        finally { ComObjects.Release(extension); }
    }

    /// <summary>
    /// The changed open documents that are hidden or have no model view. A document can be reported visible and have none.
    /// </summary>
    private static HashSet<string> Windowless(ISldWorks app, AgentDocumentState[] inventory)
    {
        // A hidden one needs no call to be known.
        var windowless = inventory.Where(document => document.Dirty && !document.Visible).Select(document => document.DocumentRef)
            .ToHashSet(StringComparer.Ordinal);
        var shown = inventory.Where(document => document.Dirty && document.Visible).Select(document => document.DocumentRef)
            .ToHashSet(StringComparer.Ordinal);
        if (shown.Count == 0)
            return windowless;
        foreach (var opened in AgentDocuments.OpenDocuments(app, (reference, _) => shown.Contains(reference)))
            using (opened)
            {
                var extension = opened.Model.Extension;
                try
                {
                    if (extension.GetModelViewCount() == 0)
                        windowless.Add(opened.State.DocumentRef);
                }
                finally { ComObjects.Release(extension); }
            }
        return windowless;
    }

    /// <summary>
    /// The documents with unsaved changes that get a live copy before the snippet runs. Unless the snippet can unload nothing:
    /// every one without a window that the assembly's components are or load, since deleting, suppressing or replacing a
    /// component closes its part and what only that part loads, and their changes with them (experiment 3b). With a snippet that names a way to reach a
    /// component's document: every component's part as well. A virtual part is inside the assembly, whose own copy holds it.
    /// </summary>
    /// <param name="components">The assembly's occurrences, at every level.</param>
    /// <param name="inventory">The open documents.</param>
    /// <param name="windowless">Whether the document of this reference has no window.</param>
    /// <param name="closable">The paths of the components and of what they load.</param>
    /// <param name="reaches">Whether the snippet names a way to reach a component's document.</param>
    /// <param name="unloads">Whether the edit may close or reload a document.</param>
    /// <returns>The listed documents to copy, and the changed components' paths that are missing from the list.</returns>
    internal static (AgentDocumentState[] Listed, string[] Unlisted) ComponentCopies(IEnumerable<AssemblyOccurrence> components,
        IReadOnlyList<AgentDocumentState> inventory, Func<string, bool> windowless, IReadOnlyCollection<string> closable, bool reaches,
        bool unloads)
    {
        var occurrences = components.Where(component => component.Path.Length != 0).ToArray();
        var embedded = occurrences.Where(component => component.Virtual).Select(component => component.Path)
            .ToHashSet(PathIdentity.Comparer);
        var changed = occurrences.Where(component => !component.Virtual && component.DocumentDirty == true)
            .Select(component => component.Path).ToHashSet(PathIdentity.Comparer);
        AgentDocumentState[] listed = [.. inventory.Where(document => document.Dirty && !embedded.Contains(document.Path) &&
                (reaches && changed.Contains(document.Path) ||
                    unloads && windowless(document.DocumentRef) && closable.Contains(document.Path, PathIdentity.Comparer)))
            .OrderBy(document => document.Path, PathIdentity.Comparer)];
        string[] unlisted = !reaches && !unloads ? [] :
            [.. changed.Where(path => !inventory.Any(document => PathIdentity.Comparer.Equals(document.Path, path)))
                .Order(PathIdentity.Comparer)];
        return (listed, unlisted);
    }

    internal const string ResolveLightweight = "Resolve lightweight occurrences before submitting a live assembly edit.";

    /// <summary>The plan evidence naming the loaded parts with unsaved changes the act copies before the snippet (SPEC/11 §6.4 item 6).</summary>
    internal const string ComponentCopiesEvidence = "componentCopies";

    /// <summary>The plan evidence naming the calls through which the snippet can reach a component's document (SPEC/11 §6.4 item 6).</summary>
    internal const string ComponentAccessEvidence = "componentAccess";

    /// <summary>The plan evidence naming the loaded parts whose saved file refused a deny-write open (SPEC/11 §6.4 item 6).</summary>
    internal const string HeldComponentsEvidence = "heldComponents";

    internal static string? LightweightBlocker(AgentAssemblySnapshot snapshot) =>
        snapshot.HasLightweightOccurrences() ? ResolveLightweight : null;
}
