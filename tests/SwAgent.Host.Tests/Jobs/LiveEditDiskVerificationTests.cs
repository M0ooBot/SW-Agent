using SwAgent.Core.Ipc;
using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using SwAgent.Win32.Files;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class LiveEditDiskVerificationTests
{
    [Fact]
    public async Task External_write_names_only_the_changed_protected_file_and_does_not_claim_the_initiator()
    {
        var root = Directory.CreateTempSubdirectory("swagent-live-edit-observation-");
        try
        {
            var first = Path.Combine(root.FullName, "first.dat");
            var second = Path.Combine(root.FullName, "second.dat");
            File.WriteAllText(first, "first saved bytes");
            File.WriteAllText(second, "second saved bytes");
            var token = TestContext.Current.CancellationToken;
            using var observation = FileWriteObservation.Arm([first, second], token);
            observation.CaptureBaseline(token);
            var before = FileFingerprint.Read(second);
            await Task.Run(() => File.WriteAllText(second, "externally changed second bytes"), token);
            var findings = new List<JobFinding>();
            var error = Assert.Throws<LiveEditDiskVerification.ChangedException>(() =>
                LiveEditDiskVerification.RequireUnchanged(FileFingerprint.Read(second) == before ? [] : [second],
                    observation.Verify(token), findings.Add));
            Assert.Contains(second, error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(first, error.Message, StringComparison.Ordinal);
            Assert.Collection(findings, finding =>
            {
                Assert.Equal("protectedFileChanged", finding.Kind);
                Assert.Equal(second, finding.Path);
                Assert.Contains("initiator is unknown", finding.Detail, StringComparison.Ordinal);
            });
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void An_oplock_break_alone_reports_missing_coverage_without_claiming_a_write()
    {
        const string path = @"C:\fixture.dat";
        var findings = new List<JobFinding>();
        Assert.Throws<LiveEditDiskVerification.CoverageException>(() =>
            LiveEditDiskVerification.RequireUnchanged([], [new(path, FileObservationFindingKind.OplockBroken, "Test break.")],
                findings.Add));
        Assert.Collection(findings, finding =>
        {
            Assert.Equal("coverageLost", finding.Kind);
            Assert.Equal(path, finding.Path);
        });
    }
}
