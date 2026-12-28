using SwAgent.Core.Journal;
using SwAgent.Host.Jobs;
using SwAgent.Host.Journal;
using SwAgent.Host.Tests.Support;
using SwAgent.Host.Verification;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>SPEC/12 "CommandInProgress in reads": where the verified and the observed read hold the flag.</summary>
public sealed partial class CheckedActRecheckTests
{
    [Fact]
    public Task A_verified_read_holds_the_flag_over_its_own_looks_and_not_over_the_script() => OnSta(() =>
    {
        using var act = new ActHarness("live-edit", bystanders: 2, events: true);
        var (flag, job) = ReadJob(act);
        using var scope = job;
        List<bool> looks = [], script = [];
        var running = false;
        act.Part.Reading = _ => (running ? script : looks).Add(act.App.CommandInProgress);

        var outcome = new VerifiedReadExecutor(act.App, CallerContext.Windows, TestContext.Current.CancellationToken)
            .Execute([act.Part.Path], _ =>
            {
                running = true;
                using (JobCommandScope.Reads()) // a read section reached from inside the script holds nothing
                    script.Add(act.App.CommandInProgress);
                running = false;
                return null;
            });

        Assert.Empty(outcome.Findings);
        Assert.Equal([false], script);
        Assert.NotEmpty(looks);
        Assert.All(looks, held => Assert.True(held));
        Assert.False(act.App.CommandInProgress);
        Assert.True(flag.Slices >= 2, "One section before the script and one after it.");
    });

    [Fact]
    public Task An_observed_read_holds_the_flag_over_its_snapshots_and_not_over_the_script() => OnSta(() =>
    {
        using var act = new ActHarness("live-edit", events: true);
        var (flag, job) = ReadJob(act);
        using var scope = job;
        var runtime = new JobKitRuntime(() => act.App, CallerContext.Windows,
            _ => throw new NotSupportedException(), TestContext.Current.CancellationToken);
        bool? script = null;

        var outcome = new ObservedReadExecutor(runtime, () => [], _ => { }).Execute([act.Part.Path], _ =>
        {
            using (JobCommandScope.Reads())
                script = act.App.CommandInProgress;
            return null;
        }, () => { }, _ => { });

        Assert.Null(outcome.Error);
        Assert.False(script);
        Assert.Equal(2, flag.Slices);
        Assert.False(act.App.CommandInProgress);
    });

    private static (ReadJobFlag Flag, JobCommandScope Job) ReadJob(ActHarness act)
    {
        var settings = new SldWorksSettings(act.App);
        var journal = WorkerJournal.Open(new JournalStore(Path.Combine(Directory.CreateTempSubdirectory("swagent-readflag-").FullName,
            "journal.json")), 42, DateTimeOffset.UnixEpoch, (_, _) => true, new TestLog(), TimeProvider.System, swMajor: 34);
        var flag = new ReadJobFlag(settings, journal, () => false, TimeProvider.System);
        return (flag, JobCommandScope.BeginRead(settings, journal, flag));
    }
}
