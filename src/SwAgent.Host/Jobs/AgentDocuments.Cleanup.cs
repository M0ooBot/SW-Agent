using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal static partial class AgentDocuments
{
    internal static AgentCleanupPlan InspectCleanup(ISldWorks app, AgentCleanupRequest request, StageTiming? timing,
        CancellationToken cancel) =>
        InspectCleanup(app, request, timing, comparePartGeometry: false, cancel);

    private static AgentCleanupPlan InspectCleanup(ISldWorks app, AgentCleanupRequest request, StageTiming? timing,
        bool comparePartGeometry, CancellationToken cancel)
    {
        using var elapsed = timing?.Measure("inspectCleanup");
        var inventory = timing.Time("initialInventory", () => Inventory(app));
        var candidates = request.ArtifactRefs.Select(reference =>
            (Reference: reference, Witness: _registry?.Artifacts.GetValueOrDefault(reference)))
            .OrderByDescending(item => item.Witness?.Artifact.Document.Type).ToArray();
        var approved = new List<AgentDocumentArtifact>();
        var retained = new List<AgentCleanupRetention>();
        using var identities = new UiDocumentScope();
        foreach (var (reference, witness) in candidates)
        {
            var artifactTiming = timing?.At(reference);
            using var inspected = artifactTiming?.Measure("inspectArtifact");
            cancel.ThrowIfCancellationRequested();
            try
            {
                var artifact = RequireOwnedArtifact(request, witness?.Artifact, inventory, reference);
                using var live = Resolve(app, artifact.Document.DocumentRef);
                witness!.RequireUnchanged(live.Model, cancel, artifactTiming, comparePartGeometry);
                artifactTiming.Time("inspectIncomingReferences", () =>
                    RequireNoIncomingReferences(app, live.Model, identities, approved.Select(item => item.Document.DocumentRef), cancel));
                if (live.State != artifact.Document || Observe(app, live.Model) != artifact.Document)
                    throw new IOException($"Artifact '{reference}' changed during cleanup inspection and was retained.");
                approved.Add(artifact);
            }
            catch (IOException error) when (candidates.Length > 1)
            {
                retained.Add(new(reference, witness?.Artifact.Document.Title, error.Message));
            }
        }
        if (approved.Count == 0)
            throw new IOException(string.Join(" ", retained.Select(item => $"'{item.Title ?? item.ArtifactRef}': {item.Reason}")));
        if (!inventory.ToHashSet().SetEquals(timing.Time("finalInventory", () => Inventory(app))))
            throw new IOException("The open document inventory changed during cleanup inspection. The artifacts were retained.");
        return new(request, approved[0], approved.Count > 1 ? approved.Skip(1).ToArray() : null,
            retained.Count == 0 ? null : [.. retained],
            CaptureMilliseconds: candidates.Sum(item => item.Witness is { } witness &&
                witness.Artifact.ChangeId == request.PriorChangeId ? witness.CaptureMilliseconds : 0));
    }

    internal static AgentDocumentArtifact RequireOwnedArtifact(AgentCleanupRequest request, AgentDocumentArtifact? artifact,
        AgentDocumentState[] inventory, string? reference = null)
    {
        var artifactRef = reference ?? request.ArtifactRefs.Single();
        if (artifact is null || artifact.ArtifactRef != artifactRef || artifact.ChangeId != request.PriorChangeId)
            throw new IOException($"Artifact '{artifactRef}' has stale or ambiguous ownership evidence and was retained.");
        if (!inventory.Contains(artifact.Document))
            throw new IOException($"Artifact '{artifactRef}' was retained because its live state changed after the originating change.");
        if (artifact.Document is not { Visible: true, Path.Length: 0,
            Type: (int)swDocumentTypes_e.swDocPART or (int)swDocumentTypes_e.swDocASSEMBLY })
            throw new IOException("Cleanup can close only an unchanged, visible owned untitled part or assembly. The artifact was retained.");
        RequireUniqueCloseAlias(inventory, artifact.Document);
        return artifact;
    }

    internal static void RequireUniqueCloseAlias(AgentDocumentState[] inventory, AgentDocumentState document)
    {
        var alias = Path.GetFileNameWithoutExtension(document.Title);
        if (string.IsNullOrWhiteSpace(alias) || !inventory.Contains(document) || inventory.Any(item =>
            item.DocumentRef != document.DocumentRef &&
            (StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileNameWithoutExtension(item.Title), alias) ||
             StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileNameWithoutExtension(item.Path), alias))))
            throw new IOException("The owned document has an ambiguous close title. The artifact was retained.");
    }

    internal static void CloseUnchangedArtifact(Action inspectReferences, Action requireUnchanged,
        Action requireNoMutationNotices, Action close, StageTiming? timing = null)
    {
        inspectReferences();
        requireUnchanged();
        using var closing = timing?.Measure("closeAfterFinalChecks");
        // The timing journal may synchronously publish the stage start, so run the final
        // interruption/mutation gate after that write and immediately before the native call.
        requireNoMutationNotices();
        close();
    }

    // The caller supplies the state tied to its full comparison in this act and a fresh observation of that model.
    internal static void RequireUnchangedSinceComparison(AgentDocumentState compared, AgentDocumentState observed,
        Action requireNoMutation)
    {
        if (observed != compared)
            throw new IOException($"'{compared.Title}' changed during cleanup verification and was retained.");
        requireNoMutation();
    }

    internal static void RequireNoIncomingReferences(ISldWorks app, ModelDoc2 model, UiDocumentScope identities,
        IEnumerable<string> exclude, CancellationToken cancel)
    {
        var target = identities.Identify(model);
        var ignored = exclude.ToHashSet(StringComparer.Ordinal);
        var docs = FindOpen(app);
        try
        {
            foreach (var doc in docs)
            {
                cancel.ThrowIfCancellationRequested();
                if (identities.Identify(doc.Model).Identity == target.Identity || ignored.Contains(doc.State.DocumentRef))
                    continue;
                if (AgentAssemblyReferences.CloseBlocker(doc.Model, target, identities, cancel) is { } why)
                    throw new IOException($"'{target.Title}' was retained because '{doc.State.Title}' could depend on it: {why}.");
            }
        }
        finally
        {
            foreach (var doc in docs)
                ComObjects.Release(doc.Model);
        }
    }

    internal static JsonObject Cleanup(ISldWorks app, AgentCleanupActRequest request, string backupRoot,
        Func<bool> isHolding, Action<ChangeBoundary> boundary, HiddenDoc<ModelDoc2> hidden, CancellationToken cancel,
        Action<JobFinding>? report = null, StageTiming? timing = null, CleanupTimingJournal? ownershipJournal = null)
    {
        using var elapsed = timing?.Measure("cleanup");
        RequireHold();
        ownershipJournal?.RefreshOwnershipInventory(OwnershipInventory(app));
        var current = InspectCleanup(app, request.Plan.Request, timing?.At("recheck"), comparePartGeometry: true, cancel);
        if (!current.OrderedArtifacts().SequenceEqual(request.Plan.OrderedArtifacts()) ||
            !(current.RetainedArtifacts ?? []).SequenceEqual(request.Plan.RetainedArtifacts ?? []))
            throw new IOException("Cleanup ownership changed after approval. The artifacts were retained.");

        var scope = current.OrderedArtifacts().ToArray();
        var checkpoints = new List<AgentDocumentCheckpoint>();
        foreach (var artifact in scope)
        {
            var artifactTiming = timing?.At(artifact.ArtifactRef).At("backup");
            using var backedUp = artifactTiming?.Measure("backupArtifact");
            RequireHold();
            var witness = _registry!.Artifacts[artifact.ArtifactRef];
            var checkpoint = artifact.Document.Type == (int)swDocumentTypes_e.swDocASSEMBLY
                ? CaptureAssemblyCleanupCheckpoint(app, artifact.Document, backupRoot, hidden, isHolding, witness, cancel, artifactTiming)
                : CaptureCheckpoint(app, artifact.Document, backupRoot, hidden, isHolding, witness.WithCheckpointCopy, cancel,
                    ownedArtifact: true, timing: artifactTiming);
            checkpoints.Add(checkpoint);
        }

        AtomicFile.Write(Path.Combine(backupRoot, "cleanup.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            request.ChangeId,
            request.Plan,
            checkpoint = checkpoints[0],
            checkpoints,
        }, JsonSerializerOptions.Web), flushToDisk: true);

        var expectedInventory = Inventory(app).ToHashSet();
        var retainedInputs = new List<string>();
        using var ui = new UiDocumentScope();
        using (timing?.Measure("actingBoundary"))
        {
            RequireHold();
            boundary(ChangeBoundary.Acting);
        }
        for (var index = 0; index < scope.Length; index++)
        {
            var artifact = scope[index];
            var artifactTiming = timing?.At(artifact.ArtifactRef).At("beforeClose");
            using var checkedClose = artifactTiming?.Measure("closeArtifact");
            RequireHold();
            var document = artifact.Document;
            var checkpoint = checkpoints[index];
            var copyFolder = Path.GetDirectoryName(checkpoint.CopyPath)!;
            using var checkpointDirectory = OutputDirectory.Pin(copyFolder, FileObjectIdentity.ReadDirectory(copyFolder));
            using var checkpointCopy = checkpointDirectory.OpenForBackup(Path.GetFileName(checkpoint.CopyPath));
            var isAssembly = document.Type == (int)swDocumentTypes_e.swDocASSEMBLY;
            if (isAssembly)
                ValidateAssemblyCleanupCheckpoint(app, checkpoint, cancel, artifactTiming);
            else
            {
                using var validation = artifactTiming?.Measure("validateCheckpointBytes");
                if (checkpoint.Document != document || checkpoint.SourceDisk is not null ||
                    checkpointCopy.State.Sha256 != checkpoint.Sha256)
                    throw new IOException("The checkpoint no longer matches the approved live identity, state or verified copy.");
            }

            if (!expectedInventory.SetEquals(Inventory(app)))
                throw new IOException("The open inventory changed during cleanup. Remaining artifacts were kept.");
            RequireUniqueCloseAlias([.. expectedInventory], document);
            var witness = _registry!.Artifacts[artifact.ArtifactRef];
            var workerInputs = witness.WorkerAssemblyInputs;
            using (var live = Resolve(app, document.DocumentRef))
            {
                if (!isAssembly && live.State != document)
                    throw new IOException("The checkpoint no longer matches the approved live identity, state or verified copy.");
                witness.RequireUnchanged(live.Model, cancel, artifactTiming?.At("beforeReferenceInspection"),
                    checkpointContentSha256: isAssembly ? null : checkpoint.LiveContentSha256);
                if (!isAssembly)
                    RequireUnchangedSinceComparison(document, Observe(app, live.Model), witness.RequireNoMutationBeforeClose);
                CloseUnchangedArtifact(
                    inspectReferences: () =>
                    {
                        artifactTiming.Time("inspectIncomingReferences", () =>
                            RequireNoIncomingReferences(app, live.Model, ui, [], cancel));
                        checkpointDirectory.RequireCurrent();
                        if (checkpointCopy.State.Sha256 != checkpoint.Sha256 ||
                            checkpointCopy.ReadCurrentState() != checkpointCopy.State)
                            throw new IOException("The required native checkpoint no longer matches its verified bytes. The artifact was retained.");
                    },
                    requireUnchanged: () =>
                    {
                        if (isAssembly)
                            witness.RequireUnchanged(live.Model, cancel, artifactTiming?.At("afterReferenceInspection"));
                        RequireUnchangedSinceComparison(document, Observe(app, live.Model), witness.RequireNoMutationBeforeClose);
                        RequireHold();
                    },
                    requireNoMutationNotices: () =>
                    {
                        ownershipJournal?.RecordOwnershipMutation(document.DocumentRef);
                        RequireHold();
                        witness.RequireNoMutationBeforeClose();
                    },
                    close: () => app.CloseDoc(document.Title), timing: artifactTiming);
            }
            using (artifactTiming?.Measure("verifyClosed"))
            {
                var observed = Inventory(app);
                expectedInventory.Remove(document);
                // SolidWorks may unload a read-only dependency when its last assembly closes.
                expectedInventory.ExceptWith(workerInputs.Where(input =>
                    observed.All(item => item.DocumentRef != input.DocumentRef)));
                if (!expectedInventory.SetEquals(observed))
                    throw new IOException($"SolidWorks could not prove it closed exactly '{document.Title}'. Remaining artifacts were kept.");
            }
            report?.Invoke(new("artifactClosed", artifact.ArtifactRef, document.Title));
            foreach (var input in workerInputs)
            {
                if (expectedInventory.Contains(input))
                    CloseReleasedInput(input, artifactTiming?.At(input.DocumentRef));
                else if (expectedInventory.Any(item => item.DocumentRef == input.DocumentRef))
                {
                    retainedInputs.Add(input.Path);
                    report?.Invoke(new("componentInputRetained", input.Path, "The worker-opened input is visible or its state changed."));
                }
            }
        }
        timing.Time("verifyingBoundary", () => boundary(ChangeBoundary.Verifying));

        var closed = scope.Select(artifact => new { artifact.ArtifactRef, document = artifact.Document, disposition = "closed" });
        return JsonSerializer.SerializeToNode(new
        {
            outcome = "success",
            stage = "verified",
            actDispatched = true,
            request.ChangeId,
            request.PlanHash,
            current.Route,
            current.RecoveryGuarantee,
            checkpointId = checkpoints[0].CheckpointId,
            checkpoint = checkpoints[0],
            checkpoints,
            artifacts = closed,
            current.RetainedArtifacts,
            retainedComponentInputs = retainedInputs,
        }, JsonSerializerOptions.Web)!.AsObject();

        void CloseReleasedInput(AgentDocumentState expected, StageTiming? inputTiming)
        {
            try
            {
                RequireHold();
                using var input = Resolve(app, expected.DocumentRef);
                if (input.State != expected || !input.Model.IsOpenedReadOnly())
                    throw new IOException("The original hidden read-only input state changed.");
                RequireNoIncomingReferences(app, input.Model, ui, [], cancel);
                using (inputTiming?.Measure("closeAfterFinalChecks"))
                {
                    RequireHold();
                    var inventory = Inventory(app);
                    RequireUniqueCloseAlias(inventory, expected);
                    if (!expectedInventory.SetEquals(inventory) || Observe(app, input.Model) != expected ||
                        !input.Model.IsOpenedReadOnly())
                        throw new IOException("The original hidden read-only input state changed.");
                    RequireHold();
                    app.CloseDoc(expected.Title);
                }
                using (inputTiming?.Measure("verifyClosed"))
                {
                    var after = Inventory(app);
                    if (expectedInventory.SetEquals(after))
                        throw new IOException("SolidWorks still holds this worker-opened input.");
                    expectedInventory.Remove(expected);
                    if (!expectedInventory.SetEquals(after))
                        throw new IOException("The open inventory changed beyond the worker-opened input.");
                }
                report?.Invoke(new("componentInputClosed", expected.Path, "Released the unchanged, unreferenced read-only input."));
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                if (!expectedInventory.SetEquals(Inventory(app)))
                    throw;
                retainedInputs.Add(expected.Path);
                report?.Invoke(new("componentInputRetained", expected.Path, error.Message));
            }
        }

        void RequireHold()
        {
            cancel.ThrowIfCancellationRequested();
            if (!isHolding())
                throw new IOException("SolidWorks input was released. Remaining artifacts were kept.");
        }
    }
}
