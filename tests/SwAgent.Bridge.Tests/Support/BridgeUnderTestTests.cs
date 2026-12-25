using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using SwAgent.Bridge.Jobs;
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
}
