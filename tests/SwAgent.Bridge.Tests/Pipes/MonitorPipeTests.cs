using System.IO.Pipes;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Timing;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using Xunit;

namespace SwAgent.Bridge.Tests.Pipes;

public sealed class MonitorPipeTests
{
    private static readonly string[] Slots = ["user", "study"];
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_read_only_pipe_identifies_two_idle_clients_and_keeps_a_pending_job_across_reconnect()
    {
        using var root = new TempFolder();
        var setup = new BridgeSetup
        {
            InlineWindow = TimeSpan.FromMilliseconds(100),
            InstallPackage = false,
            ExistingDataRoot = new DataRoot(root.Path),
        };
        string bridgeId;
        await using (var bridge = await BridgeUnderTest.StartAsync(setup))
        {
            await using var first = await bridge.ConnectAsync("first-session", clientName: "Same\u202e Client", protocolVersion: "2025-11-25");
            await using var second = await bridge.ConnectAsync("second-session", clientName: "Same\u202e Client", protocolVersion: "2025-11-25");
            await using var monitor = await ConnectAsync(bridge);
            using var reader = new StreamReader(monitor, leaveOpen: true);
            var snapshot = await ReadAsync(reader);
            bridgeId = snapshot.BridgeId;
            Assert.Equal((1, "snapshot", "subscription"), (snapshot.Schema, snapshot.Kind, snapshot.HistoryBreak));
            Assert.Equal(Slots, snapshot.State!.Slots.Select(slot => slot.Slot));
            var position = snapshot.Sequence;
            while (snapshot.State?.Sessions.Count(session => session.ClientName == "Same Client") != 2)
            {
                snapshot = await ReadAsync(reader);
                Assert.Equal(++position, snapshot.Sequence);
            }
            Assert.Equal(2, snapshot.State.Sessions.Select(session => session.Label).Distinct().Count());
            Assert.All(snapshot.State.Sessions, session => Assert.Contains("Ubuntu", session.Label, StringComparison.Ordinal));

            var (pending, error) = await first.CallAsync("test_sleep", new { seconds = 4 });
            Assert.False(error);
            Assert.True(pending["pending"]!.GetValue<bool>());
            var id = pending["id"]!.GetValue<string>();
            MonitorEnvelope message;
            do
            {
                message = await ReadAsync(reader);
                Assert.Equal(++position, message.Sequence);
            }
            while (message.Call?.JobId != id);
            Assert.Equal(("first-session", "pending", "user"), (message.Call.Session, message.Call.Outcome, message.Call.Slot));
            Assert.Null(message.Call.WorkerMs);
            await monitor.DisposeAsync();
            await using var resubscribed = await ConnectAsync(bridge);
            using var reconnectedReader = new StreamReader(resubscribed, leaveOpen: true);
            var reconnected = await ReadAsync(reconnectedReader);
            Assert.Equal((bridgeId, "subscription"), (reconnected.BridgeId, reconnected.HistoryBreak));
            Assert.Contains(reconnected.Calls!, call => call.JobId == id && call.Outcome == "pending");
            Assert.Equal(id, reconnected.State!.Slots[0].Running?.JobId);

            // sw_change also answers when the job changes stage, so wait for the job's own result first: the one sw_change below
            // then answers it, whatever the machine's load.
            Assert.True(JobId.TryParse(id, out var jobId));
            await FakeWorkers.Until(() => bridge.Host.UserSlot.Scheduler.Find(jobId)?.Result is not null,
                TimeSpan.FromSeconds(30), "the sleeping job's result");
            var (done, doneError) = await second.CallAsync("sw_change", new { id, waitSeconds = 10 });
            Assert.False(doneError, done.ToJsonString());
            Assert.Null(done["pending"]);
            _ = await first.CallAsync("sw_change", new { id });
            // The bridge records a call after it has delivered the reply (BridgeObservations.FinishCall), so the reply can reach the
            // client before its observation and timing row exist: wait for both rather than read them at once.
            var timingPath = bridge.DataRoot.TimingLogPath(DateOnly.FromDateTime(DateTime.Now));
            MonitorCall[] completed = [];
            await FakeWorkers.Until(() =>
            {
                completed = bridge.Host.Observations.Snapshot("test").Calls!.Where(call => call.JobId == id).ToArray();
                return completed.Length == 3 && File.Exists(timingPath) && TimingRows(timingPath).Any(row =>
                    row.GetProperty("jobId").GetString() == id && row.GetProperty("workerMs").ValueKind == JsonValueKind.Number);
            }, TimeSpan.FromSeconds(30), "the three calls' observations and the completion's timing row");
            var completion = Assert.Single(completed, call => call.WorkerMs is not null);
            Assert.Equal(("sw_change", "user", "second-session", "first-session"),
                (completion.Tool, completion.Slot, completion.Session, completion.JobSessionId));
            var measured = TimingRows(timingPath).Single(row =>
                row.GetProperty("jobId").GetString() == id && row.GetProperty("workerMs").ValueKind == JsonValueKind.Number);
            Assert.Equal("second-session", measured.GetProperty("session").GetString());
            Assert.Equal("first-session", measured.GetProperty("jobSessionId").GetString());
            Assert.Equal("user", measured.GetProperty("slot").GetString());
            Assert.Equal(completed[1].WorkerMs, measured.GetProperty("workerMs").GetInt64());
        }
        await using var restarted = await BridgeUnderTest.StartAsync(setup);
        await using var newConnection = await ConnectAsync(restarted);
        using var restartedReader = new StreamReader(newConnection, leaveOpen: true);
        var fresh = await ReadAsync(restartedReader);
        Assert.NotEqual(bridgeId, fresh.BridgeId);
        Assert.Empty(fresh.State!.Sessions);
        Assert.Empty(fresh.Calls!);
    }

    [Fact]
    public async Task A_stalled_pipe_does_not_delay_calls_and_gets_an_explicit_overflow_snapshot()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup { InstallPackage = false });
        await using var agent = await bridge.ConnectAsync();
        await using var monitor = await ConnectAsync(bridge);
        using var reader = new StreamReader(monitor, leaveOpen: true);
        var first = await ReadAsync(reader);
        var position = first.Sequence;
        for (var n = 0; n < BridgeObservations.Backlog * 2; n++)
        {
            var (_, isError) = await agent.CallAsync("sw_status", timeout: TimeSpan.FromSeconds(2));
            Assert.False(isError);
        }

        MonitorEnvelope message;
        do
        {
            message = await ReadAsync(reader);
            if (message.Kind != "snapshot")
                Assert.Equal(++position, message.Sequence);
        }
        while (message.Kind != "snapshot");
        Assert.Equal("overflow", message.HistoryBreak);
        Assert.True(message.Sequence > position);
        Assert.InRange(message.Calls!.Count, 1, BridgeObservations.Backlog);
        var resnapshotSequence = message.Sequence;
        _ = await agent.CallAsync("sw_status");
        Assert.Equal(resnapshotSequence + 1, (await ReadAsync(reader)).Sequence);

        // Sending bytes to the read-only endpoint closes that subscription. The MCP peer stays connected.
        await monitor.WriteAsync("not a monitor request"u8.ToArray(), Ct);
        while (await reader.ReadLineAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Ct) is not null)
        {
        }
        Assert.False((await agent.CallAsync("sw_status")).IsError);
    }

    [Fact]
    public void Turn_gaps_and_overlap_are_calculated_per_session_and_from_a_monotonic_clock()
    {
        using var root = new TempFolder();
        var time = new FakeTimeProvider();
        var observations = new BridgeObservations(time, new TimingLog(new DataRoot(root.Path), new MemoryLog()));
        var first = observations.BeginCall("first");
        time.Advance(TimeSpan.FromSeconds(20));
        var overlap = observations.BeginCall("first");
        time.Advance(TimeSpan.FromSeconds(10));
        Finish(first, "first");
        _ = observations.BeginCall("another");
        time.Advance(TimeSpan.FromSeconds(10));
        Finish(overlap, "first");
        time.Advance(TimeSpan.FromMinutes(1));
        observations.RetireSession("first");
        time.Advance(TimeSpan.FromMinutes(1));
        var same = observations.BeginCall("first");
        Finish(same, "first");
        time.Advance(TimeSpan.FromMinutes(2) + TimeSpan.FromMilliseconds(1));
        Finish(observations.BeginCall("first"), "first");
        var abandoned = observations.BeginCall("first");
        observations.AbandonCall(abandoned);
        time.Advance(TimeSpan.FromMinutes(2) + TimeSpan.FromMilliseconds(1));
        Finish(observations.BeginCall("first"), "first");
        Assert.Collection(observations.Snapshot("test").Calls!,
            call => Assert.Equal((1L, 30_000L, 0L), (call.Turn, call.TurnElapsedMs, call.EstimatedIdleMs)),
            call => Assert.Equal((1L, 40_000L, 0L), (call.Turn, call.TurnElapsedMs, call.EstimatedIdleMs)),
            call => Assert.Equal((1L, 160_000L, 120_000L), (call.Turn, call.TurnElapsedMs, call.EstimatedIdleMs)),
            call => Assert.Equal((2L, 0L, 0L), (call.Turn, call.TurnElapsedMs, call.EstimatedIdleMs)),
            call => Assert.Equal((3L, 0L, 0L), (call.Turn, call.TurnElapsedMs, call.EstimatedIdleMs)));

        void Finish(BridgeObservations.CallStart start, string session) => observations.FinishCall(start,
            new MonitorCall(start.StartedAt, time.GetUtcNow(), session, session, "sw_status", "ok", 0, 40));
    }

    // The timing log's whole rows, read beside the bridge appending to it: shared for writing, a sharing violation or a row still
    // being written read as not there yet.
    private static List<JsonElement> TimingRows(string path)
    {
        var rows = new List<JsonElement>();
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                try { rows.Add(Parse(line)); }
                catch (JsonException) { } // the row being appended
            }
        }
        catch (IOException) { }
        return rows;
    }

    private static JsonElement Parse(string line)
    {
        using var json = JsonDocument.Parse(line);
        return json.RootElement.Clone();
    }

    internal static Task<NamedPipeClientStream> ConnectAsync(BridgeUnderTest bridge) =>
        bridge.HelloAsync(new AgentHello(ClientRole.Monitor, HelloLine.ProtocolVersion, "test", Guid.NewGuid().ToString()));

    internal static async Task<MonitorEnvelope> ReadAsync(StreamReader reader)
    {
        var line = await reader.ReadLineAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.NotNull(line);
        return JsonSerializer.Deserialize(line, MonitorJsonContext.Default.MonitorEnvelope)!;
    }
}
