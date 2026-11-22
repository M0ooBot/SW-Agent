using System.Globalization;
using IO = System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Win32.Files;

namespace SwAgent.Study;

/// <summary>Reconciles one exact publication without starting a worker or calling CAD.</summary>
internal static class StudyVariantPublicationProof
{
    internal const string StepName = "variant.step";
    internal const string ManifestName = "geometry.json";
    internal const int MaximumManifestBytes = 128 * 1024;
    private const int MaximumAuthorityBytes = 8 * 1024;
    private const int MaximumStepBytes = 512 * 1024;
    internal const string PendingName = "authority.pending.json";
    internal const string CommitName = "commit.json";

    internal static string FinalName(StudyVariantRequest request) => $"variant-{request.ServiceJobId.Value}";

    internal static JsonObject? Recover(StudyVariantRequest request, DataRoot data, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var runFolder = IO.Path.GetDirectoryName(request.CaptureManifest)!;
        using var run = OutputDirectory.Pin(runFolder, FileId(request.RunFolderIdentity));
        using var capture = run.OpenForBackup("capture.json", MaximumManifestBytes);
        Require(capture.State.Identity == FileId(request.CaptureManifestIdentity) &&
            string.Equals(capture.State.Sha256, request.Input.CaptureSha256, StringComparison.OrdinalIgnoreCase),
            "The retained capture directory or manifest is stale.");
        using (var document = JsonDocument.Parse(IO.File.ReadAllBytes(request.CaptureManifest)))
        {
            var proof = document.RootElement;
            Require(proof.GetProperty("schemaVersion").GetInt32() == 1 &&
                proof.GetProperty("verified").GetBoolean() && proof.GetProperty("capturePublished").GetBoolean() &&
                proof.GetProperty("originalsPreserved").GetBoolean() && proof.GetProperty("authorizeVariants").GetBoolean() &&
                proof.GetProperty("changeId").GetString() == request.CaptureChangeId &&
                proof.GetProperty("serviceJobId").GetString() == request.Input.CaptureJobId.Value &&
                proof.GetProperty("clientId").GetString() == request.ClientId && proof.GetProperty("studyId").GetString() == request.StudyId &&
                proof.GetProperty("runFolderIdentity").Deserialize<FileObjectIdentity>() == run.Identity &&
                PathIdentity.Comparer.Equals(proof.GetProperty("manifest").GetString(), request.CaptureManifest),
                "The capture manifest does not bind this authorized variant and run.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var journalPath = IO.Path.Combine(data.StudyBackupsDir, request.ChangeId);
        var candidateExists = Exists(IO.Path.Combine(run.Path, FinalName(request)));
        var markerExists = Exists(IO.Path.Combine(journalPath, CommitName));
        if (!candidateExists && !markerExists)
            return null;

        Require(candidateExists, "The committed variant directory is missing.");
        Require(markerExists, "The variant candidate has no committed publication marker.");
        using var journal = OutputDirectory.Pin(journalPath, FileObjectIdentity.ReadDirectory(journalPath));
        using var lease = journal.OpenForBackup(CommitName, MaximumAuthorityBytes);
        var authority = ReadAuthority(request, journal, CommitName, lease);
        cancellationToken.ThrowIfCancellationRequested();
        return ReadPublished(request, run, authority, recovered: true);
    }

    private static bool Exists(string path)
    {
        try
        {
            _ = IO.File.GetAttributes(path);
            return true;
        }
        catch (Exception error) when (error is IO.FileNotFoundException or IO.DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static FileObjectIdentity FileId(WriteFileIdentity value) => new(value.Volume, value.Low, value.High);

    private static void Require(bool observed, string message)
    {
        if (!observed)
            throw new IO.IOException(message);
    }

    internal static JsonObject Commit(StudyVariantRequest request, OutputDirectory run, OutputDirectory journal,
        Authority authority, Action requireCurrent)
    {
        using var pending = journal.Open(PendingName);
        Require(pending.State.Length is > 0 and <= MaximumAuthorityBytes &&
            ReadAuthority(request, journal, PendingName, pending) == authority,
            "The pending variant authority does not match the exact verified artifacts.");
        return ReadPublished(request, run, authority, recovered: false, (published, step, manifest) =>
        {
            requireCurrent();
            RequirePair(published, step, manifest);
            pending.MoveNoReplace(journal, CommitName);
        });
    }

    internal static void RequireCandidate(OutputDirectory folder, Authority authority)
    {
        using var step = folder.OpenForBackup(StepName, MaximumStepBytes);
        using var manifest = folder.OpenForBackup(ManifestName, MaximumManifestBytes);
        RequirePair(folder, step, manifest);
        Require(step.State == authority.Step && manifest.State == authority.Manifest,
            "A staged study artifact is stale or its pinned identity has changed.");
    }

    private static Authority ReadAuthority(StudyVariantRequest request, OutputDirectory journal, string leaf,
        OutputDirectory.OutputFile lease)
    {
        using var reader = new IO.FileStream(IO.Path.Combine(journal.Path, leaf), IO.FileMode.Open,
            IO.FileAccess.Read, IO.FileShare.Read | IO.FileShare.Delete);
        var authority = JsonSerializer.Deserialize<Authority>(reader) ??
            throw new IO.IOException("The retained variant publication authority is missing or invalid.");
        Require(journal.Find(leaf) == lease.State.Identity && authority.RequestHash == request.ComputeHash(),
            "The retained variant publication authority does not match its exact admitted request.");
        return authority;
    }

    private static JsonObject ReadPublished(StudyVariantRequest request, OutputDirectory run, Authority authority, bool recovered,
        Action<OutputDirectory, OutputDirectory.OutputFile, OutputDirectory.OutputFile>? commit = null)
    {
        run.RequireCurrent();
        var final = IO.Path.Combine(run.Path, FinalName(request));
        Require(IO.Directory.Exists(final), "The staged STEP and geometry pair was never published.");
        using var published = OutputDirectory.Pin(final, authority.Directory);
        using var step = published.OpenForBackup(StepName, MaximumStepBytes);
        using var manifest = published.OpenForBackup(ManifestName, MaximumManifestBytes);
        RequirePair(published, step, manifest);
        Require(step.State == authority.Step && manifest.State == authority.Manifest,
            "A published study artifact is stale or its pinned identity has changed.");
        var companion = StudyGeometryManifest.Parse(IO.File.ReadAllBytes(IO.Path.Combine(final, ManifestName)));
        Require(companion.StepSha256 == step.State.Sha256 && companion.ServiceJobId == request.ServiceJobId &&
            companion.SchemaVersion == 1 && companion.ClientId == request.ClientId && companion.StudyId == request.StudyId &&
            companion.InitiatingSessionId == request.InitiatingSessionId && companion.ChangeId == request.ChangeId &&
            companion.CaptureChangeId == request.CaptureChangeId && companion.CaptureJobId == request.Input.CaptureJobId &&
            string.Equals(companion.CaptureSha256, request.Input.CaptureSha256, StringComparison.OrdinalIgnoreCase) &&
            companion.CaptureManifestIdentity == request.CaptureManifestIdentity && companion.RunFolderIdentity == request.RunFolderIdentity &&
            companion.Instance == request.Instance && companion.VariantDimensionMetres == request.Input.DimensionMetres &&
            PathIdentity.Comparer.Equals(companion.PartLeaf, request.Input.PartLeaf),
            "STEP and companion no longer identify the same verified, attributed outcome.");
        // The files and their directory remain pinned while the private receipt crosses the commit boundary.
        commit?.Invoke(published, step, manifest);
        RequirePair(published, step, manifest);
        return new JsonObject
        {
            ["status"] = "ok",
            ["summary"] = "Rebuilt the pinned native study part and verified its STEP and geometry companion.",
            ["serviceJobId"] = request.ServiceJobId.Value,
            ["changeId"] = request.ChangeId,
            ["clientId"] = request.ClientId,
            ["studyId"] = request.StudyId,
            ["initiatingSessionId"] = request.InitiatingSessionId,
            ["captureJobId"] = request.Input.CaptureJobId.Value,
            ["captureChangeId"] = request.CaptureChangeId,
            ["captureManifest"] = request.CaptureManifest,
            ["captureSha256"] = companion.CaptureSha256,
            ["captureManifestIdentity"] = Identity(request.CaptureManifestIdentity),
            ["runFolderIdentity"] = Identity(request.RunFolderIdentity),
            ["stepPath"] = IO.Path.Combine(final, StepName),
            ["stepSha256"] = step.State.Sha256,
            ["manifest"] = IO.Path.Combine(final, ManifestName),
            ["manifestSha256"] = manifest.State.Sha256,
            ["variantNativeSha256"] = companion.VariantNativeSha256,
            ["capturedNativeSha256"] = companion.CapturedNativeSha256,
            ["partLeaf"] = companion.PartLeaf,
            ["solidWorksRevision"] = companion.SolidWorksRevision,
            ["capturedDimensionMetres"] = companion.CapturedDimensionMetres,
            ["variantDimensionMetres"] = companion.VariantDimensionMetres,
            ["pid"] = request.Instance.Pid,
            ["startUtcTicks"] = request.Instance.Start.UtcTicks.ToString(CultureInfo.InvariantCulture),
            ["openMs"] = authority.Timings.OpenMs,
            ["rebuildMs"] = authority.Timings.RebuildMs,
            ["exportMs"] = authority.Timings.ExportMs,
            ["startedCadUtcTicks"] = authority.Timings.Started.UtcTicks.ToString(CultureInfo.InvariantCulture),
            ["finishedCadUtcTicks"] = authority.Timings.Finished.UtcTicks.ToString(CultureInfo.InvariantCulture),
            ["recovered"] = recovered,
        };
    }

    internal static void RequirePair(OutputDirectory folder, OutputDirectory.OutputFile step, OutputDirectory.OutputFile manifest)
    {
        Require(step.State.Length > 0 && manifest.State.Length > 0 && step.State.Identity != manifest.State.Identity &&
            folder.Find(StepName) == step.State.Identity && folder.Find(ManifestName) == manifest.State.Identity &&
            IO.Directory.EnumerateFileSystemEntries(folder.Path).Select(IO.Path.GetFileName).ToHashSet(StringComparer.Ordinal)
                .SetEquals([StepName, ManifestName]), "The variant directory must contain exactly its two pinned artifacts.");
    }

    private static JsonObject Identity(WriteFileIdentity value) => new()
    {
        ["volume"] = value.Volume,
        ["low"] = value.Low,
        ["high"] = value.High,
    };

    internal sealed record Timings(long OpenMs, long RebuildMs, long ExportMs, DateTimeOffset Started, DateTimeOffset Finished);

    internal sealed record Authority(string RequestHash, FileObjectIdentity Directory, OutputFileState Step,
        OutputFileState Manifest, Timings Timings);
}
