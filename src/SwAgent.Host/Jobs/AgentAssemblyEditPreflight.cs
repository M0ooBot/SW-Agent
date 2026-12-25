using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Host.Connection;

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
        var copied = ComponentCopies(snapshot.Components,
            componentInputs.Where(input => input.Live is not null).Select(input => input.Path), AgentDocuments.Inventory(app),
            reaching.Length != 0, out var unlisted);
        if (unlisted.Length != 0)
            throw AgentWritePreflight.Block(route, "A loaded part with unsaved changes is not in the open document inventory, so its live " +
                "copy could not be planned: " + string.Join(", ", unlisted.Select(path => $"'{path}'")) + ". Nothing was changed.",
                SafetyRules.BackupAssemblyComponentCopy);
        // Twice the expected size free on the backup volume, like the other backup routes.
        var copyBytes = copied.Sum(document => UnrestrictedSnippetAct.SizeOf(document.Path));
        if (copied.Length != 0 && UnrestrictedSnippetAct.NoRoom(data.Root, copyBytes,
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
        {
            evidence[ComponentCopiesEvidence] = JsonSerializer.SerializeToNode(copied, wire);
            evidence[ComponentCopyBytesEvidence] = copyBytes;
        }
        if (request.ExpectedState is not null)
            evidence["observation"] = AgentDocuments.RequireMeasurement(app, resolved, request).ToJson();
        if (options.DiscardUnsaved)
            evidence["discardUnsaved"] = true;
        return new(request, route, revision, options.DiscardUnsaved, "manual-assembly-copy",
            resolved.State.Path, null, (JsonObject)JsonSerializer.SerializeToNode(resolved.State, wire)!, evidence);
    }
    /// <summary>The size of the saved files of the parts that get a live copy, shown in the review.</summary>
    internal const string ComponentCopyBytesEvidence = "componentCopyBytes";

    /// <summary>
    /// The loaded saved parts with unsaved changes that get a live copy before the snippet runs: every one without a window,
    /// whatever the snippet names, and every one when it names a way to reach a component's document. Suppressing, deleting or
    /// replacing the last occurrence of a part without a window closes it and drops its changes (experiment 3b), and which
    /// occurrences a snippet will touch cannot be known from its text.
    /// </summary>
    /// <param name="components">The assembly's occurrences, at every level.</param>
    /// <param name="inputs">The paths of the declared component inputs that are open, which the snippet may insert and remove.</param>
    /// <param name="inventory">The open documents.</param>
    /// <param name="reaches">Whether the snippet names a way to reach a component's document.</param>
    /// <param name="unlisted">The paths that need a copy and are not in the inventory.</param>
    /// <returns>The documents to copy.</returns>
    internal static AgentDocumentState[] ComponentCopies(IEnumerable<AssemblyOccurrence> components, IEnumerable<string> inputs,
        IReadOnlyList<AgentDocumentState> inventory, bool reaches, out string[] unlisted)
    {
        // A virtual part is inside the assembly, so the assembly's own checked copy holds it.
        var dirty = components.Where(component => !component.Virtual && component.DocumentDirty == true && component.Path.Length != 0)
            .Select(component => component.Path)
            .Concat(inputs.Where(path => inventory.Any(document => document.Dirty && PathIdentity.Comparer.Equals(document.Path, path))))
            .ToHashSet(PathIdentity.Comparer);
        unlisted = [.. dirty.Where(path => !inventory.Any(document => PathIdentity.Comparer.Equals(document.Path, path)))];
        return [.. inventory.Where(document => dirty.Contains(document.Path) && (reaches || !document.Visible))
            .OrderBy(document => document.Path, PathIdentity.Comparer)];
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
