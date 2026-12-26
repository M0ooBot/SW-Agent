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
    [Theory]
    [InlineData("input-released", false, false)]
    [InlineData("cooperative-stop", true, true)]
    public void Interrupted_cleanup_names_the_actual_stage_without_claiming_an_unverified_live_state(
        string reason, bool held, bool expectedOpen)
    {
        var closed = Artifact with { ArtifactRef = "artifact:closed" };
        var pendingClose = Artifact with { ArtifactRef = "artifact:attempted", Document = Artifact.Document with { DocumentRef = "document:attempted" } };
        var evidence = new CleanupInterruptionEvidence([closed, Artifact, pendingClose]);
        evidence.ObserveOpen([Artifact.Document, pendingClose.Document]);
        evidence.VerifyClosed(closed.ArtifactRef);
        evidence.BeginClose(pendingClose.ArtifactRef);
        var digest = new string('A', 64);
        evidence.VerifyCheckpoints([new(Artifact.ArtifactRef, "checkpoint", "proof.sldprt", "checkpoint.json", digest)]);

        using var inferred = JsonDocument.Parse(evidence.Findings(Artifact.ArtifactRef + ".beforeClose.inspect", reason, held).First().Detail);
        Assert.Equal(JsonValueKind.Null, inferred.RootElement.GetProperty("stage").ValueKind);
        Assert.Equal("beforeClose.inspect", inferred.RootElement.GetProperty("lastObservedStage").GetString());

        evidence.RecordCheckedStage("beforeClose.closeArtifact");
        var findings = evidence.Findings(Artifact.ArtifactRef + ".beforeClose.inspect", reason, held).ToArray();

        Assert.Collection(findings, retained =>
        {
            Assert.Equal("cleanupInterrupted", retained.Kind);
            Assert.Equal(Artifact.ArtifactRef, retained.Path);
            using var row = JsonDocument.Parse(retained.Detail);
            var root = row.RootElement;
            Assert.Equal("beforeClose.closeArtifact", root.GetProperty("stage").GetString());
            Assert.Equal(reason, root.GetProperty("reason").GetString());
            Assert.Equal("not-closed", root.GetProperty("disposition").GetString());
            Assert.Equal(expectedOpen, root.GetProperty("liveOpenVerified").GetBoolean());
            Assert.Equal(digest, root.GetProperty("checkpoint").GetProperty("sha256").GetString());
        }, uncertain =>
        {
            using var row = JsonDocument.Parse(uncertain.Detail);
            Assert.Equal("close-unconfirmed", row.RootElement.GetProperty("disposition").GetString());
            Assert.False(row.RootElement.GetProperty("liveOpenVerified").GetBoolean());
        });
    }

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
    public void An_explicit_release_is_distinct_from_an_expired_lease_or_an_unknown_hold_loss()
    {
        var time = new FakeTimeProvider();
        var clock = new BridgeJobClock(JobId.New(), 60000, time);
        using var release = new CancellationTokenSource();
        var boundary = new CleanupStageBudget(clock, CancellationToken.None, release.Token);
        var unknown = Assert.Throws<CleanupStageInterrupted>(() => boundary.RequireAvailable(() => false, null));
        Assert.Equal(ErrorCode.UserBusy, unknown.Error.Code);
        Assert.False(unknown.InputWasReleased);

        var lostDuringHoldRead = Assert.Throws<CleanupStageInterrupted>(() => boundary.RequireAvailable(() =>
        {
            time.Advance(JobClockMessage.Lease);
            return false;
        }, null));
        Assert.Equal(ErrorCode.BridgeUnavailable, lostDuringHoldRead.Error.Code);
        Assert.False(lostDuringHoldRead.InputWasReleased);

        release.Cancel();
        var explicitRelease = Assert.Throws<CleanupStageInterrupted>(() => boundary.RequireAvailable(() => false, null));
        Assert.Equal(ErrorCode.UserBusy, explicitRelease.Error.Code);
        Assert.True(explicitRelease.InputWasReleased);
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
        var time = new FakeTimeProvider();
        var clock = new BridgeJobClock(JobId.New(), 100, time) { WaitTime = time, Sleep = (_, _) => Assert.Fail("The guard slept.") };
        var guard = new CleanupStageBudget(clock, CancellationToken.None).For(Artifact, 1000);

        Assert.Throws<CleanupBudgetStop>(() => guard("saveCopy", CleanupNativeOperation.Save));
    }

    [Fact]
    public void A_paused_clock_that_resumes_near_expiry_refuses_without_spending_the_remaining_budget()
    {
        var time = new FakeTimeProvider();
        var id = JobId.New();
        var now = time.GetUtcNow();
        var waits = 0;
        BridgeJobClock clock = null!;
        clock = new BridgeJobClock(id, 4000, time)
        {
            WaitTime = time,
            Sleep = (_, _) =>
            {
                // The sample arrives during the first sleep, and the guard must not sleep again after reading it.
                Assert.Equal(1, ++waits);
                clock.Apply(new(id, 2, now, now.AddMilliseconds(100), Paused: false));
            },
        };
        clock.Apply(new(id, 1, now, now.AddSeconds(4), Paused: true));
        var guard = new CleanupStageBudget(clock, CancellationToken.None).For(Artifact, 1000);

        Assert.Throws<CleanupBudgetStop>(() => guard("readReopenedContent", CleanupNativeOperation.Content));

        Assert.Equal(1, waits);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Native_resume_can_precede_the_adjusted_clock_by_a_scheduler_tick(bool priorPaused)
    {
        var time = new FakeTimeProvider();
        var id = JobId.New();
        var now = time.GetUtcNow();
        var tick = TimeSpan.FromMilliseconds(275);
        var waits = 0;
        BridgeJobClock clock = null!;
        clock = new BridgeJobClock(id, 4000, time)
        {
            WaitTime = time,
            Sleep = (_, timeout) =>
            {
                // The adjusted sample arrives one tick after the guard has read the old one and gone to sleep.
                Assert.Equal(1, ++waits);
                Assert.True(timeout >= tick, $"The guard would wake after {timeout}, before a sample one tick away.");
                time.Advance(tick);
                clock.Apply(new(id, 2, now, now.AddSeconds(30), Paused: false));
            },
        };
        clock.Apply(new(id, 1, now, now.AddSeconds(4), priorPaused));
        var guard = new CleanupStageBudget(clock, CancellationToken.None).For(Artifact, 1000);

        guard("readReopenedContent", CleanupNativeOperation.Content);

        Assert.Equal(1, waits);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_sleeping_guard_is_woken_by_a_new_sample_or_by_cancellation(bool cancelled)
    {
        var time = new FakeTimeProvider();
        var id = JobId.New();
        var now = time.GetUtcNow();
        using var cancel = new CancellationTokenSource();
        var waits = 0;
        var woken = false;
        Task? sender = null;
        BridgeJobClock clock = null!;
        clock = new BridgeJobClock(id, 4000, time)
        {
            WaitTime = time,
            Sleep = (gate, _) =>
            {
                Assert.Equal(1, ++waits);
                // The sender needs the gate to pulse, so it cannot do so before Monitor.Wait has released it.
                sender = Task.Run(() =>
                {
                    if (cancelled)
                        cancel.Cancel();
                    else
                        clock.Apply(new(id, 2, now, now.AddSeconds(30), Paused: false));
                }, TestContext.Current.CancellationToken);
                // The timeout only bounds a failing run; a pulse ends the wait at once.
                woken = Monitor.Wait(gate, TimeSpan.FromSeconds(30));
            },
        };
        clock.Apply(new(id, 1, now, now.AddSeconds(4), Paused: true));
        var guard = new CleanupStageBudget(clock, cancel.Token).For(Artifact, 1000);

        if (cancelled)
            Assert.ThrowsAny<OperationCanceledException>(() => guard("readReopenedContent", CleanupNativeOperation.Content));
        else
            guard("readReopenedContent", CleanupNativeOperation.Content);

        Assert.True(woken, "The sleeping guard was not woken.");
        await sender!;
    }
}
