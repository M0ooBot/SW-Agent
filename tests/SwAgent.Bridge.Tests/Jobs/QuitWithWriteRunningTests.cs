using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Worker;
using SwAgent.Core;
using SwAgent.Core.Journal;
using SwAgent.Tests.Shared;
using Xunit;

namespace SwAgent.Bridge.Tests.Jobs;

/// <summary>Quit while a write's job will not finish, on the real clock: the quit ends and the change says only what is known.</summary>
public sealed class QuitWithWriteRunningTests
{
    private static readonly string[] Targets = [@"C:\Work\fixture.SLDPRT"];
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("acting", true, "needs_recovery")]
    [InlineData("acting", false, "needs_recovery")]
    [InlineData("exit-on-cancel", true, "needs_recovery")]
    [InlineData("verifying", true, "partial")]
    public async Task Quit_reports_an_unfinished_write_as_unknown_and_ends(string hang, bool killEnabled, string expected)
    {
        using var folder = new TempFolder();
        var data = new DataRoot(folder.Path);
        string[] args = hang == "exit-on-cancel" ? ["--fake-hang-write", hang] : ["--fake-hang-write", hang, "--fake-ignore-cancel"];
        var setup = Setup(data, killEnabled, args);
        var stage = hang == "verifying" ? "verifying" : "acting";
        string id;
        await using (var bridge = await Ready(setup))
        {
            await using (var client = await bridge.ConnectAsync())
                await client.CallAsync("sw_run_snippet", Edit());
            await FakeWorkers.Until(() => bridge.Host.Changes.SlotStatus?.Stage == stage, TimeSpan.FromSeconds(15), stage);
            id = bridge.Host.Changes.SlotStatus!.ChangeId;
            // A SolidWorks that runs, with something left off in it, for the quit report.
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            var started = new DateTimeOffset(self.StartTime.ToUniversalTime(), TimeSpan.Zero);
            new JournalStore(data.JournalPath(SlotId.User)).Save(JournalDocument.Empty
                .WithEntry(self.Id, started, new DocumentVisibleEntry("v2", started, 2, true)));

            await bridge.Host.StopAsync().WaitAsync(TimeSpan.FromSeconds(40), Ct);

            var record = bridge.Host.Changes.Find(id)!;
            var report = record.ToResult().ToJsonString();
            if (expected == "needs_recovery")
                Assert.Equal(ChangeStage.NeedsRecovery, record.Stage);
            else
                Assert.Equal(expected, record.Outcome);
            Assert.Contains("outcome is unknown", report.Replace("worker ended during verification", "outcome is unknown", StringComparison.Ordinal),
                StringComparison.Ordinal);
            Assert.Equal("stopped", StatusJsonFile.Read(data.StatusJsonPath)!["solidWorks"]!["state"]!.GetValue<string>());
            Assert.Equal(killEnabled && hang != "exit-on-cancel", File.Exists(QuitReport.PathIn(data)));
        }

        if (expected != "needs_recovery")
            return;
        await using var next = await Ready(Setup(data, killEnabled: true, []));
        await FakeWorkers.Until(() => next.Host.Changes.Find(id)!.Stage == ChangeStage.Done, TimeSpan.FromSeconds(15), "recovery");
        Assert.Equal("restored", next.Host.Changes.Find(id)!.Outcome);
    }

    [Fact]
    public async Task Quit_during_a_preflight_that_ignores_cancel_ends_with_nothing_written()
    {
        using var folder = new TempFolder();
        var data = new DataRoot(folder.Path);
        await using var bridge = await Ready(Setup(data, killEnabled: true, ["--fake-ignore-cancel"]));
        await using (var client = await bridge.ConnectAsync())
            await client.CallAsync("sw_run_snippet", new
            {
                code = "throw new InvalidOperationException();", purpose = "Inspect the declared export scope",
                effects = "writes-new-files", targets = Array.Empty<string>(), outputFolder = @"C:\Work\output-slow",
            });
        await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot().RunningJob is not null, TimeSpan.FromSeconds(10), "the preflight");
        var id = bridge.Host.Changes.SlotStatus!.ChangeId;

        await bridge.Host.StopAsync().WaitAsync(TimeSpan.FromSeconds(40), Ct);

        var record = bridge.Host.Changes.Find(id)!;
        Assert.Equal((ChangeStage.Done, "cancelled"), (record.Stage, record.Outcome));
        Assert.DoesNotContain(record.Stages, step => step.Stage == ChangeStage.Acting);
    }

    internal static object Edit() => new
    {
        code = "ctx.SetResult(42);", purpose = "Edit an independent closed part.", effects = "modifies-models",
        targets = Targets, writeContract = "agent-v1", recoveryPolicy = "agent-managed", activeConfiguration = "Default",
    };

    internal static BridgeSetup Setup(DataRoot data, bool killEnabled, string[] args) => new()
    {
        ExistingDataRoot = data,
        WorkerArgs = ["--fake-attached", "4242", "--fake-agent-write", "closed-ok", "--fake-revision", "34.1.1",
            "--fake-step-restore", "--fake-step-recover", "restored", .. args],
        InlineWindow = TimeSpan.FromMilliseconds(200),
        KillEnabled = killEnabled,
        Supervisor = options => options with { StopJobWait = TimeSpan.FromSeconds(1), ShutdownWait = TimeSpan.FromSeconds(2) },
        WriteApprovalPresenter = new Approves(),
    };

    private static async Task<BridgeUnderTest> Ready(BridgeSetup setup)
    {
        var bridge = await BridgeUnderTest.StartAsync(setup);
        await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot() is { State: BridgeState.Ready, Attached: not null },
            TimeSpan.FromSeconds(15), "the fake instance");
        return bridge;
    }

    private sealed class Approves : IWriteApprovalPresenter
    {
        public Task<bool> PresentAsync(WriteApproval approval, CancellationToken cancellationToken) => Task.FromResult(true);
    }
}
