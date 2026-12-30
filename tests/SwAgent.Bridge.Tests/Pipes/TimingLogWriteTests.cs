using System.Text.Json.Nodes;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Timing;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Bridge.Tests.Pipes;

public sealed class TimingLogWriteTests
{
    [Fact]
    public void A_write_line_carries_its_route_phases_and_calls_and_other_lines_stay_as_they_were()
    {
        using var folder = new TempFolder();
        var data = new DataRoot(folder.Path);
        var log = new TimingLog(data, new MemoryLog());
        var at = DateTimeOffset.UtcNow;
        var call = new MonitorCall(at, at, "s", "s", "sw_run_snippet", "ok", 10, 0);

        log.Write(call);
        log.Write(call with { Route = "unrestricted", Phases = [new("snippet", 7)], Calls = [new("ISldWorks.OpenDoc6", 2, 5)] });

        var lines = File.ReadAllLines(data.TimingLogPath(DateOnly.FromDateTime(at.LocalDateTime)))
            .Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();
        Assert.False(lines[0].ContainsKey("route") || lines[0].ContainsKey("phases") || lines[0].ContainsKey("calls"));
        Assert.Equal("unrestricted", lines[1]["route"]!.GetValue<string>());
        Assert.Equal("""[{"name":"snippet","ms":7}]""", lines[1]["phases"]!.ToJsonString());
        Assert.Equal("""[{"member":"ISldWorks.OpenDoc6","count":2,"ms":5}]""", lines[1]["calls"]!.ToJsonString());
    }
}
