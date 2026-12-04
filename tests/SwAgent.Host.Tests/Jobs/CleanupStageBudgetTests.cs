using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using SwAgent.Win32.Files;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class CleanupStageBudgetTests
{
    private static readonly AgentDocumentArtifact Artifact = new("artifact:fixture", "change",
        new("document:fixture", "", "Private", "Default", true, 1, 1, true));

    [Fact]
    public void An_insufficient_stage_leaves_the_native_read_undispatched_and_names_the_artifact()
    {
        var clock = new BridgeJobClock(JobId.New(), 4000, new FakeTimeProvider());
        var guard = new CleanupStageBudget(clock, CancellationToken.None).For(Artifact, contentMilliseconds: 1000);
        var read = false;

        var stop = Assert.Throws<CleanupBudgetStop>(() =>
            CleanupStageBudget.ReadContent(null, guard, "readReopenedContent", () => read = true));

        Assert.False(read);
        Assert.Contains("not closed", stop.Message, StringComparison.Ordinal);
        Assert.Equal(Artifact.ArtifactRef, stop.Finding().Path);
        using var detail = JsonDocument.Parse(stop.Finding().Detail);
        Assert.Equal("readReopenedContent", detail.RootElement.GetProperty("stage").GetString());
        Assert.Equal(5000, detail.RootElement.GetProperty("estimatedMilliseconds").GetDouble());
    }

    [Fact]
    public void Release_and_cancellation_take_precedence_over_the_stage_estimate()
    {
        var clock = new BridgeJobClock(JobId.New(), 1000, new FakeTimeProvider());
        using var cancel = new CancellationTokenSource();
        using var release = new CancellationTokenSource();
        var guard = new CleanupStageBudget(clock, cancel.Token, release.Token).For(Artifact, 1000, () => true);

        release.Cancel();
        var interrupted = Assert.Throws<CleanupStageInterrupted>(() => guard("saveCopy", CleanupNativeOperation.Save));
        Assert.Equal(ErrorCode.UserBusy, interrupted.Error.Code);
        cancel.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => guard("saveCopy", CleanupNativeOperation.Save));
    }

    [Fact]
    public void A_lost_lease_is_not_a_cooperative_budget_stop()
    {
        var time = new FakeTimeProvider();
        var clock = new BridgeJobClock(JobId.New(), 60000, time);
        var guard = new CleanupStageBudget(clock, CancellationToken.None).For(Artifact, 1000, () => false);

        time.Advance(JobClockMessage.Lease);
        var interrupted = Assert.Throws<CleanupStageInterrupted>(() => guard("reopen", CleanupNativeOperation.Reopen));
        Assert.Equal(ErrorCode.BridgeUnavailable, interrupted.Error.Code);
    }

    [Fact]
    public void A_later_refusal_retires_only_its_unverified_staging_and_keeps_the_completed_manifest()
    {
        var root = Directory.CreateTempSubdirectory("swagent-cleanup-stage-");
        try
        {
            using var backup = OutputDirectory.Pin(root.FullName, FileObjectIdentity.ReadDirectory(root.FullName));
            using var complete = new OwnedCleanupCheckpoint(backup, Artifact.ArtifactRef, assembly: false);
            File.WriteAllText(complete.CopyPath, "staged fixture");
            var sealedCopy = complete.SealSavedCopy();
            var checkpoint = new AgentDocumentCheckpoint(complete.Id, Artifact.Document, "manual", complete.CopyPath,
                sealedCopy.Sha256, "content", null, [], []);
            complete.Publish(checkpoint);
            var laterArtifact = Artifact with { ArtifactRef = "artifact:later" };
            using var partial = new OwnedCleanupCheckpoint(backup, laterArtifact.ArtifactRef, assembly: false);
            File.WriteAllText(partial.CopyPath, "unverified fixture");
            _ = partial.SealSavedCopy();
            var stop = new CleanupBudgetStop(laterArtifact, "readReopenedContent", TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1));

            partial.Retire(stop, copyIsClosed: () => false);
            Assert.Equal(partial.DirectoryPath, stop.IncompleteCheckpoint);
            Assert.True(File.Exists(partial.CopyPath));

            var cleanStop = new CleanupBudgetStop(laterArtifact, "readReopenedContent",
                TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1));
            partial.Retire(cleanStop, copyIsClosed: () => true);
            Assert.Null(cleanStop.IncompleteCheckpoint);
            Assert.False(Directory.Exists(partial.DirectoryPath));
            complete.RequirePublished(checkpoint);
            Assert.ThrowsAny<IOException>(() => File.WriteAllText(complete.CopyPath, "replacement"));
            Assert.ThrowsAny<IOException>(() => File.WriteAllText(complete.ManifestPath, "replacement"));
            Assert.True(File.Exists(complete.CopyPath));
            using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(complete.DirectoryPath, "checkpoint.json")));
            Assert.Equal(Artifact.ArtifactRef, manifest.RootElement.GetProperty("artifactRef").GetString());
            Assert.Equal(complete.Id, manifest.RootElement.GetProperty("checkpointId").GetString());
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void A_running_clock_near_expiry_refuses_without_waiting_past_its_unwind_reserve()
    {
        var clock = new BridgeJobClock(JobId.New(), 100, new FakeTimeProvider());
        var guard = new CleanupStageBudget(clock, CancellationToken.None).For(Artifact, 1000);
        var elapsed = Stopwatch.StartNew();

        Assert.Throws<CleanupBudgetStop>(() => guard("saveCopy", CleanupNativeOperation.Save));

        Assert.True(elapsed.Elapsed < TimeSpan.FromMilliseconds(500));
    }

    [Fact]
    public async Task A_paused_clock_that_resumes_near_expiry_refuses_without_spending_the_remaining_budget()
    {
        var time = new FakeTimeProvider();
        var id = JobId.New();
        var clock = new BridgeJobClock(id, 4000, time);
        var now = time.GetUtcNow();
        clock.Apply(new(id, 1, now, now.AddSeconds(4), Paused: true));
        var guard = new CleanupStageBudget(clock, CancellationToken.None).For(Artifact, 1000);
        var resumed = SendNearExpirySample();

        Assert.Throws<CleanupBudgetStop>(() => guard("readReopenedContent", CleanupNativeOperation.Content));
        Assert.True(Stopwatch.GetElapsedTime(await resumed) < TimeSpan.FromMilliseconds(500));

        async Task<long> SendNearExpirySample()
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50));
            var started = Stopwatch.GetTimestamp();
            clock.Apply(new(id, 2, now, now.AddMilliseconds(100), Paused: false));
            return started;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Native_resume_can_precede_the_adjusted_clock_by_a_scheduler_tick(bool priorPaused)
    {
        var time = new FakeTimeProvider();
        var id = JobId.New();
        var clock = new BridgeJobClock(id, 4000, time);
        var now = time.GetUtcNow();
        clock.Apply(new(id, 1, now, now.AddSeconds(4), priorPaused));
        var guard = new CleanupStageBudget(clock, CancellationToken.None).For(Artifact, 1000);
        var updated = SendGraceAfterOneTick();

        guard("readReopenedContent", CleanupNativeOperation.Content);

        await updated;

        async Task SendGraceAfterOneTick()
        {
            await Task.Delay(TimeSpan.FromMilliseconds(275));
            clock.Apply(new(id, 2, now, now.AddSeconds(30), Paused: false));
        }
    }
}
