using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Host.Documents;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal static partial class AgentDocuments
{
    internal static AgentCleanupPlan InspectCleanup(ISldWorks app, AgentCleanupRequest request, CancellationToken cancel)
    {
        var inventory = Inventory(app);
        var artifactRef = request.ArtifactRefs.Single();
        var witness = _registry?.Artifacts.GetValueOrDefault(artifactRef);
        var artifact = RequireOwnedArtifact(request, witness?.Artifact, inventory);
        using var live = Resolve(app, artifact.Document.DocumentRef);
        witness!.RequireUnchanged(live.Model, cancel);
        if (live.State != artifact.Document || Observe(app, live.Model) != artifact.Document)
            throw new IOException($"Artifact '{artifactRef}' changed during cleanup inspection and was retained.");
        return new(request, artifact);
    }

    internal static AgentDocumentArtifact RequireOwnedArtifact(AgentCleanupRequest request, AgentDocumentArtifact? artifact,
        AgentDocumentState[] inventory)
    {
        var artifactRef = request.ArtifactRefs.Single();
        if (artifact is null || artifact.ArtifactRef != artifactRef || artifact.ChangeId != request.PriorChangeId)
            throw new IOException($"Artifact '{artifactRef}' has stale or ambiguous ownership evidence and was retained.");
        if (!inventory.Contains(artifact.Document))
            throw new IOException($"Artifact '{artifactRef}' was retained because its live state changed after the originating change.");
        CheckCloseScope(inventory, artifact.Document);
        return artifact;
    }

    private static void CheckCloseScope(AgentDocumentState[] inventory, AgentDocumentState document)
    {
        if (document is not { Visible: true, Path.Length: 0, Type: (int)swDocumentTypes_e.swDocPART })
            throw new IOException("Cleanup can close only an unchanged, visible owned untitled part. The artifact was retained.");
        if (inventory.Any(item => item.Type != (int)swDocumentTypes_e.swDocPART))
            throw new IOException("Open assembly or drawing dependencies cannot be excluded. The artifact was retained.");
        RequireUniqueCloseAlias(inventory, document);
    }

    internal static void RequireUniqueCloseAlias(AgentDocumentState[] inventory, AgentDocumentState document)
    {
        var alias = Path.GetFileNameWithoutExtension(document.Title);
        if (string.IsNullOrWhiteSpace(alias) || !inventory.Contains(document) || inventory.Any(item =>
            item.DocumentRef != document.DocumentRef &&
            (StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileNameWithoutExtension(item.Title), alias) ||
             StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileNameWithoutExtension(item.Path), alias))))
            throw new IOException("The owned part has an ambiguous close title. The artifact was retained.");
    }

    internal static JsonObject Cleanup(ISldWorks app, AgentCleanupActRequest request, string backupRoot,
        Func<bool> isHolding, Action<ChangeBoundary> boundary, HiddenDoc<ModelDoc2> hidden, CancellationToken cancel)
    {
        RequireHold();
        var current = InspectCleanup(app, request.Plan.Request, cancel);
        if (current.Artifact != request.Plan.Artifact)
            throw new IOException("Cleanup ownership changed after approval. The artifact was retained.");
        var expected = current.Artifact.Document;
        var witness = _registry!.Artifacts[current.Artifact.ArtifactRef];
        var checkpoint = CaptureCheckpoint(app, expected, backupRoot, hidden, isHolding, witness.WithCheckpointCopy, cancel);
        var retained = Inventory(app).Where(document => document.DocumentRef != expected.DocumentRef).ToHashSet();
        AtomicFile.Write(Path.Combine(backupRoot, "cleanup.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            request.ChangeId,
            request.Plan,
            checkpoint,
        }, JsonSerializerOptions.Web), flushToDisk: true);
        var copyFolder = Path.GetDirectoryName(checkpoint.CopyPath)!;
        using var checkpointDirectory = OutputDirectory.Pin(copyFolder, FileObjectIdentity.ReadDirectory(copyFolder));
        using var checkpointCopy = checkpointDirectory.OpenForBackup(Path.GetFileName(checkpoint.CopyPath));
        RequirePinnedCheckpoint();
        ValidateCheckpoint(app, checkpoint, cancel);
        RequireHold();
        boundary(ChangeBoundary.Acting);
        _ = InspectCleanup(app, request.Plan.Request, cancel);
        RequirePinnedCheckpoint();
        RequireHold();
        app.CloseDoc(expected.Title);
        boundary(ChangeBoundary.Verifying);
        if (!retained.SetEquals(Inventory(app)))
            throw new IOException("SolidWorks could not prove it closed exactly the approved part.");
        return JsonSerializer.SerializeToNode(new
        {
            outcome = "success",
            stage = "verified",
            actDispatched = true,
            request.ChangeId,
            request.PlanHash,
            current.Route,
            current.RecoveryGuarantee,
            checkpointId = checkpoint.CheckpointId,
            checkpoint,
            artifacts = new[] { new { current.Artifact.ArtifactRef, document = expected, disposition = "closed" } },
        }, JsonSerializerOptions.Web)!.AsObject();

        void RequirePinnedCheckpoint()
        {
            checkpointDirectory.RequireCurrent();
            if (checkpointCopy.State.Sha256 != checkpoint.Sha256 || checkpointCopy.ReadCurrentState() != checkpointCopy.State)
                throw new IOException("The required native checkpoint no longer matches its verified bytes. The artifact was retained.");
        }

        void RequireHold()
        {
            cancel.ThrowIfCancellationRequested();
            if (!isHolding())
                throw new IOException("SolidWorks input was released before cleanup. The artifact was retained.");
        }
    }
}
