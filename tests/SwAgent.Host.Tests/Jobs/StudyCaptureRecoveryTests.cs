using System.Text.Json;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Host.Jobs;
using SwAgent.Win32.Files;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class StudyCaptureRecoveryTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("swagent-public-capture-");

    [Theory]
    [InlineData(null, "ok")]
    [InlineData("takeover", "partial")]
    [InlineData("replace-receipt", "partial")]
    [InlineData("change-input", "partial")]
    [InlineData("missing-authority", "partial")]
    [InlineData("authorization-mismatch", "partial")]
    public void Reconciles_only_the_prepared_commit_and_its_exact_native_file_set(string? disruption, string expected)
    {
        var data = new DataRoot(_fixture.CreateSubdirectory("data").FullName);
        using var parent = Open(_fixture.CreateSubdirectory("output").FullName);
        using var run = parent.CreateChild("run");
        var sourceDirectory = _fixture.CreateSubdirectory("source").FullName;
        string[] leaves = ["wing.SLDASM", "fixed.SLDPRT", "moving.SLDPRT"];
        var plan = new StudyCaptureInspection(new(120, new DateTimeOffset(2026, 11, 21, 14, 0, 0, TimeSpan.Zero)),
            run.Path, Wire(parent.Identity),
            leaves.Select((leaf, index) => new StudyCaptureInput(Path.Combine(sourceDirectory, leaf),
                new(new(123, (ulong)index + 1, 0), 5, new string('A', 64)), index == 1, 42, new string('B', 64))).ToArray(),
            new string('C', 64));
        var serviceJob = JobId.New();
        var request = new StudyCaptureActRequest("c_" + serviceJob.Value[2..], "service:" + serviceJob.Value,
            Guid.NewGuid().ToString("N"), "", plan, serviceJob, "sim", "wing-study", AuthorizeVariants: true);
        request = request with { PlanHash = request.ComputePlanHash() };
        var recovery = StudyCaptureRecoveryRequest.Parse(new StudyCaptureRecoveryRequest(request).ToPayload());

        using var backup = ClosedStepAct.NewBackupDirectory(data, request.ChangeId);
        var manifestPath = Path.Combine(run.Path, StudyCapturePublication.ManifestName);
        var captureFiles = leaves.Select(leaf =>
        {
            var path = Path.Combine(run.Path, leaf);
            File.WriteAllText(path, leaf);
            using var file = run.OpenForBackup(leaf);
            return new { path, state = file.State };
        }).ToArray();
        var manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1,
            verified = true,
            capturePublished = true,
            changeId = request.ChangeId,
            planHash = request.PlanHash,
            serviceJobId = request.ServiceJobId.Value,
            clientId = request.ClientId,
            studyId = request.StudyId,
            initiatingSessionId = request.InitiatingSessionId,
            authorizeVariants = disruption != "authorization-mismatch",
            runFolder = run.Path,
            runFolderIdentity = run.Identity,
            manifest = manifestPath,
            capturedFiles = captureFiles,
        });

        const string authorityLeaf = "capture-publication.json";
        OutputFileState Publish() => StudyCapturePublication.Commit(run, manifest, receipt =>
        {
            if (disruption == "missing-authority")
                return;
            File.WriteAllBytes(Path.Combine(backup.Path, authorityLeaf), JsonSerializer.SerializeToUtf8Bytes(new
            {
                request.ChangeId,
                request.PlanHash,
                backup = backup.Identity,
                run = run.Identity,
                receipt,
            }, JsonSerializerOptions.Web));
        }, (_, publish) =>
        {
            if (disruption == "takeover")
                throw new IOException("The user took over before publication.");
            publish();
        });

        OutputFileState? published = null;
        if (disruption == "takeover")
            Assert.Throws<IOException>(() => Publish());
        else
            published = Publish();
        if (disruption == "replace-receipt")
        {
            File.Move(manifestPath, Path.Combine(parent.Path, "displaced-receipt.json"));
            File.WriteAllBytes(manifestPath, manifest);
        }
        if (disruption == "change-input")
            File.AppendAllText(captureFiles[1].path, "tamper");

        var report = StudyCaptureAct.Recover(recovery, data, CancellationToken.None);
        Assert.Equal(expected, report["status"]?.GetValue<string>());
        if (expected == "ok")
        {
            Assert.Equal(published!.Sha256, report["captureSha256"]?.GetValue<string>());
            Assert.Equal(published.Identity, report["manifestIdentity"]!.Deserialize<FileObjectIdentity>(JsonSerializerOptions.Web));
            Assert.Equal(run.Identity, report["runFolderIdentity"]!.Deserialize<FileObjectIdentity>(JsonSerializerOptions.Web));
            Assert.Equal(leaves.Skip(1), report["capturedPartLeaves"]!.Deserialize<string[]>());
            Assert.Equal(manifestPath, report["manifest"]?.GetValue<string>());
            Assert.True(report["recovered"]?.GetValue<bool>());
        }
        else
        {
            Assert.Null(report["captureSha256"]);
            Assert.Null(report["manifest"]);
        }
        Assert.Equal(disruption != "takeover", File.Exists(manifestPath));
        Assert.Equal(disruption != "missing-authority", File.Exists(Path.Combine(backup.Path, authorityLeaf)));
    }

    [Fact]
    public void Rejects_a_run_beneath_the_private_data_root()
    {
        var dataDirectory = _fixture.CreateSubdirectory("private bridge data");
        var data = new DataRoot(dataDirectory.FullName);
        var nested = dataDirectory.CreateSubdirectory("nested");
        Assert.Throws<IOException>(() => StudyCaptureAct.RequireOutsideDataRoot(data, Path.Combine(nested.FullName, "run")));
        var sibling = _fixture.CreateSubdirectory("private bridge data sibling");
        StudyCaptureAct.RequireOutsideDataRoot(data, Path.Combine(sibling.FullName, "run"));
    }

    private static WriteFileIdentity Wire(FileObjectIdentity value) => new(value.Volume, value.Low, value.High);

    private static OutputDirectory Open(string path) => OutputDirectory.Pin(path, FileObjectIdentity.ReadDirectory(path));

    public void Dispose() => _fixture.Delete(recursive: true);
}
