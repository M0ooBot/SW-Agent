using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tests.Jobs;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Bridge.Tests.Support;

/// <summary>The test bridge itself: a failing test must still end.</summary>
public sealed class BridgeUnderTestTests
{
    [Fact]
    public async Task Disposing_ends_with_a_job_that_ignores_cancel_and_a_fake_clock_nobody_advances()
    {
        var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            WorkerArgs = ["--fake-ignore-cancel"],
            Time = new FakeTimeProvider(DateTimeOffset.UtcNow),
            KillEnabled = true,
        });
        var supervisor = bridge.Host.Supervisor;
        await FakeWorkers.Until(() => supervisor.Snapshot().State == SwAgent.Bridge.Worker.BridgeState.Ready,
            TimeSpan.FromSeconds(10), "the worker");
        bridge.Host.UserSlot.Scheduler.Submit(new JobRequest("s1", "sw_query", JobKind.Query,
            JsonElement.Parse("""{"code":"holdoff"}"""), CallerInfo.Windows, new JobDeadlines(600_000, 600_000), JobResultReader.Client));
        await FakeWorkers.Until(() => supervisor.Snapshot().HoldOffDeadline is not null, TimeSpan.FromSeconds(10), "the held job");

        await bridge.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(90), TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Disposing_ends_with_a_write_whose_act_ignores_cancel(bool fakeClock)
    {
        using var folder = new TempFolder();
        var setup = QuitWithWriteRunningTests.Setup(new DataRoot(folder.Path), killEnabled: true,
            ["--fake-ignore-cancel", "--fake-hang-write", "acting"]);
        var bridge = await BridgeUnderTest.StartAsync(fakeClock ? setup with { Time = new FakeTimeProvider(DateTimeOffset.UtcNow) } : setup);
        var supervisor = bridge.Host.Supervisor;
        await FakeWorkers.Until(() => supervisor.Snapshot() is { State: SwAgent.Bridge.Worker.BridgeState.Ready, Attached: not null },
            TimeSpan.FromSeconds(15), "the fake instance");
        var client = await bridge.ConnectAsync();
        // Not awaited: under the fake clock the call's inline wait never ends.
        var call = client.CallTextAsync("sw_run_snippet", QuitWithWriteRunningTests.Edit());
        await FakeWorkers.Until(() => bridge.Host.Changes.SlotStatus?.Stage == "acting", TimeSpan.FromSeconds(15), "the act");

        await bridge.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(90), TestContext.Current.CancellationToken);

        try { await call.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken); }
#pragma warning disable CA1031 // The call ends with the bridge: an answer or a broken connection.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
        await client.DisposeAsync();
    }
}
