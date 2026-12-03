using System.Text.Json.Nodes;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Tests.Support;
using Xunit;

namespace SwAgent.Bridge.Tests.Mcp;

public sealed class ExtensionObservationTests
{
    [Fact]
    public async Task Frontend_call_and_its_worker_job_have_the_same_extension_in_monitor_status_and_timing()
    {
        using var temp = new TempFolder();
        ExtensionRoutingTests.Install(temp.Path, "service");
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            ExistingDataRoot = new(temp.Path), InstallPackage = false, InlineWindow = TimeSpan.FromMilliseconds(1500),
        });
        const string session = "private-observation-fixture";
        await using var client = await bridge.ConnectAsync(session);
        var (pending, error) = await client.CallAsync("extension_call", new { name = "echo", tool = "echo_job_cancel", args = new { } });
        Assert.False(error, pending.ToJsonString());
        var id = pending["id"]!.GetValue<string>();
        try
        {
            await FakeWorkers.Until(() =>
            {
                var observation = bridge.Host.Observations.State;
                return observation.ExtensionCalls?.Any(call => call.Id == id && call.ExtensionId == "echo" &&
                    call.Tool == "echo_job_cancel" && call.SessionLabel == AgentSession.SessionRef(session)) == true &&
                    observation.Slots.Any(slot => slot.Running?.Service?.Extension == "echo");
            }, TimeSpan.FromSeconds(12), "the attributed front end and its worker job appeared together in the monitor");
            await FakeWorkers.Until(() =>
            {
                var status = JsonNode.Parse(File.ReadAllText(bridge.DataRoot.StatusJsonPath));
                return status?["extensionCalls"]?.AsArray().Any(call => call?["id"]?.GetValue<string>() == id) == true &&
                    status["running"]?["service"]?["extension"]?.GetValue<string>() == "echo";
            }, TimeSpan.FromSeconds(10), "status.json recorded the routed call and job");
            var logs = Directory.EnumerateFiles(Path.Combine(temp.Path, "logs"), "timing-*.jsonl");
            var rows = logs.SelectMany(File.ReadAllLines).Select(row => JsonNode.Parse(row)).ToArray();
            Assert.Contains(rows, row => row?["tool"]?.GetValue<string>() == "extension_call" &&
                row["service"]?["extension"]?.GetValue<string>() == "echo" &&
                row["service"]?["initiatingSessionId"]?.GetValue<string>() == AgentSession.SessionRef(session));
        }
        finally { await client.CallAsync("sw_cancel", new { id }); }
    }
}
