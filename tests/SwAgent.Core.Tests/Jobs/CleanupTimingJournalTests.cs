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

    [Theory]
    [InlineData(null)]
    [InlineData(0d)]
    public void An_origin_capture_refresh_supersedes_the_measured_row(double? latestCost)
    {
        var job = JobId.New();
        var reference = "artifact:" + Guid.NewGuid().ToString("N");
        var artifact = new AgentDocumentArtifact(reference, "c_" + job.Value[2..],
            new("document:" + Guid.NewGuid().ToString("N"), "", "Fixture", "Default", true, 1, 1, true));
        using (var journal = new CleanupTimingJournal(_directory, job, 30_000))
        {
            journal.Record("first.readContent", 2);
            journal.RecordOwnedCapture(artifact, 2);
            journal.Record("refresh.track", 5);
            journal.RecordOwnedCapture(artifact with { Document = artifact.Document with { Stamp = 2 } }, latestCost);
        }

        var timing = CleanupTimingJournal.Read(_directory, job, out _)!;
        var capture = timing["ownedCaptures"]![reference]!.AsObject();
        Assert.Equal(2, capture["artifact"]!["document"]!["stamp"]!.GetValue<int>());
        Assert.True(capture.ContainsKey("milliseconds"));
        Assert.Equal(latestCost, capture["milliseconds"]?.GetValue<double>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Mandatory_guard_rows_survive_optional_diagnostics_reaching_their_limit(bool byteLimit)
    {
        var job = JobId.New();
        using (var journal = new CleanupTimingJournal(_directory, job, 600_000L, staged: true, maxGuardStages: 2))
        {
            Assert.True(journal.RecordGuardStageStart(1, null, "setup"));
            journal.RecordGuardStageAllowance(1, 1000);
            if (byteLimit)
                journal.Record(new string('x', 8 * 1024 * 1024), 1);
            else
                for (var index = 0; index <= 32_768; index++)
                    journal.Record("diagnostic", 1);

            journal.RecordGuardStageEnd(1, 12, computeMilliseconds: 8);
            Assert.True(journal.RecordGuardStageStart(2, "document:fixture", "capture"));
            journal.RecordGuardStageAllowance(2, 1000);
        }

        var timing = CleanupTimingJournal.Read(_directory, job, out _)!;
        Assert.False(timing["complete"]!.GetValue<bool>());
        Assert.Equal(600_000L, timing["computeAllowanceTotalMs"]!.GetValue<long>());
        var stages = timing["guardStages"]!.AsArray();
        Assert.Equal(2, stages.Count);
        Assert.Equal(12d, stages[0]!["milliseconds"]!.GetValue<double>());
        Assert.Equal(8d, stages[0]!["computeMilliseconds"]!.GetValue<double>());
        Assert.Equal(1000, stages[1]!["allowanceMs"]!.GetValue<int>());
        Assert.Null(stages[1]!["milliseconds"]);
    }

    [Fact]
    public void A_mutation_cannot_start_when_its_proof_file_cannot_be_opened()
    {
        var job = JobId.New();
        Directory.CreateDirectory(ProofPath(job));
        using (var journal = new CleanupTimingJournal(_directory, job, 600_000, staged: true, maxGuardStages: 3))
        {
            Assert.True(journal.RecordGuardStageStart(1, null, "setup"));
            Assert.Throws<IOException>(() => journal.RecordOwnershipMutation("document:owned"));
        }

        var timing = CleanupTimingJournal.Read(_directory, job, out var closed)!;
        Assert.False(timing["ownershipProofReadable"]!.GetValue<bool>());
        Assert.Null(timing["mutatingOwnedDocuments"]);
        Assert.Empty(closed);
    }

    [Fact]
    public void An_unreadable_proof_tail_preserves_prior_verified_outcomes_but_disallows_open_dispositions()
    {
        var job = JobId.New();
        var artifact = "artifact:" + Guid.NewGuid().ToString("N");
        using (var journal = new CleanupTimingJournal(_directory, job, 600_000, staged: true, maxGuardStages: 3))
        {
            journal.RecordOwnershipMutation("document:closed");
            journal.RecordVerifiedClose(artifact);
        }
        File.AppendAllText(ProofPath(job), "{\"mutatingOwnedDocument\":");

        var timing = CleanupTimingJournal.Read(_directory, job, out var closed)!;
        Assert.False(timing["ownershipProofReadable"]!.GetValue<bool>());
        Assert.Equal(artifact, Assert.Single(closed));
        Assert.Equal("document:closed", Assert.Single(timing["mutatingOwnedDocuments"]!.AsArray())!.GetValue<string>());
    }

    private string ProofPath(JobId job) => Path.Combine(_directory, job.Value + "-owned-proof.json");

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string PathFor(JobId job) => Path.Combine(_directory, job.Value + "-cleanup-timings.json");
}
