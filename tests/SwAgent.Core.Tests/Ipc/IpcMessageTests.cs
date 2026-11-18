using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Core.Tests.Ipc;

/// <summary>Every pipe message round-trips, with the wire names SPEC/01 §5.1 gives.</summary>
public sealed class IpcMessageTests
{
    private static readonly JobId Job = JobId.Create(new DateTimeOffset(2026, 11, 18, 8, 0, 0, TimeSpan.Zero), new byte[10]);
    private static readonly DateTimeOffset When = new(2026, 11, 18, 9, 30, 15, 123, TimeSpan.FromHours(1));

    public static TheoryData<string, string> Messages => new()
    {
        { "ready", Json(new ReadyMessage("0.1.0", ConnectionState.Attached)) },
        { "state", Json(new StateMessage(ConnectionState.Attached, 4242, When, "34.0.0")) },
        { "state", Json(new StateMessage(ConnectionState.NoSolidWorks)) },
        { "status", Json(new StatusMessage(3, When, new ActiveDocumentInfo(@"C:\Work\a.SLDASM", DocumentKind.Assembly, "Default"))) },
        { "status", Json(new StatusMessage(0, When)) },
        { "recovery", Json(new RecoveryMessage(RecoveryStage.LeftOpen, When)) },
        { "run", Json(new RunMessage(Job, JobKind.Query, Element("""{"code":"OpenDocuments()","timeoutSeconds":30}"""), CallerInfo.Wsl("Ubuntu"), new JobDeadlines(30_000, 600_000))) },
        { "run", Json(new RunMessage(Job, JobKind.Tool, Element("""{"file":"/mnt/c/a.sldprt"}"""), CallerInfo.Windows, new JobDeadlines(30_000, 600_000), "sw_feature_tree")) },
        { "cancel", Json(new CancelMessage(Job)) },
        { "phase", Json(new PhaseMessage(Job, JobPhase.OpeningDocument)) },
        { "result", Json(ResultMessage.Success(Job, Element("""{"rows":[[1,"a"]]}"""), new JobTiming(12, 340, 5, 360))) },
        { "result", Json(ResultMessage.Success(Job, Element("[]"), JobTiming.Zero, @"C:\Users\me\AppData\Local\SwAgentData\results\x.json")) },
        { "result", Json(ResultMessage.Failure(Job, new JobError(ErrorCode.CompileError, "(1,5): error CS1002: ; expected"), JobTiming.Zero)) },
        { "shutdown", Json(new ShutdownMessage()) },
    };

    [Theory]
    [MemberData(nameof(Messages))]
    public void Message_round_trips_and_names_its_type(string type, string json)
    {
        var message = IpcSerializer.Deserialize(Encoding.UTF8.GetBytes(json));
        var again = Encoding.UTF8.GetString(IpcSerializer.Serialize(message));

        Assert.Equal(json, again);
        Assert.Equal(type, JsonNode.Parse(json)!["type"]!.GetValue<string>());
    }

    [Fact]
    public void Records_without_json_payloads_are_equal_after_a_round_trip()
    {
        IpcMessage[] messages =
        [
            new ReadyMessage("0.1.0", ConnectionState.Lost),
            new StateMessage(ConnectionState.Attached, 4242, When, "34.0.0"),
            new RecoveryMessage(RecoveryStage.Waiting, When),
            new CancelMessage(Job),
            new PhaseMessage(Job, JobPhase.Serialising),
            new ShutdownMessage(),
        ];
        foreach (var m in messages)
            Assert.Equal(m, IpcSerializer.Deserialize(IpcSerializer.Serialize(m)));
    }

    [Fact]
    public void Wire_format_matches_the_spec()
    {
        var run = JsonNode.Parse(Json(new RunMessage(
            Job, JobKind.Tool, Element("""{"file":"C:\\a.sldasm"}"""),
            CallerInfo.Wsl("Ubuntu", "/mnt"), new JobDeadlines(30_000, 600_000), "sw_references")))!;

        Assert.Equal("run", (string?)run["type"]);
        Assert.Equal(Job.Value, (string?)run["jobId"]);
        Assert.Equal("tool", (string?)run["kind"]);
        Assert.Equal("sw_references", (string?)run["tool"]);
        Assert.Equal(@"C:\a.sldasm", (string?)run["payload"]!["file"]);
        Assert.Equal("wsl", (string?)run["caller"]!["kind"]);
        Assert.Equal("Ubuntu", (string?)run["caller"]!["distro"]);
        Assert.Equal("/mnt", (string?)run["caller"]!["automount"]);
        Assert.Equal(30_000, (int?)run["deadlines"]!["computeMs"]);
        Assert.Equal(600_000, (int?)run["deadlines"]!["openMs"]);

        Assert.Equal("NoSolidWorks", (string?)JsonNode.Parse(Json(new StateMessage(ConnectionState.NoSolidWorks)))!["state"]);
        Assert.Equal("left_open", (string?)JsonNode.Parse(Json(new RecoveryMessage(RecoveryStage.LeftOpen, When)))!["stage"]);
        Assert.Equal("opening-document", (string?)JsonNode.Parse(Json(new PhaseMessage(Job, JobPhase.OpeningDocument)))!["phase"]);

        var failure = JsonNode.Parse(Json(ResultMessage.Failure(Job, new JobError(ErrorCode.SwNotRunning, "no SolidWorks"), JobTiming.Zero)))!;
        Assert.False((bool)failure["ok"]!);
        Assert.Equal("sw_not_running", (string?)failure["error"]!["code"]);
        Assert.Null(failure["value"]);
        Assert.False((bool)failure["truncated"]!);

        var truncated = ResultMessage.Success(Job, Element("[]"), JobTiming.Zero, @"C:\r.json");
        Assert.True(truncated.Truncated);
        Assert.False(ResultMessage.Success(Job, Element("[]"), JobTiming.Zero).Truncated);
    }

    [Fact]
    public void Type_may_come_after_other_properties()
    {
        var json = $$"""{"jobId":"{{Job.Value}}","type":"cancel"}""";
        var m = IpcSerializer.Deserialize(Encoding.UTF8.GetBytes(json));
        Assert.Equal(new CancelMessage(Job), m);
    }

    [Theory]
    [InlineData("""{"type":"launch"}""")]
    [InlineData("""{"kitVersion":"0.1.0","state":"Attached"}""")]
    [InlineData("""{"type":"ready","state":"Attached"}""")]
    [InlineData("""{"type":"ready","kitVersion":null,"state":"Attached"}""")]
    [InlineData("""{"type":"ready","kitVersion":"0.1.0","state":"Sleeping"}""")]
    [InlineData("""{"type":"cancel","jobId":"j_nope"}""")]
    [InlineData("""{"type":"result","jobId":"j_01ARZ3NDEKTSV4RRFFQ69G5FAV","ok":true}""")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{")]
    public void Malformed_messages_are_protocol_errors(string json) =>
        Assert.Throws<IpcProtocolException>(() => IpcSerializer.Deserialize(Encoding.UTF8.GetBytes(json)));

    [Fact]
    public void Hello_round_trips_with_the_spec_wire_names()
    {
        const string line = """{"role":"agent","protocol":1,"client":"0.1.0","sessionId":"5f0c","caller":"wsl","distro":"Ubuntu","automount":"/mnt"}""";
        var hello = IpcSerializer.DeserializeHello(Encoding.UTF8.GetBytes(line));

        Assert.Equal(new AgentHello(ClientRole.Agent, 1, "0.1.0", "5f0c", CallerPlatform.Wsl, "Ubuntu", "/mnt"), hello);
        Assert.Equal(line, Encoding.UTF8.GetString(IpcSerializer.Serialize(hello)));
        Assert.Equal(CallerInfo.Wsl("Ubuntu", "/mnt"), hello.ToCallerInfo());
    }

    [Fact]
    public void Hello_caller_must_be_complete()
    {
        Assert.Equal(CallerInfo.Windows, new AgentHello(ClientRole.Agent, 1, "0.1.0", "s", CallerPlatform.Windows).ToCallerInfo());
        Assert.Throws<ArgumentException>(() => new AgentHello(ClientRole.Agent, 1, "0.1.0", "s", CallerPlatform.Wsl).ToCallerInfo());
        Assert.Throws<ArgumentException>(() => new AgentHello(ClientRole.Hook, 1, "0.1.0", "s").ToCallerInfo());
    }

    [Fact]
    public void Hello_reply_round_trips()
    {
        Assert.Equal("""{"ok":true}""", Encoding.UTF8.GetString(IpcSerializer.Serialize(new HelloReply(true))));
        var refused = new HelloReply(false, "protocol 3 is not supported");
        Assert.Equal(refused, IpcSerializer.DeserializeHelloReply(IpcSerializer.Serialize(refused)));
    }

    private static string Json(IpcMessage message) => Encoding.UTF8.GetString(IpcSerializer.Serialize(message));

    private static JsonElement Element(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
