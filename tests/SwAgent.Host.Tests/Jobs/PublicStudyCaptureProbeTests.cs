#if HOLD_OFF_PROBE
using System.Text.Json;
using SwAgent.Core.Jobs;
using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using SwAgent.Win32.Files;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class PublicStudyCaptureProbeTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("swagent-public-capture-probe-");
    private const int SourcePid = 1234;
    private const long SourceStartUtcTicks = 639309115642736391;
    private static readonly string[] NativeLeaves = ["assembly.SLDASM", "target.SLDPRT", "follower.SLDPRT"];

    [Theory]
    [InlineData("capture-")]
    [InlineData("release-capture-")]
    public void Observes_every_actual_native_identity_length_and_hash_on_both_proof_paths(string prefix)
    {
        var (request, originals, copies) = CreateCapture(prefix);
        var wire = JsonSerializer.Serialize(request, JsonSerializerOptions.Web);
        var observed = Observe(PublicStudyCaptureProbe.Parse(wire), originals);
        var rows = observed.GetProperty("capturedFiles").EnumerateArray().ToArray();
        Assert.Equal(3, rows.Length);
        foreach (var (copy, row) in copies.Zip(rows))
        {
            Assert.Equal(copy.Path, row.GetProperty("path").GetString());
            Assert.Equal(copy.State, row.GetProperty("state").Deserialize<FileFingerprint>());
        }

        Assert.Equal(observed.GetRawText(), Observe(request, originals).GetRawText());
    }

    [Fact]
    public void Refuses_a_changed_or_replaced_native_file()
    {
        var (request, originals, copies) = CreateCapture("capture-");
        var sibling = copies[2];
        File.WriteAllText(sibling.Path, "other copy");
        Assert.Throws<IOException>(() => Observe(request, originals));

        File.WriteAllText(sibling.Path, "study copy");
        Assert.Equal(sibling.State, FileFingerprint.Read(sibling.Path));
        File.Move(sibling.Path, sibling.Path + ".displaced");
        File.WriteAllText(sibling.Path, "study copy");
        Assert.Throws<IOException>(() => Observe(request, originals));
    }

    [Fact]
    public void Refuses_mismatched_receipt_job_study_source_and_hash()
    {
        var (request, originals, _) = CreateCapture("capture-");
        Assert.Throws<IOException>(() => Observe(request with { StudyId = "wrong-study" }, originals));
        var unrelatedJob = JobId.New().Value;
        Assert.Throws<IOException>(() => Observe(request with { ServiceJobId = unrelatedJob, ChangeId = "c_" + unrelatedJob[2..] }, originals));
        Assert.Throws<IOException>(() => Observe(request with { CaptureSha256 = new string('0', 64) }, originals));
        Assert.Throws<IOException>(() => Observe(request with { ManifestIdentity = request.RunFolderIdentity }, originals));
        Assert.Throws<IOException>(() => Observe(request, originals, SourcePid + 1));
        Assert.Throws<IOException>(() => Observe(request, originals, startTicks: SourceStartUtcTicks + 1));
        Assert.Throws<IOException>(() => Observe(request, originals.Skip(1).ToArray()));
    }

    private JsonElement Observe(PublicStudyCaptureProbe.Request request, (string Path, FileFingerprint State)[] originals,
        int pid = SourcePid, long startTicks = SourceStartUtcTicks) =>
        JsonSerializer.SerializeToElement(PublicStudyCaptureProbe.Observe(request, _root.FullName, pid, startTicks, originals, default));

    private (PublicStudyCaptureProbe.Request Request, (string Path, FileFingerprint State)[] Originals,
        (string Path, FileFingerprint State)[] Copies) CreateCapture(string prefix)
    {
        var source = _root.CreateSubdirectory("source").FullName;
        var runPath = _root.CreateSubdirectory(prefix + Guid.NewGuid().ToString("N")).FullName;
        using var run = OutputDirectory.Pin(runPath, FileObjectIdentity.ReadDirectory(runPath));
        var originals = Make(source, "fixture");
        var copies = Make(run.Path, "study copy");
        var job = JobId.New().Value;
        var change = "c_" + job[2..];
        const string study = "test-study";
        const string plan = "test-plan";
        var manifestPath = Path.Combine(run.Path, StudyCapturePublication.ManifestName);
        var manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1,
            verified = true,
            capturePublished = true,
            originalsPreserved = true,
            authorizeVariants = true,
            studyId = study,
            serviceJobId = job,
            changeId = change,
            clientId = "sim",
            planHash = plan,
            sourcePid = SourcePid,
            sourceStartUtcTicks = "639309115642736391",
            runFolder = run.Path,
            runFolderIdentity = run.Identity,
            manifest = manifestPath,
            originalInputs = originals.Select(row => new { path = row.Path, state = row.State }),
            capturedFiles = copies.Select(row => new { path = row.Path, state = row.State }),
        });
        var proof = StudyCapturePublication.Commit(run, manifest, _ => { }, (_, publish) => publish());
        return (new(manifestPath, proof.Sha256, proof.Identity, run.Identity, job, change, study, plan), originals, copies);
    }

    private static (string Path, FileFingerprint State)[] Make(string directory, string bytes) =>
        [.. NativeLeaves.Select(leaf =>
        {
            var path = Path.Combine(directory, leaf);
            File.WriteAllText(path, bytes);
            return (path, FileFingerprint.Read(path));
        })];

    public void Dispose() => _root.Delete(recursive: true);
}
#endif
