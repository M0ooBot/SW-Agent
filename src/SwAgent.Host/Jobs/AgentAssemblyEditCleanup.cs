using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Host.Documents;
using SwAgent.Win32.Files;
using SwAgent.Core.Timing;
using SwAgent.Host.Connection;
using SwAgent.Host.Journal;

namespace SwAgent.Host.Jobs;

internal static class AgentAssemblyEditCleanup
{
    private static JsonSerializerOptions Wire => AgentWritePreflight.Wire;

    internal sealed record Receipt(InstanceRef Instance, string Owner, string WorkerGeneration, AgentDocumentArtifact Artifact,
        WriteFileState? Disk, AssemblyObjectSet Created, double Tolerance, OpenedInput[]? Inputs = null);

    /// <summary>A component input the worker opened itself, hidden and read-only, for the edit.</summary>
    /// <param name="DocumentRef">The window it was opened as.</param>
    /// <param name="Path">Its file.</param>
    /// <param name="Disk">The file as it was approved.</param>
    internal sealed record OpenedInput(string DocumentRef, string Path, WriteFileState Disk);

    internal static AgentDocumentArtifact? Retain(string root, string changeId, string owner, InstanceRef instance,
        string workerGeneration, AgentDocumentState document, WriteFileState? disk, AssemblyObjectSet created, double tolerance,
        OpenedInput[]? inputs = null)
    {
        if (created.Components.Length + created.Mates.Length == 0)
            return null;
        var artifact = new AgentDocumentArtifact("artifact:" + Guid.NewGuid().ToString("N"), changeId, document);
        var receipt = new Receipt(instance, owner, workerGeneration, artifact, disk, created, tolerance, inputs);
        AtomicFile.Write(Path.Combine(root, AgentDocumentTools.AssemblyEditReceiptName), JsonSerializer.SerializeToUtf8Bytes(receipt, Wire), flushToDisk: true);
        return artifact;
    }

    internal static bool HasReceipt(DataRoot data, AgentCleanupRequest request) =>
        request.PriorChangeId is { } prior && File.Exists(Path.Combine(data.BackupsDir, prior, AgentDocumentTools.AssemblyEditReceiptName));

    internal static AgentCleanupPlan Inspect(ISldWorks app, DataRoot data, AgentCleanupRequest request,
        string? workerGeneration, CancellationToken cancel)
    {
        using var reads = JobCommandScope.Reads();
        var (receipt, hash) = Read(data, request);
        using var document = Resolve(app, receipt, workerGeneration, request.AssemblyLifetime);
        var baseline = AgentAssemblySnapshot.Read(document.Model, cancel);
        var selection = PlanRemovals(document.Model, baseline, receipt);
        return BuildPlan(request, receipt, hash, document.State, selection);
    }

    private static AgentCleanupPlan BuildPlan(AgentCleanupRequest request, Receipt receipt, string hash,
        AgentDocumentState document, Removals selection)
    {
        if (selection.Mates.Length == 0 && selection.Components.Length == 0)
            throw new IOException("No created assembly object could be safely removed. Retained: " + string.Join("; ", selection.Retained));
        return new(request, receipt.Artifact with { Document = document }, AssemblyEditEvidence:
            JsonSerializer.SerializeToNode(new { hash, selection }, Wire)!.AsObject());
    }

    internal static JsonObject Cleanup(ISldWorks app, DataRoot data, AgentCleanupActRequest act, string root,
        HiddenDoc<ModelDoc2> hidden, Func<bool> isHolding, Action<ChangeBoundary> boundary, Action<JobFinding> report,
        Action<string> trace, string? workerGeneration,
        CancellationToken cancel)
    {
        JobMeasurements.SetRoute("cleanup");
        using var phase = JobMeasurements.Phase("close");
        var request = act.Plan.Request;
        var (receipt, hash) = Read(data, request);
        if (receipt.Owner != act.OwnerSessionId)
            throw new IOException("The cleanup requester does not own the recorded live assembly change.");
        RequireHold();
        using var document = Resolve(app, receipt, workerGeneration, request.AssemblyLifetime);
        using var ui = new UiDocumentScope();
        var target = ui.Identify(document.Model);
        if (ui.Active(app) != target)
            throw new IOException("Activate the exact original assembly before removing created objects.");
        var baseline = AgentAssemblySnapshot.Read(document.Model, cancel);
        var eligible = PlanRemovals(document.Model, baseline, receipt);
        RequirePlan(document.State, receipt, hash, eligible);
        trace("initialPlanVerified");
        var inventory = ui.Inventory(app);
        var session = ClosedStepAct.CaptureSession(app, ui, cancel);
        if (session.Models[target.Identity].Selection.Picks.Count != 0)
            throw new IOException("Clear the live target selection before cleanup. Its current objects were retained.");
        var protectedPaths = baseline.Components.Where(item => !item.Virtual).Select(item => item.Path)
            .Concat(inventory.Select(doc => doc.Path)).Where(path => path.Length != 0).Distinct(PathIdentity.Comparer).ToArray();
        using var disk = protectedPaths.Length == 0 ? null : FileWriteObservation.Arm(protectedPaths, cancel);
        disk?.CaptureBaseline(cancel);
        var checkpoint = AgentAssemblyCheckpoint.Capture(app, document, baseline, request.Instance, root, hidden, RequireHold, receipt.Tolerance,
            cancel, allowUnprotectedChildRegen: true);
        ClosedStepAct.RequireSession(app, ui, session, cancel);
        report(new("checkpointRetained", checkpoint.CopyPath, checkpoint.CheckpointId));
        trace("checkpointVerified");
        var (latestReceipt, latestHash) = Read(data, request);
        RequireHold();
        using var revalidated = Resolve(app, latestReceipt, workerGeneration, request.AssemblyLifetime);
        var afterCopy = AgentAssemblySnapshot.Read(revalidated.Model, cancel);
        RequirePlan(revalidated.State, latestReceipt, latestHash, PlanRemovals(revalidated.Model, afterCopy, latestReceipt));
        if (!baseline.Compare(document.Model, afterCopy, receipt.Tolerance).IsEmpty)
            throw new IOException("The assembly graph changed across the checked cleanup copy.");
        RequireHold();
        trace("postCheckpointPlanVerified");
        boundary(ChangeBoundary.Acting);
        AgentAssemblySnapshot? nextSnapshot = afterCopy;
        var removed = new List<string>();
        using var reads = new AssemblyReads();
        var ext = reads.Keep(document.Model.Extension);
        try
        {
            foreach (var item in eligible.Mates)
            {
                RequireHold();
                var current = SnapshotForRemoval();
                if (FindMate(ext, reads, item.Identity, current) is not { } mate ||
                    !AgentAssemblySnapshot.SameMate(item, mate, extension: ext) ||
                    AgentAssemblySnapshot.Resolve(ext, item.Identity, reads) is not Feature feature)
                    throw new IOException($"The created mate '{item.Name}' changed during cleanup.");
                if (EquationReferences(current, mate.Name) || NativeDependents(feature, reads).Length != 0)
                    throw new IOException($"A native feature now depends on mate '{item.Name}'. It was retained.");
                Delete(() => feature.Select2(false, 0), item.Name, item.Identity);
            }
            foreach (var item in eligible.Components)
            {
                RequireHold();
                var current = SnapshotForRemoval();
                if (FindComponent((AssemblyDoc)document.Model, ext, reads, item.Identity, current) is not { } occurrence ||
                    !SameComponent(item, occurrence, receipt.Tolerance) || EquationReferences(current, occurrence.Name) ||
                    Referrers(current, occurrence.Name).Any() ||
                    AgentAssemblySnapshot.ResolveOccurrence((AssemblyDoc)document.Model, ext, item.Identity, reads) is not Component2 component)
                    throw new IOException($"The created occurrence '{item.Name}' changed or is still referenced.");
                var sources = NativeDependents(OccurrenceFeature(document.Model, component, reads), reads);
                if (sources.Length != 0 || HasNativeMates(component, reads))
                    throw new IOException($"Another native feature or mate now depends on occurrence '{item.Name}'. It was retained.");
                Delete(() => component.Select4(false, null, false), item.Name, item.Identity);
            }
        }
        finally
        {
            if (isHolding()) document.Model.ClearSelection2(true);
            if (disk is not null)
                LiveEditDiskVerification.RequireUnchanged([], disk.Verify(CancellationToken.None), report);
        }

        boundary(ChangeBoundary.Verifying);
        trace("verifying");
        VerifySurvivors(inventory);

        // The created objects are gone and verified; what the edit left open of its own is closed now, or named. The assembly
        // is not rebuilt for that: it would run whatever the user has pending.
        var inputs = receipt.Inputs ?? [];
        var retainedInputs = CloseInputs(app, ui, inputs, SameEpoch(receipt.WorkerGeneration, workerGeneration), RequireHold,
            report, cancel);
        // The closes came after the checks, so the saved files and the survivors are checked again.
        if (inputs.Length != 0)
        {
            if (disk is not null)
                LiveEditDiskVerification.RequireUnchanged([], disk.Verify(CancellationToken.None), report);
            var open = ui.Inventory(app);
            VerifySurvivors([.. inventory.Where(doc => open.Contains(doc) || inputs.All(input =>
                !PathIdentity.Comparer.Equals(input.Path, doc.Path)))]);
        }
        return JsonSerializer.SerializeToNode(new
        {
            outcome = eligible.Retained.Length == 0 ? "success" : "partial",
            stage = "verified",
            actDispatched = true,
            act.ChangeId,
            act.PlanHash,
            act.Plan.Route,
            act.Plan.RecoveryGuarantee,
            checkpointId = checkpoint.CheckpointId,
            checkpoint,
            artifacts = new[] { new { act.Plan.Artifact.ArtifactRef, disposition = eligible.Retained.Length == 0 ? "removed" : "partial" } },
            removed,
            retained = eligible.Retained,
            retainedComponentInputs = retainedInputs,
        }, Wire)!.AsObject();

        // The inventory is the one expected; every other document is as it was; the assembly lost exactly the removed objects.
        void VerifySurvivors(IReadOnlyCollection<UiDocument> expected)
        {
            if (!expected.ToHashSet().SetEquals(ui.Inventory(app)))
                throw new IOException("The open document inventory changed while removing assembly objects.");
            var survivingSession = ClosedStepAct.CaptureSession(app, ui, cancel);
            var closed = inventory.Where(doc => !expected.Contains(doc)).Select(doc => doc.Identity).ToHashSet();
            foreach (var (identity, original) in session.Models.Where(item => item.Key != target.Identity && !closed.Contains(item.Key)))
            {
                var current = survivingSession.Models[identity];
                var bystander = original.Selection.Document;
                using var live = AgentDocuments.Resolve(app, bystander.Path.Length == 0 ? "doc:" + bystander.Title : bystander.Path);
                if (original.Visible != current.Visible || !original.State.SameAs(current.State) ||
                    !original.Selection.Matches(ui, current.Selection, live.Model))
                    throw new IOException($"Cleanup changed protected document '{bystander.Title}'.");
            }
            var after = AgentAssemblySnapshot.Read(document.Model, cancel);
            var difference = baseline.Compare(document.Model, after, receipt.Tolerance);
            if (difference.Created.Components.Length != 0 || difference.Created.Mates.Length != 0 ||
                difference.ChangedComponents.Length != 0 || difference.ChangedMates.Length != 0 ||
                difference.Moved.Length != 0 || difference.EquationsChanged || difference.FeaturesChanged is not null ||
                difference.ConfigurationsChanged ||
                !difference.Removed.Components.Select(item => item.Name).ToHashSet(StringComparer.Ordinal)
                    .SetEquals(eligible.Components.Select(item => item.Name)) ||
                !difference.Removed.Mates.Select(item => item.Name).ToHashSet(StringComparer.Ordinal)
                    .SetEquals(eligible.Mates.Select(item => item.Name)))
            {
                report(new("assemblyCleanupDifference", document.State.Path, JsonSerializer.Serialize(difference, Wire)));
                throw new IOException("Cleanup did not remove exactly the still-owned assembly objects without changing the survivors.");
            }
        }

        AgentAssemblySnapshot SnapshotForRemoval()
        {
            var current = nextSnapshot ?? AgentAssemblySnapshot.Read(document.Model, cancel);
            nextSnapshot = null;
            return current;
        }

        void Delete(Func<bool> select, string name, string identity)
        {
            if (!SameEpoch(receipt.WorkerGeneration, workerGeneration))
                RequireSavedLifetime(receipt, request.AssemblyLifetime);
            RequireHold();
            document.Model.ClearSelection2(true);
            var selection = reads.Keep(document.Model.SelectionManager as SelectionMgr);
            if (!select() || selection is null || selection.GetSelectedObjectCount2(-1) != 1 ||
                reads.Keep(selection.GetSelectedObject6(1, -1)) is not { } item ||
                !AgentAssemblySnapshot.SameIdentity(ext, identity, AgentAssemblySnapshot.Token(ext, item)))
                throw new IOException($"SolidWorks did not select the approved assembly object '{name}'.");
            trace("deleteReady:" + name);
            RequireHold();
            if (!SameEpoch(receipt.WorkerGeneration, workerGeneration))
                RequireSavedLifetime(receipt, request.AssemblyLifetime);
            RequireHold();
            if (!ext.DeleteSelection2(0))
                throw new IOException($"SolidWorks did not remove the approved assembly object '{name}'.");
            removed.Add(name);
            trace("deleteCompleted:" + name);
            report(new("assemblyObjectRemoved", document.State.Path, name));
        }

        void RequireHold()
        {
            cancel.ThrowIfCancellationRequested();
            if (!isHolding())
                throw new IOException("SolidWorks input was released before assembly cleanup completed.");
        }

        void RequirePlan(AgentDocumentState state, Receipt candidate, string candidateHash, Removals selection)
        {
            RequireHold();
            if (!JsonNode.DeepEquals(JsonSerializer.SerializeToNode(BuildPlan(request, candidate, candidateHash, state, selection), Wire),
                    JsonSerializer.SerializeToNode(act.Plan, Wire)))
                throw new IOException("The approved assembly cleanup state changed.");
        }
    }

    /// <summary>
    /// Closes each component input the worker opened that is still the same hidden, read-only, unchanged window with the same
    /// file and that no open document may hold. Any other that is still the worker's is left open and named. Nothing is
    /// rebuilt: SolidWorks keeps a removed component's part loaded until the assembly is next rebuilt, and then the close
    /// does nothing and the part is named.
    /// </summary>
    /// <param name="app">SolidWorks.</param>
    /// <param name="ui">The UI identities of this pass.</param>
    /// <param name="inputs">The inputs the edit recorded.</param>
    /// <param name="sameWorker">Whether the worker that opened them is this one.</param>
    /// <param name="requireHold">Refuses without the input hold.</param>
    /// <param name="report">Receives one finding per input that is closed or left open.</param>
    /// <param name="cancel">Cancels between reads.</param>
    /// <returns>The paths left open.</returns>
    /// <exception cref="IOException">A close changed the open documents beyond the input.</exception>
    internal static string[] CloseInputs(ISldWorks app, UiDocumentScope ui, OpenedInput[] inputs, bool sameWorker,
        Action requireHold, Action<JobFinding> report, CancellationToken cancel)
    {
        var retained = new List<string>();
        foreach (var input in inputs)
        {
            cancel.ThrowIfCancellationRequested();
            var changedOthers = false;
            try
            {
                if (!AgentDocuments.Inventory(app).Any(open => PathIdentity.Comparer.Equals(open.Path, input.Path)))
                    continue;
                requireHold();
                if (!sameWorker)
                    throw new IOException("The SolidWorks worker changed since, so whether this is the window it opened is unknown.");
                using var part = AgentDocuments.Resolve(app, input.Path);
                // Another window of the same file: ours is gone, and this one is not SW-Agent's to name.
                if (part.State.DocumentRef != input.DocumentRef)
                    continue;
                if (part.State.Visible)
                    throw new IOException("It has a window now.");
                if (part.State.Dirty)
                    throw new IOException("It has unsaved changes.");
                if (!part.Model.IsOpenedReadOnly())
                    throw new IOException("It is open for writing now.");
                if (LivePartWritePreflight.ReadFile(input.Path) != input.Disk)
                    throw new IOException("Its file changed since the edit opened it.");
                var target = ui.Identify(part.Model);
                foreach (var holder in ui.Inventory(app).Where(doc => doc.Identity != target.Identity))
                {
                    using var borrower = AgentDocuments.Resolve(app, holder.Path.Length == 0 ? "doc:" + holder.Title : holder.Path);
                    if (AgentAssemblyReferences.CloseBlocker(borrower.Model, target, ui, cancel) is { } why)
                        throw new IOException($"'{holder.Title}' may hold it: {why}.");
                }
                AgentDocuments.RequireUniqueCloseAlias(AgentDocuments.Inventory(app), part.State);
                requireHold();
                var expected = ui.Inventory(app).ToHashSet();
                app.CloseDoc(part.State.Title);
                var after = ui.Inventory(app);
                var closed = !after.Contains(target);
                if (closed)
                    expected.Remove(target);
                if (!expected.SetEquals(after))
                {
                    changedOthers = true;
                    throw new IOException($"Closing '{input.Path}' changed which other documents are open.");
                }
                if (!closed)
                    throw new IOException("It is unchanged, but SolidWorks keeps a removed component's part loaded until the " +
                        "assembly is next rebuilt. It can be closed after that rebuild (Ctrl+B in the assembly): File > Open of " +
                        "this file shows it, then close it. Closing the assembly releases it too.");
                report(new("componentInputClosed", input.Path, "Closed the unchanged, unreferenced input the edit had opened."));
            }
            // A lost SolidWorks and a cancellation are not a part left open: they end the cleanup.
            catch (Exception error) when (!changedOthers && !ComErrors.IsDisconnect(error) &&
                error is IOException or InvalidOperationException or COMException)
            {
                retained.Add(input.Path);
                var whose = sameWorker ? "SW-Agent opened it" : "SW-Agent may have opened it";
                report(new("componentInputRetained", input.Path,
                    $"{whose}, hidden and read-only, for the edit; it was left open. {error.Message}"));
            }
        }
        return [.. retained];
    }

    private static (Receipt Receipt, string Hash) Read(DataRoot data, AgentCleanupRequest request)
    {
        var path = Path.Combine(data.BackupsDir, request.PriorChangeId ?? throw new IOException("An assembly edit cleanup names its originating change."),
            AgentDocumentTools.AssemblyEditReceiptName);
        byte[] bytes = File.ReadAllBytes(path);
        var receipt = JsonSerializer.Deserialize<Receipt>(bytes, Wire)
            ?? throw new IOException("The assembly edit cleanup receipt could not be read.");
        if (request.ArtifactRefs.Length != 1)
            throw SafetyRules.Attach(new IOException("The cleanup scope does not match the recorded assembly edit."),
                SafetyRules.ScopeCleanupSingleArtifact);
        if (receipt.Instance != request.Instance || receipt.Artifact.ChangeId != request.PriorChangeId ||
            request.ArtifactRefs is not [var artifact] || artifact != receipt.Artifact.ArtifactRef)
            throw new IOException("The cleanup scope does not match the recorded assembly edit.");
        return (receipt, Convert.ToHexString(SHA256.HashData(bytes)));
    }

    private static AgentDocument Resolve(ISldWorks app, Receipt receipt, string? workerGeneration, AgentAssemblyLifetimeProof? lifetime)
    {
        var expected = receipt.Artifact.Document;
        bool sameEpoch = SameEpoch(receipt.WorkerGeneration, workerGeneration);
        if (!sameEpoch) RequireSavedLifetime(receipt, lifetime);
        var live = AgentDocuments.Resolve(app, sameEpoch ? expected.DocumentRef : expected.Path);
        if (live.Model is AssemblyDoc && live.State.Visible && !live.Model.IsOpenedReadOnly() &&
            (!sameEpoch || live.State.DocumentRef == expected.DocumentRef) &&
            PathIdentity.Comparer.Equals(live.State.Path, expected.Path) &&
            live.State.Configuration == expected.Configuration && live.State.Stamp >= expected.Stamp &&
            (expected.Path.Length == 0 || receipt.Disk == LivePartWritePreflight.ReadFile(live.State.Path)))
            return live;
        live.Dispose();
        throw new IOException("The original assembly document and configuration could not be verified.");
    }

    internal static void RequireOriginalEpoch(string? recorded, string? current)
    {
        if (!SameEpoch(recorded, current))
            throw new IOException("The original assembly lifetime cannot be verified across this worker change. All created objects were retained.");
    }

    private static bool SameEpoch(string? recorded, string? current) =>
        !string.IsNullOrEmpty(recorded) && StringComparer.Ordinal.Equals(recorded, current);

    private static void RequireSavedLifetime(Receipt receipt, AgentAssemblyLifetimeProof? lifetime)
    {
        var path = receipt.Artifact.Document.Path;
        if (lifetime is null || receipt.Disk is null || string.IsNullOrWhiteSpace(path) ||
            !SameEpoch(receipt.WorkerGeneration, lifetime.WorkerGeneration) ||
            !PathIdentity.Comparer.Equals(path, lifetime.AssemblyPath))
        {
            RequireOriginalEpoch(receipt.WorkerGeneration, current: null);
            return;
        }
        try
        {
            using var pin = AssemblyLockLifetime.Pin(path);
            var id = pin.Identity;
            if (new WriteFileIdentity(id.Volume, id.Low, id.High) == lifetime.LockIdentity && pin.IsCurrent()) return;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or ArgumentException)
        {
            throw new IOException("The original assembly lock lifetime is unavailable. All created objects were retained.", error);
        }
        throw new IOException("The original assembly lock lifetime ended. All created objects were retained.");
    }

    private sealed record Removals(AssemblyMate[] Mates, AssemblyOccurrence[] Components, string[] Retained);

    private static Removals PlanRemovals(ModelDoc2 model, AgentAssemblySnapshot baseline, Receipt receipt)
    {
        using var flag = JobCommandScope.Reads();
        using var reads = new AssemblyReads();
        var ext = reads.Keep(model.Extension);
        if (CleanupGraphBlocker(baseline) is { } reason)
            return RetainAll(receipt, reason);
        var mates = new List<AssemblyMate>();
        var components = new List<AssemblyOccurrence>();
        var retained = new List<string>();
        foreach (var prior in receipt.Created.Mates)
        {
            var match = FindMate(ext, reads, prior.Identity, baseline);
            if (match is not null && AgentAssemblySnapshot.SameMate(prior, match, extension: ext) &&
                AgentAssemblySnapshot.Resolve(ext, prior.Identity, reads) is Feature feature &&
                NativeDependents(feature, reads).Length == 0 && !EquationReferences(baseline, match.Name))
                mates.Add(match with { Identity = prior.Identity });
            else
                retained.Add(prior.Name + " (mate missing, changed or without verified endpoints)");
        }
        var removing = mates.Select(mate => mate.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var prior in receipt.Created.Components)
        {
            var match = FindComponent((AssemblyDoc)model, ext, reads, prior.Identity, baseline);
            if (match is not null && SameComponent(prior, match, receipt.Tolerance) &&
                AgentAssemblySnapshot.ResolveOccurrence((AssemblyDoc)model, ext, prior.Identity, reads) is Component2 native &&
                !EquationReferences(baseline, match.Name) &&
                Referrers(baseline, match.Name).All(mate => removing.Contains(mate.Name)) &&
                NativeDependents(OccurrenceFeature(model, native, reads), reads).All(feature => removing.Contains(feature.Name)) &&
                !baseline.Components.Any(item => item.Name.StartsWith(match.Name + "/", StringComparison.Ordinal)))
                components.Add(match with { Identity = prior.Identity });
            else
                retained.Add(prior.Name + " (occurrence missing, changed or still referenced)");
        }
        return new(mates.ToArray(), components.ToArray(), retained.ToArray());
    }

    internal static string? CleanupGraphBlocker(AgentAssemblySnapshot baseline)
    {
        if (baseline.Configurations is not [var configuration] || configuration != baseline.Configuration)
            return "dependencies in the full assembly configuration set are unverified";
        if (baseline.Features is not { } features || features.Any(feature =>
            !AgentAssemblySnapshot.IsSupportedOrdinaryFeature(feature) || feature.Type is "ProfileFeature" or "3DProfileFeature"))
            return "ordinary assembly features may use a created occurrence or mate";
        if (baseline.EquationSettings is null || baseline.EquationSettings.LinkToFile)
            return "equation dependencies could not be verified";
        if (baseline.HasLightweightOccurrences())
            return AgentAssemblyEditPreflight.ResolveLightweight;
        if (baseline.Components.Any(item => item.Virtual || item.Name.Contains('/') ||
            !Path.IsPathFullyQualified(item.Path) || !ClosedStepPlan.IsPartLeaf(Path.GetFileName(item.Path)) ||
            item.Suppression is not (2 or 3) || item.Transform is null))
            return "the assembly contains an unresolved, nested, or virtual occurrence";
        if (baseline.Mates.Any(mate => !AgentAssemblySnapshot.IsSupportedMate(mate)))
            return "a native mate definition or endpoint is unsupported";
        return null;
    }

    private static Removals RetainAll(Receipt receipt, string reason) => new([], [],
        receipt.Created.Mates.Select(mate => mate.Name).Concat(receipt.Created.Components.Select(item => item.Name))
            .Select(name => name + " (" + reason + ")").ToArray());

    internal static bool EquationReferences(AgentAssemblySnapshot baseline, string name)
    {
        string nativeName = "@" + name;
        // Qualified dimension names can use Part<1> for an occurrence named Part-1.
        int separator = name.LastIndexOf('-');
        string? instanceName = separator >= 0 && int.TryParse(name.AsSpan(separator + 1), out _)
            ? $"@{name[..separator]}<{name[(separator + 1)..]}>"
            : null;
        return baseline.Equations.Any(equation =>
            ContainsReference(equation.Text, nativeName) ||
            instanceName is not null && ContainsReference(equation.Text, instanceName));

        static bool ContainsReference(ReadOnlySpan<char> equation, string reference)
        {
            int start;
            while ((start = equation.IndexOf(reference, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                equation = equation[(start + reference.Length)..];
                if (equation.IsEmpty || equation[0] is '@' or '"' or '.' or '/')
                    return true;
            }
            return false;
        }
    }

    private static Feature OccurrenceFeature(ModelDoc2 model, Component2 component, AssemblyReads reads) =>
        reads.Keep(((AssemblyDoc)model).FeatureByName(component.Name2) as Feature) ??
        throw new IOException($"The occurrence feature for '{component.Name2}' is unreadable.");

    private static Feature[] NativeDependents(Feature feature, AssemblyReads reads)
    {
        var raw = AgentAssemblySnapshot.ReadNativeArray(feature.GetChildren(), $"dependents of '{feature.Name}'");
        reads.KeepAll(raw);
        if (raw.Length != feature.IGetChildCount() || raw.Any(item => item is not Feature))
            throw new IOException($"The native dependency graph for '{feature.Name}' is incomplete.");
        return raw.Cast<Feature>().ToArray();
    }

    private static bool HasNativeMates(Component2 component, AssemblyReads reads)
    {
        var raw = AgentAssemblySnapshot.ReadNativeArray(component.GetMates(), $"native mates of '{component.Name2}'");
        reads.KeepAll(raw);
        return raw.Length != 0;
    }

    private static IEnumerable<AssemblyMate> Referrers(AgentAssemblySnapshot baseline, string name) =>
        baseline.Mates.Where(mate => mate.Endpoints.Any(endpoint => endpoint.Component == name));

    private static AssemblyMate? FindMate(ModelDocExtension extension, AssemblyReads reads, string identity, AgentAssemblySnapshot state) =>
        AgentAssemblySnapshot.Resolve(extension, identity, reads) is Feature feature
            ? state.Mates.SingleOrDefault(item => item.Name == feature.Name) : null;

    private static AssemblyOccurrence? FindComponent(AssemblyDoc assembly, ModelDocExtension extension, AssemblyReads reads,
        string identity, AgentAssemblySnapshot state) =>
        AgentAssemblySnapshot.ResolveOccurrence(assembly, extension, identity, reads) is Component2 component
            ? state.Components.SingleOrDefault(item => item.Name == component.Name2 &&
                AgentAssemblySnapshot.SameIdentity(extension, identity, item.Identity)) : null;

    private static bool SameComponent(AssemblyOccurrence left, AssemblyOccurrence right, double tolerance) =>
        AgentAssemblySnapshot.SameOccurrence(left, right) && AgentAssemblySnapshot.SameTransform(left.Transform, right.Transform, tolerance);
}
