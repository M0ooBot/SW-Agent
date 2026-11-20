using System.Collections.Concurrent;
using SwAgent.Bridge.Tests.Support;
using Xunit;

namespace SwAgent.Bridge.Tests.Mcp;

public sealed class HiddenOpenFindingsTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Finished_job_reports_findings_to_the_client_and_tray(bool polled, bool fails)
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InlineWindow = TimeSpan.FromMilliseconds(polled ? 200 : 15000),
            WorkerArgs = ["--fake-attached", "4242"],
        });
        var notices = new ConcurrentQueue<string>();
        bridge.Host.Notice += notices.Enqueue;
        await using var client = await bridge.ConnectAsync();

        var file = $@"C:\Work\finding-{(polled ? "poll" : "inline")}-{(fails ? "error" : "ok")}.SLDPRT";
        var (result, isError) = await client.CallAsync("sw_feature_tree", new { file });
        if (polled)
        {
            Assert.True(result["pending"]!.GetValue<bool>());
            var id = result["id"]!.GetValue<string>();
            do
            {
                (result, isError) = await client.CallAsync("sw_change", new { id, waitSeconds = 5 });
            }
            while (result["pending"] is not null);
        }
        else
        {
            Assert.Null(result["pending"]);
        }

        Assert.Equal(fails, isError);
        Assert.Equal(!fails, result["ok"]!.GetValue<bool>());
        var finding = Assert.Single(result["findings"]!.AsArray())!;
        Assert.Equal("shownForUser", finding["kind"]!.GetValue<string>());
        await FakeWorkers.Until(() => notices.Any(line => line == "outside.SLDPRT: Shown in SolidWorks."),
            TimeSpan.FromSeconds(5), "the tray notice");
        Assert.Single(notices, line => line == "outside.SLDPRT: Shown in SolidWorks.");
    }
}
