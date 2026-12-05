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
        using var journal = new CleanupTimingJournal(_root.FullName, job, 90_000, staged: true);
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
        using var journal = new CleanupTimingJournal(_root.FullName, job, 90_000, staged: true);
        using var release = new CancellationTokenSource();
        using var guard = new OwnedStageGuard(job, clock, journal, _ => release.Cancel(), default, release.Token);

        var error = Assert.Throws<CleanupStageInterrupted>(() => guard.Start("backup", "artifact:test"));

        Assert.True(error.InputWasReleased);
        Assert.Equal(ErrorCode.UserBusy, error.Error.Code);
        var row = Assert.Single(CleanupTimingJournal.Read(_root.FullName, job, out _)!["guardStages"]!.AsArray())!;
        Assert.Null(row["allowanceMs"]);
        Assert.Null(row["milliseconds"]);
    }

    public void Dispose() => _root.Delete(recursive: true);
}
