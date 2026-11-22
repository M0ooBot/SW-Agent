using System.ComponentModel;
using System.Text.Json;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using SwAgent.Win32.Files;
using Xunit;
using static SwAgent.Study.StudyVariantPublicationProof;

namespace SwAgent.Host.Tests.Jobs;

public sealed class StudyVariantPublicationTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("swagent-study-variant-");

    [Fact]
    public void Publishing_renames_one_exact_directory_with_both_artifacts()
    {
        using var run = OutputDirectory.Pin(_fixture.FullName, FileObjectIdentity.ReadDirectory(_fixture.FullName));
        var identity = StagePair(run, "private");
        Assert.False(Directory.Exists(Path.Combine(run.Path, "final")));

        run.PublishChild("private", identity, "final");

        var path = Path.Combine(run.Path, "final");
        using var published = OutputDirectory.Pin(path, identity);
        Assert.False(Directory.Exists(Path.Combine(run.Path, "private")));
        Assert.Equal("step", File.ReadAllText(Path.Combine(path, StepName)));
        Assert.Equal("companion", File.ReadAllText(Path.Combine(path, ManifestName)));
    }

    [Fact]
    public void Publishing_refuses_a_replaced_source_or_later_destination_claim()
    {
        using var run = OutputDirectory.Pin(_fixture.FullName, FileObjectIdentity.ReadDirectory(_fixture.FullName));
        var identity = StagePair(run, "private");
        var path = Path.Combine(run.Path, "final");
        Directory.CreateDirectory(path);
        var claimant = Path.Combine(path, "claim");
        File.WriteAllText(claimant, "keep");
        Assert.ThrowsAny<Win32Exception>(() => run.PublishChild("private", identity, "final"));
        Assert.Equal("keep", File.ReadAllText(claimant));

        Directory.Move(Path.Combine(run.Path, "private"), Path.Combine(run.Path, "moved"));
        _ = StagePair(run, "private");
        Assert.Throws<IOException>(() => run.PublishChild("private", identity, "unused"));
        Assert.False(Directory.Exists(Path.Combine(run.Path, "unused")));
    }

    [Theory]
    [InlineData("staged substitution")]
    [InlineData("candidate substitution")]
    [InlineData("candidate extra")]
    [InlineData("lost response")]
    public void File_only_recovery_requires_the_committed_pair_and_exact_retained_fingerprints(string fault)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var data = new DataRoot(_fixture.CreateSubdirectory("data").FullName);
        var runPath = _fixture.CreateSubdirectory("run").FullName;
        var assembly = Path.Combine(runPath, "assembly.sldasm");
        var part = Path.Combine(runPath, "child.sldprt");
        var sibling = Path.Combine(runPath, "sibling.sldprt");
        var inputs = new[] { assembly, part, sibling };
        var originals = inputs.Select(path => Path.Combine(_fixture.FullName, Path.GetFileName(path))).ToArray();
        foreach (var file in inputs.Concat(originals))
            File.WriteAllText(file, "disposable fingerprint control");
        using var run = OutputDirectory.Pin(runPath, FileObjectIdentity.ReadDirectory(runPath));
        var captureJob = JobId.New();
        var capturePath = Path.Combine(runPath, "capture.json");
        var nativeHash = new string('A', 64);
        File.WriteAllBytes(capturePath, JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1, verified = true, capturePublished = true, originalsPreserved = true,
            authorizeVariants = true, runFolder = runPath, runFolderIdentity = run.Identity, manifest = capturePath,
            serviceJobId = captureJob.Value, changeId = "c_" + captureJob.Value[2..],
            clientId = "sim", studyId = "study", assembly, sourcePid = 17, sourceStartUtcTicks = "1",
            capturedFiles = inputs.Select(path => new { path, state = FileFingerprint.Read(path) }),
            originalInputs = originals.Select(path => new { path, state = FileFingerprint.Read(path), liveSha256 = nativeHash }),
            nativeParts = new[] { new
            {
                capturedPath = part, source = originals[1], drivingDimension = StudyVariantAct.Dimension,
                liveDimensionMetres = .030,
            } },
        }));

        var captureFile = FileFingerprint.Read(capturePath);
        var datum = new StudyAircraftDatum("fixture", "firewall", StudyAircraftDatum.FirewallBox, [24, 6, 7]);
        var input = new StudyVariantInput(captureJob, captureFile.Sha256, Path.GetFileName(part), .034, datum,
            StudyVariantInput.SupportedRegions);
        var request = new StudyVariantRequest(new InstanceRef(42, DateTimeOffset.UnixEpoch), input, capturePath,
            Identity(captureFile.Identity), Identity(run.Identity), JobId.New(), "sim", "study");
        using var capture = StudyVariantCapture.Open(request, data);
        Authority authority;
        using (var stage = run.CreateChild("private"))
        {
            File.WriteAllText(Path.Combine(stage.Path, StepName), PlanarStudyStepTests.RectangularStep());
            var native = StudyVariantGeometry.Measure(PlanarStudyStepTests.Sample(), datum, .034);
            authority = StudyVariantPublication.Prepare(request, data, capture, stage, native, new string('B', 64), "34.1.1",
                new Timings(1, 2, 3, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddSeconds(1)));
        }

        Assert.Contains("never published", Assert.Throws<IOException>(() => StudyVariantPublication.Recover(request, data, cancellation)).Message);
        var candidate = Path.Combine(run.Path, FinalName(request));
        var journal = Path.Combine(data.StudyBackupsDir, request.ChangeId);
        if (fault == "staged substitution")
        {
            var staging = Path.Combine(run.Path, "private");
            Substitute(staging);
            using var stage = OutputDirectory.Pin(staging, authority.Directory);
            Assert.Contains("stale", Assert.Throws<IOException>(() => RequireCandidate(stage, authority)).Message);
            Assert.False(Directory.Exists(candidate));
            Assert.False(File.Exists(Path.Combine(journal, CommitName)));
            return;
        }

        run.PublishChild("private", authority.Directory, FinalName(request));
        Assert.Contains("no committed publication marker",
            Assert.Throws<IOException>(() => StudyVariantPublication.Recover(request, data, cancellation)).Message);
        if (fault == "candidate substitution")
        {
            Substitute(candidate);
            Assert.Contains("stale", Assert.Throws<IOException>(() => Commit(() => { })).Message);
            Assert.False(File.Exists(Path.Combine(journal, CommitName)));
            return;
        }
        if (fault == "candidate extra")
        {
            var unrelated = Path.Combine(candidate, "unrecognized.txt");
            Assert.Contains("exactly its two pinned artifacts",
                Assert.Throws<IOException>(() => Commit(() => File.WriteAllText(unrelated, "independent writer"))).Message);
            Assert.Equal("independent writer", File.ReadAllText(unrelated));
            Assert.False(File.Exists(Path.Combine(journal, CommitName)));
            return;
        }

        Assert.Contains("reply was lost", Assert.Throws<IOException>((Action)(() =>
        {
            _ = Commit(() => { });
            throw new IOException("The worker reply was lost after committing both files.");
        })).Message);
        var recovered = StudyVariantPublication.Recover(request, data, cancellation);
        Assert.True(recovered["recovered"]!.GetValue<bool>());
        Assert.Equal(request.ChangeId, recovered["changeId"]!.GetValue<string>());
        Assert.Equal(request.CaptureChangeId, recovered["captureChangeId"]!.GetValue<string>());

        File.AppendAllText(recovered["manifest"]!.GetValue<string>(), " ");
        Assert.Contains("stale", Assert.Throws<IOException>(() => StudyVariantPublication.Recover(request, data, cancellation)).Message);

        void Substitute(string folder)
        {
            var old = Path.Combine(folder, StepName);
            var moved = Path.Combine(_fixture.FullName, "displaced.step");
            File.Move(old, moved);
            File.Copy(moved, old);
        }

        System.Text.Json.Nodes.JsonObject Commit(Action requireCurrent) =>
            StudyVariantPublication.Commit(request, data, run, authority, requireCurrent);
    }

    private static WriteFileIdentity Identity(FileObjectIdentity identity) => new(identity.Volume, identity.Low, identity.High);

    private static FileObjectIdentity StagePair(OutputDirectory run, string name)
    {
        using var staged = run.CreateChild(name);
        File.WriteAllText(Path.Combine(staged.Path, StepName), "step");
        File.WriteAllText(Path.Combine(staged.Path, ManifestName), "companion");
        return staged.Identity;
    }

    public void Dispose() => _fixture.Delete(recursive: true);
}
