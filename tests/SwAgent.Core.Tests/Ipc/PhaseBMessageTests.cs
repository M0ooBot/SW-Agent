using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Core.Tests.Ipc;

/// <summary>The messages SPEC/02 §4.1 adds and changes: wire names, round trips, and what each refuses.</summary>
public sealed class PhaseBMessageTests
{
    private static readonly JobId Job = JobId.Create(new DateTimeOffset(2026, 11, 18, 8, 0, 0, TimeSpan.Zero), new byte[10]);
    private static readonly DateTimeOffset When = new(2026, 11, 19, 9, 30, 15, 123, TimeSpan.Zero);
    private static readonly InstanceRef First = new(4242, When.AddHours(-1));
    private static readonly InstanceRef Second = new(4343, When.AddHours(-2));

    public static TheoryData<string, IpcMessage> Messages => new()
    {
        { "heartbeat", new HeartbeatMessage(Job) },
        { "heartbeat", new HeartbeatMessage(Job, When) },
        { "progress", new ProgressMessage(Job, "still opening the document (6 s so far)") },
        { "instances", new InstancesMessage([], When) },
        {
            "instances", new InstancesMessage(
                [
                    new InstanceInfo(4242, InRot: true, Usable: true, First.Start, "34.1.0.53", "34.1.0", StartupDone: true, Title: "SOLIDWORKS Premium 2026"),
                    new InstanceInfo(4343, InRot: false, Usable: false, Reason: "elevation-mismatch", Certain: false),
                    new InstanceInfo(4444, InRot: false, Usable: false, Reason: "not-registered", Certain: true, WasRegistered: true),
                ],
                When)
        },
        { "selection", SelectionMessage.None },
        { "selection", new SelectionMessage([Second], First, [First, Second]) { Seq = 7 } },
        { "status", new StatusMessage(2, When, PrivateBytes: 1_600_000_000, ScriptsLoaded: 3) },
        { "selectionResult", new SelectionResultMessage(true) },
        { "selectionResult", new SelectionResultMessage(true, Attached: First) { Seq = 7 } },
        { "selectionResult", new SelectionResultMessage(false, "SolidWorks PID 4242 still has journal entries", First) { Seq = 8 } },
    };

    [Theory]
    [MemberData(nameof(Messages))]
    public void Message_round_trips_and_names_its_type(string type, IpcMessage message)
    {
        var json = Encoding.UTF8.GetString(IpcSerializer.Serialize(message));
        var again = IpcSerializer.Deserialize(Encoding.UTF8.GetBytes(json));

        Assert.Equal(type, JsonNode.Parse(json)!["type"]!.GetValue<string>());
        Assert.Equal(json, Encoding.UTF8.GetString(IpcSerializer.Serialize(again)));
    }

    [Fact]
    public void Absent_facts_are_left_out_on_the_wire()
    {
        var json = JsonNode.Parse(IpcSerializer.Serialize(new InstancesMessage([new InstanceInfo(7, InRot: false, Usable: false, Reason: "still starting")], When)))!;
        var item = json["list"]![0]!.AsObject();
        Assert.Equal(["pid", "inRot", "usable", "reason"], item.Select(p => p.Key));
        Assert.Null(JsonNode.Parse(IpcSerializer.Serialize(new HeartbeatMessage(Job)))!["inComCallSince"]);
        Assert.Equal(["type", "seq", "applied"], JsonNode.Parse(IpcSerializer.Serialize(new SelectionResultMessage(true)))!.AsObject().Select(p => p.Key));
    }

    [Theory]
    [InlineData("""{"type":"heartbeat"}""")]
    [InlineData("""{"type":"progress","jobId":"j_01ARYZ6S410000000000000000","line":""}""")]
    [InlineData("""{"type":"progress","jobId":"j_01ARYZ6S410000000000000000","line":"two\nlines"}""")]
    [InlineData("""{"type":"instances","asOf":"2026-11-19T09:30:15Z"}""")]
    [InlineData("""{"type":"instances","list":[{"pid":0,"inRot":true,"usable":true}],"asOf":"2026-11-19T09:30:15Z"}""")]
    [InlineData("""{"type":"instances","list":[{"pid":1,"inRot":true,"usable":false}],"asOf":"2026-11-19T09:30:15Z"}""")]
    [InlineData("""{"type":"instances","list":[{"pid":1,"inRot":true,"usable":true,"reason":"x"}],"asOf":"2026-11-19T09:30:15Z"}""")]
    [InlineData("""{"type":"instances","list":[{"pid":1,"inRot":true,"usable":true},{"pid":1,"inRot":true,"usable":true}],"asOf":"2026-11-19T09:30:15Z"}""")]
    [InlineData("""{"type":"instances","list":[{"pid":1,"inRot":true,"usable":true,"certain":true}],"asOf":"2026-11-19T09:30:15Z"}""")]
    [InlineData("""{"type":"instances","list":[{"pid":1,"inRot":true,"usable":false,"reason":"did not answer","wasRegistered":true}],"asOf":"2026-11-19T09:30:15Z"}""")]
    [InlineData("""{"type":"instances","list":[{"pid":1,"inRot":false,"usable":true,"wasRegistered":true}],"asOf":"2026-11-19T09:30:15Z"}""")]
    [InlineData("""{"type":"selection","seq":1}""")]
    [InlineData("""{"type":"selection","excluded":[]}""")]
    [InlineData("""{"type":"selection","seq":-1,"excluded":[]}""")]
    [InlineData("""{"type":"selection","seq":1,"excluded":[{"pid":-1,"start":"2026-11-19T09:30:15Z"}]}""")]
    [InlineData("""{"type":"selection","seq":1,"excluded":[{"pid":5,"start":"2026-11-19T09:30:15Z"}],"pinned":{"pid":5,"start":"2026-11-19T09:30:15Z"}}""")]
    [InlineData("""{"type":"status","openDocuments":0,"asOf":"2026-11-19T09:30:15Z","privateBytes":-1}""")]
    [InlineData("""{"type":"selectionResult","seq":1}""")]
    [InlineData("""{"type":"selectionResult","applied":true}""")]
    [InlineData("""{"type":"selectionResult","seq":-1,"applied":true}""")]
    [InlineData("""{"type":"selectionResult","seq":1,"applied":false}""")]
    [InlineData("""{"type":"selectionResult","seq":1,"applied":true,"reason":"x"}""")]
    [InlineData("""{"type":"selectionResult","seq":1,"applied":false,"reason":" "}""")]
    [InlineData("""{"type":"selectionResult","seq":1,"applied":true,"attached":{"pid":0,"start":"2026-11-19T09:30:15Z"}}""")]
    [InlineData("""{"type":"run","jobId":"j_01ARYZ6S410000000000000000","kind":"test","payload":{},"caller":{"kind":"windows"},"deadlines":{"computeMs":1,"openMs":1}}""")]
    [InlineData("""{"type":"run","jobId":"j_01ARYZ6S410000000000000000","kind":"test","payload":{"what":"busyCall"},"caller":{"kind":"windows"},"deadlines":{"computeMs":1,"openMs":1},"tool":"x"}""")]
    public void Invalid_messages_are_refused(string json) =>
        Assert.Throws<IpcProtocolException>(() => IpcSerializer.Deserialize(Encoding.UTF8.GetBytes(json)));

    [Fact]
    public void A_test_job_runs_as_run_kind_test_with_what_in_its_payload()
    {
        var run = new RunMessage(Job, JobKind.Test, JsonSerializer.SerializeToElement(new { what = "messageBox", args = new { text = "hi" } }), CallerInfo.Windows, new JobDeadlines(30_000, 600_000));
        var json = JsonNode.Parse(IpcSerializer.Serialize(run))!;
        Assert.Equal("test", json["kind"]!.GetValue<string>());
        Assert.Equal(JobKind.Test, ((RunMessage)IpcSerializer.Deserialize(Encoding.UTF8.GetBytes(json.ToJsonString()))).Kind);
    }

    [Fact]
    public void The_selection_goes_on_the_command_line_as_the_same_object_without_its_type()
    {
        var selection = new SelectionMessage([Second], First, [First]) { Seq = 3 };
        var text = selection.ToCommandLine();

        Assert.Null(JsonNode.Parse(text)!["type"]);
        var back = SelectionMessage.FromCommandLine(text);
        Assert.Equal(3, back.Seq);
        Assert.Equal(First, back.Pinned);
        Assert.Equal([Second], back.Excluded);
        Assert.Equal([First], back.AllowedOnly);
        Assert.Equal("""{"seq":0,"excluded":[]}""", SelectionMessage.None.ToCommandLine());
        Assert.Empty(SelectionMessage.FromCommandLine("""{"seq":0,"excluded":[],"allowedOnly":[]}""").AllowedOnly!);
        Assert.Throws<IpcProtocolException>(() => SelectionMessage.FromCommandLine("{}"));
        Assert.Throws<IpcProtocolException>(() => SelectionMessage.FromCommandLine("""{"excluded":[]}""")); // seq is required
        Assert.Throws<IpcProtocolException>(() => SelectionMessage.FromCommandLine("null"));
        Assert.Throws<IpcProtocolException>(() => SelectionMessage.FromCommandLine("""{"seq":0,"excluded":[{"pid":5,"start":"2026-11-19T09:30:15Z"}],"pinned":{"pid":5,"start":"2026-11-19T09:30:15Z"}}"""));
    }

    [Fact]
    public void Worker_switches_are_named_as_the_spec_says()
    {
        Assert.Equal("--slot", WorkerSwitches.Slot);
        Assert.Equal("--selection", WorkerSwitches.Selection);
    }
}
