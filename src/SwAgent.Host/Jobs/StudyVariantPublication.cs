using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Win32.Files;
using static SwAgent.Host.Jobs.PlanarStudyStep;
using static SwAgent.Study.StudyVariantPublicationProof;

namespace SwAgent.Host.Jobs;

/// <summary>Prepares, atomically publishes, and independently reconciles both geometry artifacts.</summary>
internal static class StudyVariantPublication
{
    internal static void RequireFresh(StudyVariantRequest request, DataRoot data, OutputDirectory run)
    {
        if (Path.Exists(Path.Combine(run.Path, FinalName(request))) ||
            Path.Exists(Path.Combine(JournalPath(data, request), PendingName)) ||
            Path.Exists(Path.Combine(JournalPath(data, request), CommitName)))
            throw new IOException("A publication already occupies this immutable study outcome. Reconcile the original admitted job.");
    }

    internal static Authority Prepare(StudyVariantRequest request, DataRoot data, StudyVariantCapture capture, OutputDirectory stage,
        StudyVariantGeometry.NativeBox native, string variantHash, string revision, Timings timings)
    {
        var stepPath = Path.Combine(stage.Path, StepName);
        stage.RequireCurrent();
        // Flush the CAD writer's completed file before recording immutable publication authority.
        using (var stream = new FileStream(stepPath, FileMode.Open, FileAccess.Write, FileShare.None))
            stream.Flush(flushToDisk: true);
        using var step = stage.OpenForBackup(StepName, MaximumBytes);
        var parsed = PlanarStudyStep.Read(File.ReadAllText(stepPath));
        var regions = StudyVariantGeometry.Verify(parsed, native, request.Input);
        var transform = new StudyAircraftTransform([1, 0, 0, 0, 1, 0, 0, 0, 1],
            request.Input.Datum.OriginMm.Select(coordinate => -coordinate).ToArray());

        var companion = new StudyGeometryManifest(1, request.ServiceJobId, request.ChangeId, request.ClientId,
            request.StudyId, request.InitiatingSessionId, request.Input.CaptureJobId, request.CaptureChangeId,
            request.Input.CaptureSha256.ToUpperInvariant(), request.CaptureManifestIdentity, request.RunFolderIdentity,
            request.Instance, revision, Path.GetFileName(capture.Part), StudyVariantAct.Dimension, capture.DepthMetres,
            request.Input.DimensionMetres, capture.NativeSha256, variantHash, step.State.Sha256, "mm",
            request.Input.Datum, "+Z forward, +Y up, -X starboard", transform, regions);
        var companionBytes = companion.ToJson();
        Require(companionBytes.Length is > 0 and <= MaximumManifestBytes, "The geometry companion exceeds its size limit.");
        WriteNew(Path.Combine(stage.Path, ManifestName), companionBytes);
        using var manifest = stage.OpenForBackup(ManifestName, MaximumManifestBytes);
        RequirePair(stage, step, manifest);
        var authority = new Authority(request.ComputeHash(), stage.Identity, step.State, manifest.State, timings);
        using var journal = OpenAuthorityFolder(data, request, create: true);
        WriteNew(Path.Combine(journal.Path, PendingName), JsonSerializer.SerializeToUtf8Bytes(authority));
        return authority;
    }

    internal static JsonObject Commit(StudyVariantRequest request, DataRoot data, OutputDirectory run,
        Authority authority, Action requireCurrent)
    {
        using var journal = OpenAuthorityFolder(data, request, create: false);
        return SwAgent.Study.StudyVariantPublicationProof.Commit(request, run, journal, authority, requireCurrent);
    }

    internal static JsonObject Recover(StudyVariantRequest request, DataRoot data, CancellationToken cancel) =>
        SwAgent.Study.StudyVariantPublicationProof.Recover(request, data, cancel) ??
        throw new IOException("The staged STEP and geometry pair was never published.");

    private static string JournalPath(DataRoot data, StudyVariantRequest request) =>
        Path.Combine(data.StudyBackupsDir, request.ChangeId);

    private static OutputDirectory OpenAuthorityFolder(DataRoot data, StudyVariantRequest request, bool create)
    {
        if (create)
            Directory.CreateDirectory(data.StudyBackupsDir);
        using var backups = OutputDirectory.Pin(data.StudyBackupsDir, FileObjectIdentity.ReadDirectory(data.StudyBackupsDir));
        if (create)
            return backups.CreateChild(request.ChangeId, allowExisting: true);
        var directory = JournalPath(data, request);
        return OutputDirectory.Pin(directory, FileObjectIdentity.ReadDirectory(directory));
    }

    private static void WriteNew(string path, ReadOnlySpan<byte> bytes)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(bytes);
        file.Flush(flushToDisk: true);
    }
}
