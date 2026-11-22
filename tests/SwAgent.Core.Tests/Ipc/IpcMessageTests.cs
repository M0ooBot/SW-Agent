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

    [Fact]
    public void Ready_accepts_combined_write_profiles_and_bounds_the_capability_list()
    {
        var capabilities = Enumerable.Range(0, 64).Select(index => $"write-capability-{index}").ToArray();
        capabilities[^1] = new string('a', 64);
        new ReadyMessage("0.5.0", ConnectionState.Attached, capabilities).Validate();
        Assert.Throws<IpcProtocolException>(() => new ReadyMessage("0.5.0", ConnectionState.Attached, [.. capabilities, "extra"]).Validate());
        Assert.Throws<IpcProtocolException>(() => new ReadyMessage("0.5.0", ConnectionState.Attached, [new string('a', 65)]).Validate());
        Assert.Throws<IpcProtocolException>(() => new ReadyMessage("0.5.0", ConnectionState.Attached, [""]).Validate());
    }

    public static TheoryData<string, string> Messages => new()
    {
        { "ready", Json(new ReadyMessage("0.1.0", ConnectionState.Attached)) },
        { "state", Json(new StateMessage(ConnectionState.Attached, 4242, When, "34.0.0")) },
        { "state", Json(new StateMessage(ConnectionState.NoSolidWorks)) },
        { "status", Json(new StatusMessage(3, When, new ActiveDocumentInfo(@"C:\Work\a.SLDASM", DocumentKind.Assembly, "Default"))) },
        { "status", Json(new StatusMessage(0, When)) },
        { "recovery", Json(new RecoveryMessage(RecoveryStage.LeftOpen, When)) },
        { "recovery", Json(new RecoveryMessage(RecoveryStage.Waiting, When, "SOLIDWORKS")) },
        { "recovery", Json(new RecoveryMessage(RecoveryStage.Done, When, Report: "left open, not provably SW-Agent's: C:\\a.SLDPRT")) },
        { "recovery", Json(new RecoveryMessage(RecoveryStage.LeftOpen, When, "Options", "a SolidWorks dialog stayed up", LeftOpenCause.DialogStayedUp)) },
        { "run", Json(new RunMessage(Job, JobKind.Query, Element("""{"code":"OpenDocuments()","timeoutSeconds":30}"""), CallerInfo.Wsl("Ubuntu"), new JobDeadlines(30_000, 600_000))) },
        { "run", Json(new RunMessage(Job, JobKind.Tool, Element("""{"file":"/mnt/c/a.sldprt"}"""), CallerInfo.Windows, new JobDeadlines(30_000, 600_000), "sw_feature_tree")) },
        { "cancel", Json(new CancelMessage(Job)) },
        { "holdoff.end", Json(new HoldOffEndMessage(Job)) },
        { "holdoff.state", Json(new HoldOffStateMessage(Job, "on", 45)) },
        { "holdoff.state", Json(new HoldOffStateMessage(Job, "off", 20, "release-input")) },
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
            new RecoveryMessage(RecoveryStage.Waiting, When, "Save changes?"),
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
        Assert.Null(JsonNode.Parse(Json(new RecoveryMessage(RecoveryStage.Waiting, When)))!["dialog"]);
        Assert.Equal("Save changes?", (string?)JsonNode.Parse(Json(new RecoveryMessage(RecoveryStage.Waiting, When, "Save changes?")))!["dialog"]);
        var stayedUp = JsonNode.Parse(Json(new RecoveryMessage(RecoveryStage.LeftOpen, When, "Options", Cause: LeftOpenCause.DialogStayedUp)))!;
        Assert.Equal(("dialog_stayed_up", "Options"), ((string?)stayedUp["cause"], (string?)stayedUp["dialog"]));
        Assert.Equal("unfinished", (string?)JsonNode.Parse(Json(new RecoveryMessage(RecoveryStage.LeftOpen, When, Cause: LeftOpenCause.Unfinished)))!["cause"]);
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

    [Fact]
    public void Ok_result_may_carry_a_json_null_value()
    {
        var json = $$"""{"type":"result","jobId":"{{Job.Value}}","ok":true,"timing":{"compileMs":0,"runMs":0,"serialiseMs":0,"totalMs":0},"value":null,"truncated":false}""";
        var result = Assert.IsType<ResultMessage>(IpcSerializer.Deserialize(Encoding.UTF8.GetBytes(json)));
        Assert.Equal(JsonValueKind.Null, result.Value!.Value.ValueKind);
        Assert.Equal(json, Encoding.UTF8.GetString(IpcSerializer.Serialize(result)));
    }

    public static TheoryData<string, string> InvalidMessages => new()
    {
        { "integer enum", """{"type":"state","state":7}""" },
        { "integer enum in range", """{"type":"state","state":0}""" },
        { "numeric string enum", """{"type":"state","state":"1"}""" },
        { "integer error code", Result("""false,"error":{"code":99,"message":"x"}""") },
        { "unknown error code", Result("""false,"error":{"code":"sw_exploded","message":"x"}""") },
        { "ok without value", Result("true") },
        { "ok with error", Result("""true,"value":1,"error":{"code":"timeout","message":"x"}""") },
        { "failure without error", Result("false") },
        { "failure with value", Result("""false,"value":1,"error":{"code":"timeout","message":"x"}""") },
        { "failure with empty message", Result("""false,"error":{"code":"timeout","message":" "}""") },
        { "truncated without path", Result("""true,"value":[],"truncated":true""") },
        { "path without truncated", Result("""true,"value":[],"fullResultPath":"C:\\r.json" """) },
        { "negative timing", WithJob("""{"type":"result","jobId":"JOBID","ok":true,"value":1,"timing":{"compileMs":-1,"runMs":0,"serialiseMs":0,"totalMs":0}}""") },
        { "wsl caller without distro", Run("""{"kind":"wsl"}""", "\"tool\":\"sw_status\"") },
        { "integer caller kind", Run("""{"kind":1,"distro":"Ubuntu"}""", "\"tool\":\"sw_status\"") },
        { "relative automount", Run("""{"kind":"wsl","distro":"Ubuntu","automount":"mnt"}""", "\"tool\":\"sw_status\"") },
        { "tool job without tool", Run("""{"kind":"windows"}""", "\"x\":0") },
        { "query job with tool", RunQuery("\"tool\":\"sw_status\"") },
        { "payload not an object", WithJob("""{"type":"run","jobId":"JOBID","kind":"query","payload":[],"caller":{"kind":"windows"},"deadlines":{"computeMs":1,"openMs":1}}""") },
        { "zero deadline", WithJob("""{"type":"run","jobId":"JOBID","kind":"query","payload":{},"caller":{"kind":"windows"},"deadlines":{"computeMs":0,"openMs":1}}""") },
        { "attached without pid", """{"type":"state","state":"Attached"}""" },
        { "no solidworks with a pid", """{"type":"state","state":"NoSolidWorks","swPid":42}""" },
        { "truncated failure", Result("""false,"error":{"code":"timeout","message":"x"},"truncated":true,"fullResultPath":"C:\\r.json" """) },
        { "negative open documents", """{"type":"status","openDocuments":-1,"asOf":"2026-11-18T08:00:00Z"}""" },
        { "integer phase", WithJob("""{"type":"phase","jobId":"JOBID","phase":2}""") },
        { "empty kit version", """{"type":"ready","kitVersion":"","state":"Attached"}""" },
        { "a dialog outside the waiting stage", """{"type":"recovery","stage":"replaying","since":"2026-11-18T08:00:00Z","dialog":"SOLIDWORKS"}""" },
        { "a report before recovery ends", """{"type":"recovery","stage":"waiting","since":"2026-11-18T08:00:00Z","report":"x"}""" },
        { "a cause outside left_open", """{"type":"recovery","stage":"done","since":"2026-11-18T08:00:00Z","cause":"unfinished"}""" },
        { "an unknown cause", """{"type":"recovery","stage":"left_open","since":"2026-11-18T08:00:00Z","cause":"bored"}""" },
        { "a dialog with left_open unfinished", """{"type":"recovery","stage":"left_open","since":"2026-11-18T08:00:00Z","dialog":"SOLIDWORKS","cause":"unfinished"}""" },
    };

    [Theory]
    [MemberData(nameof(InvalidMessages))]
    public void Invalid_messages_are_protocol_errors(string why, string json)
    {
        var ex = Assert.Throws<IpcProtocolException>(() => IpcSerializer.Deserialize(Encoding.UTF8.GetBytes(json)));
        Assert.False(string.IsNullOrEmpty(ex.Message), why);
    }

    [Fact]
    public void Invalid_messages_are_not_sent()
    {
        Assert.Throws<IpcProtocolException>(() => IpcSerializer.Serialize(new StateMessage((ConnectionState)7)));
        Assert.Throws<IpcProtocolException>(() => IpcSerializer.Serialize(new ResultMessage(Job, true, JobTiming.Zero)));
        Assert.Throws<IpcProtocolException>(() => IpcSerializer.Serialize(ResultMessage.Failure(Job, new JobError((ErrorCode)99, "x"), JobTiming.Zero)));
        Assert.Throws<IpcProtocolException>(() => IpcSerializer.Serialize(new CancelMessage(default)));
        Assert.Throws<IpcProtocolException>(() => IpcSerializer.Serialize(
            new RunMessage(Job, JobKind.Query, Element("{}"), new CallerInfo(CallerPlatform.Wsl), new JobDeadlines(1, 1))));
    }

    [Theory]
    [InlineData("""{"role":5,"protocol":1,"client":"0.1.0","sessionId":"s","caller":"windows"}""")]
    [InlineData("""{"role":"agent","protocol":1,"client":"0.1.0","sessionId":"s","caller":2}""")]
    [InlineData("""{"role":"agent","protocol":1,"client":"0.1.0","sessionId":"s"}""")]
    [InlineData("""{"role":"agent","protocol":1,"client":"0.1.0","sessionId":"s","caller":"wsl"}""")]
    [InlineData("""{"role":"agent","protocol":1,"client":"0.1.0","sessionId":"s","caller":"windows","distro":"Ubuntu"}""")]
    [InlineData("""{"role":"agent","protocol":0,"client":"0.1.0","sessionId":"s","caller":"windows"}""")]
    [InlineData("""{"role":"agent","protocol":1,"client":"0.1.0","sessionId":"","caller":"windows"}""")]
    public void Invalid_hellos_are_protocol_errors(string json) =>
        Assert.Throws<IpcProtocolException>(() => IpcSerializer.DeserializeHello(Encoding.UTF8.GetBytes(json)));

    [Theory]
    [InlineData("""{"ok":false}""")]
    [InlineData("""{"ok":true,"reason":"why"}""")]
    [InlineData("""{"ok":1}""")]
    public void Invalid_hello_replies_are_protocol_errors(string json) =>
        Assert.Throws<IpcProtocolException>(() => IpcSerializer.DeserializeHelloReply(Encoding.UTF8.GetBytes(json)));

    private static string WithJob(string json) => json.Replace("JOBID", Job.Value, StringComparison.Ordinal);

    private static string Result(string okAndRest) =>
        WithJob("""{"type":"result","jobId":"JOBID","timing":{"compileMs":0,"runMs":0,"serialiseMs":0,"totalMs":0},"ok":OKREST}""")
            .Replace("OKREST", okAndRest, StringComparison.Ordinal);

    private static string Run(string caller, string extra) =>
        WithJob("""{"type":"run","jobId":"JOBID","kind":"tool","payload":{},"caller":CALLER,"deadlines":{"computeMs":1,"openMs":1},EXTRA}""")
            .Replace("CALLER", caller, StringComparison.Ordinal)
            .Replace("EXTRA", extra, StringComparison.Ordinal);

    private static string RunQuery(string extra) =>
        WithJob("""{"type":"run","jobId":"JOBID","kind":"query","payload":{},"caller":{"kind":"windows"},"deadlines":{"computeMs":1,"openMs":1},EXTRA}""")
            .Replace("EXTRA", extra, StringComparison.Ordinal);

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
