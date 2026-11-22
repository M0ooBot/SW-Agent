using System.Security.Cryptography;
using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Rebinds the one durably witnessed stale mate produced by a read-only child release.</summary>
internal sealed class LoadedChildReleaseRecovery(OutputDirectory group, LoadedChildReleaseCheckpoint proof,
    IReadOnlyList<OutputDirectory.OutputFile> pinned) : IDisposable
{
    internal const string IntentLeaf = "loaded-child-intent.json";
    internal LoadedChildReleaseCheckpoint Proof => proof;

    internal static void Seal(LivePartWriteRequest request, OutputDirectory directory, string manifestDigest,
        ModelDoc2 parent, ModelDoc2 child, LivePartState saved, CancellationToken cancel)
    {
        var plan = request.Plan;
        var guard = plan.LoadedParent!;
        if (plan.Scope.PriorChangeId is null || !plan.Dirty || plan.RestoreDirty || plan.RestoreMetres is not { } cleanDepth)
            throw new IOException("Only an exact dirty-child withdrawal has a recoverable read-only release.");
        using var current = LivePartState.Capture(child, LivePartLoadedParent.Dimension, cancel, compareStrict: true);
        var parentState = LoadedAssemblyRestoreEvidence.ReadParent(parent, guard.Path, cancel);
        if (!child.IsOpenedReadOnly() || current.Dirty || !saved.SameModel(current, (PartDoc)child) ||
            !LivePartDimension.SameValue(cleanDepth, current.Metres) || !parentState.Dirty ||
            parentState.Disk != guard.Disk || parentState.Stamp != guard.Stamp || parentState.ContentSha256 != guard.ContentSha256 ||
            SplitMate(parent, plan.Scope.Edit.Target, cleanDepth, guard, plan.LiveMetres) != guard.MateSha256)
            throw new IOException("The native read-only release did not reproduce the recoverable split mate.");
        using var intent = directory.OpenForBackup(IntentLeaf);
        var record = new LoadedChildReleaseCheckpoint(request.ChangeId, request.PlanHash, manifestDigest, intent.State.Sha256,
            plan.Scope.Instance, plan.Scope.Edit.Target, plan.Disk, guard,
            cleanDepth, plan.LiveMetres, child.GetUpdateStamp(), current.NativeContentSha256(), View(parent));
        var bytes = record.ToBytes();
        _ = LoadedChildReleaseCheckpoint.Parse(bytes, request);
        AtomicFile.Write(Path.Combine(directory.Path, LoadedChildReleaseCheckpoint.Leaf), bytes, flushToDisk: true);
    }

    internal static LoadedChildReleaseRecovery Open(DataRoot data, LivePartWriteScope scope)
    {
        var id = scope.PriorChangeId ?? throw new IOException("An exact interrupted change is required.");
        using var ledger = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(data.ChangesDir, id + ".json")));
        if (ledger.RootElement.GetProperty("outcome").GetString() != "partial")
            throw new IOException("The retained loaded child release is not an interrupted change.");
        var approved = LivePartWriteRequest.Parse(ledger.RootElement.GetProperty("approval"));
        if (approved.ChangeId != id || approved.PlanHash != scope.PriorPlanHash || approved.Plan.Scope.Instance != scope.Instance ||
            approved.Plan.Scope.Edit != scope.Edit || !PathIdentity.Comparer.Equals(approved.Plan.LoadedParent?.Path, scope.PriorLoadedParent))
            throw new IOException("The stopped operation is not the exact selected loaded child release.");
        var group = ClosedFileSetRecovery.OpenGroup(data, id);
        var protectedFiles = new List<OutputDirectory.OutputFile>(10);
        try
        {
            var bytes = Sealed(LoadedChildReleaseCheckpoint.Leaf, scope.LoadedReleaseHash!, 16_384);
            var evidence = LoadedChildReleaseCheckpoint.Parse(bytes, approved);
            if (evidence.ManifestSha256 != scope.PriorManifestHash)
                throw new IOException("The released checkpoint no longer binds the exact retained live part archive.");
            _ = Sealed(LivePartBackup.ManifestLeaf, evidence.ManifestSha256, 32_768);
            using var intent = JsonDocument.Parse(Sealed(IntentLeaf, evidence.IntentSha256, 32_768));
            if (intent.RootElement.GetProperty("ChangeId").GetString() != id ||
                intent.RootElement.GetProperty("PlanHash").GetString() != approved.PlanHash)
                throw new IOException("The durable native intent does not identify this exact release.");
            var fileIdentities = new HashSet<WriteFileIdentity>
            {
                evidence.TargetDisk.Identity, evidence.Parent.Disk.Identity, evidence.Parent.SiblingDisk.Identity,
            };
            if (fileIdentities.Count != 3)
                throw new IOException("The original released closure does not have three distinct files.");
            RequirePair("Target", evidence.Target, LivePartBackup.DiskLeaf, LivePartBackup.LiveLeaf, evidence.TargetDisk);
            RequirePair("Parent", evidence.Parent.Path, "parent-saved" + Path.GetExtension(evidence.Parent.Path),
                "parent-live" + Path.GetExtension(evidence.Parent.Path), evidence.Parent.Disk);
            RequirePair("Sibling", evidence.Parent.SiblingPath, "sibling-saved" + Path.GetExtension(evidence.Parent.SiblingPath),
                "sibling-live" + Path.GetExtension(evidence.Parent.SiblingPath), evidence.Parent.SiblingDisk);
            var privateProof = intent.RootElement.GetProperty("CurrentPrivateClosure");
            var proofPath = privateProof.GetProperty("Path").GetString()!;
            var proofLeaf = Path.GetFileName(proofPath);
            if (!proofLeaf.StartsWith("private-proof-", StringComparison.Ordinal) ||
                !PathIdentity.Comparer.Equals(Path.Combine(group.Path, proofLeaf), proofPath))
                throw new IOException("The original dirty parent closure proof is outside the exact backup group.");
            _ = Sealed(proofLeaf, privateProof.GetProperty("File").GetProperty("Sha256").GetString()!, 65_536);
            return new(group, evidence, protectedFiles);

            void RequirePair(string role, string path, string savedLeaf, string liveLeaf, WriteFileState source)
            {
                var entry = intent.RootElement.GetProperty(role);
                if (!PathIdentity.Comparer.Equals(entry.GetProperty("Path").GetString(), path))
                    throw new IOException("The native intent changed an original path.");
                var saved = PinNative(entry, savedLeaf, "Saved");
                var live = PinNative(entry, liveLeaf, "Live");
                if (!fileIdentities.Add(saved.Identity) || !fileIdentities.Add(live.Identity) ||
                    saved.Length != source.Length || saved.Sha256 != source.Sha256)
                    throw new IOException("The retained live and original saved native copies do not have independent identities.");
            }
        }
        catch
        {
            foreach (var handle in protectedFiles)
                handle.Dispose();
            group.Dispose();
            throw;
        }

        byte[] Sealed(string leaf, string hash, int max)
        {
            var handle = group.OpenForBackup(leaf);
            protectedFiles.Add(handle);
            if (handle.State.Length <= 0 || handle.State.Length > max || handle.State.Sha256 != hash)
                throw new IOException("A required retained release record changed.");
            var bytes = File.ReadAllBytes(Path.Combine(group.Path, leaf));
            if (Convert.ToHexString(SHA256.HashData(bytes)) != hash)
                throw new IOException("A retained release record differs from its recorded hash.");
            return bytes;
        }

        WriteFileState PinNative(JsonElement entry, string leaf, string role)
        {
            if (!PathIdentity.Comparer.Equals(entry.GetProperty(role + "Copy").GetString(), Path.Combine(group.Path, leaf)))
                throw new IOException("A retained native copy is outside the exact stopped backup group.");
            var handle = group.OpenForBackup(leaf);
            protectedFiles.Add(handle);
            var state = new WriteFileState(StepOutputInventory.Wire(handle.State.Identity), handle.State.Length, handle.State.Sha256);
            if (state != entry.GetProperty(role + "File").Deserialize<WriteFileState>())
                throw new IOException("A counted native copy differs from the exact release intent.");
            return state;
        }
    }

    internal void RequireSealedArchives()
    {
        group.RequireCurrent();
        foreach (var handle in pinned)
            if (handle.ReadCurrentState() != handle.State)
                throw new IOException("A pinned native archive or release record changed.");
    }

    internal void RequireOriginal(ModelDoc2 parent, ModelDoc2 child, LivePartState current, CancellationToken cancel)
    {
        RequireSealedArchives();
        var observed = LoadedAssemblyRestoreEvidence.ReadParent(parent, proof.Parent.Path, cancel);
        if (!child.IsOpenedReadOnly() || current.Dirty || child.GetUpdateStamp() != proof.ReleasedStamp ||
            current.NativeContentSha256() != proof.ReleasedContentSha256 ||
            observed.Disk != proof.Parent.Disk || !observed.Dirty || observed.Stamp != proof.Parent.Stamp ||
            observed.ContentSha256 != proof.Parent.ContentSha256 || View(parent) != proof.ParentView ||
            SplitMate(parent, proof.Target, proof.ReleasedMetres, proof.Parent, proof.PreviousMetres) != proof.Parent.MateSha256)
            throw new IOException("The exact released child or original split mate changed after the interruption. Keep the current windows.");
    }

    internal static string SplitMate(ModelDoc2 parent, string target, double current, LivePartLoadedParent guard, double previous)
    {
        var mate = LoadedAssemblyMateEvidence.Read(parent, target, current, guard.SiblingPath, guard.SiblingMetres, previous);
        if (!PathIdentity.Comparer.Equals(mate.FixedPath, target))
            throw new IOException("The stale fixed face is outside the selected loaded child.");
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(mate)));
    }

    private static long View(ModelDoc2 parent)
    {
        var view = parent.IActiveView;
        try { return view?.GetViewHWndx64() ?? 0; }
        finally { ComObjects.Release(view); }
    }

    public void Dispose()
    {
        foreach (var handle in pinned)
            handle.Dispose();
        group.Dispose();
    }
}
