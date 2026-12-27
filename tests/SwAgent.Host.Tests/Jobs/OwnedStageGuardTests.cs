using System.Diagnostics;
using Microsoft.Extensions.Time.Testing;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class OwnedStageGuardTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("swagent-owned-stage-");

    [Fact]
    public async Task Start_is_durable_and_waits_for_the_matching_sequence_even_with_budget_left()
    {
        var time = new FakeTimeProvider();
        var job = JobId.New();
        var clock = new BridgeJobClock(job, 30_000, time);
        using var journal = new CleanupTimingJournal(_root.FullName, job, 90_000, staged: true, maxGuardStages: 1);
        var cancel = TestContext.Current.CancellationToken;
        var requested = new TaskCompletionSource<StageMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var guard = new OwnedStageGuard(job, clock, journal,
            message => requested.SetResult(Assert.IsType<StageMessage>(message)), cancel, default);

        var task = Task.Run(() => guard.Start("backup", "artifact:test"), cancel);
        var stage = await requested.Task.WaitAsync(TimeSpan.FromSeconds(5), cancel);
        Assert.Equal(new StageMessage(job, "artifact:test", "backup", 1), stage);
        var rows = CleanupTimingJournal.Read(_root.FullName, job, out _)!["guardStages"]!.AsArray();
        Assert.Equal("backup", Assert.Single(rows)!["stage"]!.GetValue<string>());
        Assert.Null(rows[0]!["allowanceMs"]);

        var now = time.GetUtcNow();
        clock.Apply(new JobClockMessage(job, 1, now, now.AddSeconds(30), Paused: false));
        Assert.False(task.IsCompleted);
        clock.Apply(new JobClockMessage(job, 2, now, now.AddSeconds(60), Paused: false)
        {
            StageSeq = 1,
            StageAllowanceMs = 60_000,
        });
        await task.WaitAsync(TimeSpan.FromSeconds(5), cancel);
        time.Advance(TimeSpan.FromSeconds(2));
        clock.Apply(new JobClockMessage(job, 3, time.GetUtcNow(), now.AddSeconds(30), Paused: false));
        guard.Dispose();

        var completed = Assert.Single(CleanupTimingJournal.Read(_root.FullName, job, out _)!["guardStages"]!.AsArray())!;
        Assert.Equal(60_000, completed["allowanceMs"]!.GetValue<int>());
        Assert.NotNull(completed["milliseconds"]);
        Assert.Equal(2000d, completed["computeMilliseconds"]!.GetValue<double>());
    }

    [Fact]
    public void Releasing_input_while_an_acknowledgement_is_outstanding_prevents_stage_work()
    {
        var job = JobId.New();
        var time = new FakeTimeProvider();
        var clock = new BridgeJobClock(job, 30_000, time);
        using var journal = new CleanupTimingJournal(_root.FullName, job, 90_000, staged: true, maxGuardStages: 1);
        using var release = new CancellationTokenSource();
        using var guard = new OwnedStageGuard(job, clock, journal, _ => release.Cancel(), default, release.Token);

        var error = Assert.Throws<CleanupStageInterrupted>(() => guard.Start("backup", "artifact:test"));

        Assert.True(error.InputWasReleased);
        Assert.Equal(ErrorCode.UserBusy, error.Error.Code);
        var row = Assert.Single(CleanupTimingJournal.Read(_root.FullName, job, out _)!["guardStages"]!.AsArray())!;
        Assert.Null(row["allowanceMs"]);
        Assert.Null(row["milliseconds"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Close_check_acknowledges_its_guard_before_the_timed_input_check(bool releaseInput)
    {
        const string artifact = "artifact:gear";
        var job = JobId.New();
        var time = new FakeTimeProvider();
        var clock = new BridgeJobClock(job, 30_000, time);
        using var journal = new CleanupTimingJournal(_root.FullName, job, 60_000, staged: true, maxGuardStages: 1);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var release = new CancellationTokenSource();
        StageMessage? request = null;
        using var guard = new OwnedStageGuard(job, clock, journal, message =>
        {
            request = Assert.IsType<StageMessage>(message);
            clock.Apply(StageClock(job, time.GetUtcNow(), revision: 1, paused: false));
        }, cancel.Token, release.Token);

        int? allowanceAtMarker = null;
        string? stageAtMarker = null;
        var timing = new StageTiming(started: (sequence, stage) =>
        {
            stageAtMarker = stage;
            allowanceAtMarker = CleanupTimingJournal.Read(_root.FullName, job, out _)?["guardStages"]?[0]?["allowanceMs"]?.GetValue<int>();
            (releaseInput ? release : cancel).Cancel();
        });
        var reachedCloseWork = false;

        var error = Record.Exception(() =>
        {
            using var elapsed = AgentDocuments.BeginCleanupCloseCheck(timing.At(artifact).At("beforeClose"),
                () => guard.Start("close", artifact),
                () => CleanupStageBudget.RequireAvailable(clock, () => !release.IsCancellationRequested,
                    () => release.IsCancellationRequested, cancel.Token));
            reachedCloseWork = true;
        });

        Assert.False(reachedCloseWork);
        Assert.Equal(new StageMessage(job, artifact, "close", 1), request);
        Assert.Equal(60_000, allowanceAtMarker);
        Assert.Equal(artifact + ".beforeClose.closeArtifact", stageAtMarker);
        Assert.Single(timing.Snapshot());
        if (releaseInput)
            Assert.True(Assert.IsType<CleanupStageInterrupted>(error).InputWasReleased);
        else
            Assert.IsType<OperationCanceledException>(error);
    }

    [Fact]
    public void A_paused_acknowledgement_can_resume_the_same_stage()
    {
        var job = JobId.New();
        var time = new FakeTimeProvider();
        var resumed = false;
        BridgeJobClock clock = null!;
        // The bridge's resume arrives while the guard sleeps in its refresh window, and that window's clock stands still: sent
        // from a second thread, it had to beat the one-second window on the real clock.
        clock = new BridgeJobClock(job, 30_000, time)
        {
            WaitTime = new FakeTimeProvider(),
            Sleep = (_, _) =>
            {
                Assert.False(resumed, "The guard slept again after the resume.");
                var paused = CleanupTimingJournal.Read(_root.FullName, job, out _)!["guardStages"]![0]!;
                Assert.Equal(60_000, paused["allowanceMs"]?.GetValue<int>()); // the pause was recorded before the resume
                resumed = true;
                clock.Apply(StageClock(job, time.GetUtcNow(), revision: 2, paused: false));
            },
        };
        using var journal = new CleanupTimingJournal(_root.FullName, job, 60_000, staged: true, maxGuardStages: 1);
        using var guard = new OwnedStageGuard(job, clock, journal,
            _ => clock.Apply(StageClock(job, time.GetUtcNow(), revision: 1, paused: true)),
            TestContext.Current.CancellationToken, default);

        guard.Start("backup");

        Assert.True(resumed, "the guard did not wait for the pause to end");
        var row = Assert.Single(CleanupTimingJournal.Read(_root.FullName, job, out _)!["guardStages"]!.AsArray())!;
        Assert.Equal(60_000, row["allowanceMs"]!.GetValue<int>());
    }

    [Fact]
    public void A_sustained_pause_expires_the_refresh_without_starting_stage_work()
    {
        var job = JobId.New();
        var time = new FakeTimeProvider();
        var clock = new BridgeJobClock(job, 30_000, time);
        using var journal = new CleanupTimingJournal(_root.FullName, job, 60_000, staged: true, maxGuardStages: 1);
        using var guard = new OwnedStageGuard(job, clock, journal, _ =>
            clock.Apply(StageClock(job, time.GetUtcNow(), revision: 1, paused: true)),
            TestContext.Current.CancellationToken, default);

        var elapsed = Stopwatch.StartNew();
        var error = Assert.Throws<CleanupStageInterrupted>(() => guard.Start("backup"));

        Assert.Equal(ErrorCode.UserBusy, error.Error.Code);
        Assert.True(elapsed.Elapsed >= BridgeJobClock.RefreshWindow - TimeSpan.FromMilliseconds(20));
        Assert.False(guard.CanAuditFailure);
    }

    private static JobClockMessage StageClock(JobId job, DateTimeOffset now, long revision, bool paused) =>
        new(job, revision, now, now.AddSeconds(60), paused)
        {
            StageSeq = 1,
            StageAllowanceMs = 60_000,
        };

    public void Dispose() => _root.Delete(recursive: true);
}
