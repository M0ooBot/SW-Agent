using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using Xunit;

namespace SwAgent.Core.Tests.Jobs;

public sealed class CleanupTimingJournalTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("swagent-cleanup-").FullName;

    [Theory]
    [InlineData("{\"computeDeadlineMs\":30,\"computeDeadlineMs\":60}")]
    [InlineData("{\"computeDeadlineMs\":\"invalid\"}")]
    public void Invalid_header_is_ignored(string header)
    {
        var job = JobId.New();
        File.WriteAllLines(PathFor(job), [header, "{\"callSite\":\"test\",\"milliseconds\":2}"]);

        Assert.Null(CleanupTimingJournal.Read(_directory, job, out var closed));
        Assert.Empty(closed);
    }

    [Theory]
    [InlineData("{\"callSite\":\"close\",\"callSite\":\"checkpoint\",\"milliseconds\":1}")]
    [InlineData("{\"complete\":true,\"complete\":true}")]
    [InlineData("{\"sequence\":1,\"callSite\":\"wrong\",\"milliseconds\":1}")]
    [InlineData("{\"callSite\":\"native\",\"milliseconds\":1e1000}")]
    [InlineData("{")]
    public void Invalid_tail_keeps_prior_rows_and_the_last_known_active_scope(string tail)
    {
        var job = JobId.New();
        File.WriteAllLines(PathFor(job),
        [
            "{\"computeDeadlineMs\":30}",
            "{\"callSite\":\"verified\",\"milliseconds\":2}",
            "{\"sequence\":1,\"startedCallSite\":\"native\"}",
            tail,
        ]);

        var timing = CleanupTimingJournal.Read(_directory, job, out var closed)!;
        Assert.Equal("verified", Assert.Single(timing["entries"]!.AsArray())!["callSite"]!.GetValue<string>());
        Assert.Equal("native", Assert.Single(timing["inProgress"]!.AsArray())!.GetValue<string>());
        Assert.False(timing["complete"]!.GetValue<bool>());
        Assert.Empty(closed);
    }

    [Fact]
    public void Last_installed_capture_supersedes_earlier_capture_for_the_same_artifact()
    {
        var job = JobId.New();
        var reference = "artifact:" + Guid.NewGuid().ToString("N");
        var artifact = new AgentDocumentArtifact(reference, "c_" + job.Value[2..],
            new("document:" + Guid.NewGuid().ToString("N"), "", "Fixture", "Default", true, 1, 1, true));
        using (var journal = new CleanupTimingJournal(_directory, job, 30_000))
        {
            journal.RecordOwnedCapture(artifact, 1.5);
            journal.Record("fixture.capture[2].track", 6);
            journal.RecordOwnedCapture(artifact with { Document = artifact.Document with { Stamp = 2 } }, 5.5);
        }

        var timing = CleanupTimingJournal.Read(_directory, job, out _)!;
        var capture = timing["ownedCaptures"]![reference]!;
        Assert.Equal(2, capture["artifact"]!["document"]!["stamp"]!.GetValue<int>());
        Assert.Equal(5.5, capture["milliseconds"]!.GetValue<double>());
        Assert.Single(timing["entries"]!.AsArray());
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string PathFor(JobId job) => Path.Combine(_directory, job.Value + "-cleanup-timings.json");
}
