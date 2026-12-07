using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Slots;
using SwAgent.Bridge.Status;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Worker;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;
using SwAgent.Tests.Shared;
using Xunit;

namespace SwAgent.Bridge.Tests.Status;

/// <summary>status.json (SPEC/02 §12.2): its contents, at most every 250 ms, the retry while a reader holds it, the last write at Quit.</summary>
public sealed class StatusFileTests : IDisposable
{
    private static readonly DateTimeOffset When = new(2026, 11, 19, 9, 0, 0, TimeSpan.Zero);
    private readonly TempFolder _temp = new();
    private readonly MemoryLog _log = new();
    private SupervisorSnapshot _slot = Snapshot(BridgeState.Ready);
    private Job? _running;

    private string StatusPath => new DataRoot(_temp.Path).StatusJsonPath;

    public void Dispose() => _temp.Dispose();

    private static SupervisorSnapshot Snapshot(BridgeState state, InstanceRef? pinned = null) =>
        new(state, When, null, null, 77, "0.1.0", ConnectionState.Attached, new StateMessage(ConnectionState.Attached, 4242, When, "34.0.0"),
            new StatusMessage(3, When, new ActiveDocumentInfo(@"C:\Work\part.SLDPRT", DocumentKind.Part, "Default")),
            SlotAnswer.For(new SlotSituation(state, ConnectionState.Attached, ConnectionState.Attached)),
            Selection: pinned is null ? SelectionMessage.None : new SelectionMessage([], pinned));

    private volatile bool _viewThrows;

    private StatusView View() => _viewThrows
        ? throw new InvalidOperationException("the view broke")
        : new("0.1.0+test", 1234, When, _slot, _running, 2, When.AddSeconds(5)) { KnowledgeVersion = "2.0.0", KnowledgePending = "2.1.0" };

    // The file as a reader sees it: one being replaced this moment (the move, a sharing violation) is read again.
    private JsonElement Read()
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var json = JsonDocument.Parse(File.ReadAllBytes(StatusPath));
                return json.RootElement.Clone();
            }
            catch (Exception ex) when (StatusJsonFile.IsBeingReplaced(ex) && attempt < 100)
            {
                Thread.Sleep(20);
            }
        }
    }

    // Opens the file as a reader that blocks the next move. File.Exists turns true at the rename, while the writer's move may
    // still hold the file with delete access for a moment; opening without delete sharing then fails, so it is tried again.
    private FileStream HoldWithoutDeleteSharing()
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return new FileStream(StatusPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            catch (Exception ex) when (StatusJsonFile.IsBeingReplaced(ex) && attempt < 100)
            {
                Thread.Sleep(20);
            }
        }
    }

    [Fact]
    public void An_idle_bridge_refreshes_its_stamp_and_stopped_status_stays_stopped()
    {
        var time = new FakeTimeProvider(When);
        using var writer = new StatusFile(StatusPath, View, _log, time);
        writer.Changed();
        time.Advance(TimeSpan.Zero);
        Assert.Equal(When, Read().GetProperty("asOf").GetDateTimeOffset());
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.True(Read().GetProperty("asOf").GetDateTimeOffset() > When);
        writer.WriteStopped();
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal("stopped", Read().GetProperty("solidWorks").GetProperty("state").GetString());
        Assert.Equal(When.AddSeconds(10), Read().GetProperty("asOf").GetDateTimeOffset());
    }

    [Fact]
    public void The_contents_are_the_specs_with_windows_paths()
    {
        var job = new Job(JobId.New(), new JobRequest("s1", "sw_query", JobKind.Query, JsonDocument.Parse("{}").RootElement.Clone(), CallerInfo.Windows, new JobDeadlines(1, 1), JobResultReader.Client), When);
        job.MarkDispatched(When);
        _running = job;
        _slot = Snapshot(BridgeState.Ready, new InstanceRef(4242, When));

        var json = StatusFile.Build(View(), When.AddSeconds(9));

        Assert.Equal(1, json["schema"]!.GetValue<int>());
        Assert.Equal(1234, json["bridge"]!["pid"]!.GetValue<int>());
        Assert.Equal("0.1.0+test", json["bridge"]!["version"]!.GetValue<string>());
        var solidWorks = json["solidWorks"]!;
        Assert.Equal(("ready", "attached", 4242, "34.0.0", true, false), (
            solidWorks["state"]!.GetValue<string>(), solidWorks["connection"]!.GetValue<string>(), solidWorks["pid"]!.GetValue<int>(),
            solidWorks["revision"]!.GetValue<string>(), solidWorks["pinned"]!.GetValue<bool>(), solidWorks["notResponding"]!.GetValue<bool>()));
        Assert.Null(solidWorks["dialog"]);
        Assert.Equal(@"C:\Work\part.SLDPRT", json["activeDocument"]!["path"]!.GetValue<string>());
        Assert.Equal(3, json["openDocuments"]!.GetValue<int>());
        Assert.Equal((job.Id.Value, "sw_query", "running", AgentSession.SessionRef("s1")), (json["running"]!["id"]!.GetValue<string>(), json["running"]!["tool"]!.GetValue<string>(),
            json["running"]!["stage"]!.GetValue<string>(), json["running"]!["session"]!.GetValue<string>()));
        Assert.Null(json["pendingConfirmation"]);
        Assert.Null(json["currentWrite"]);
        Assert.Equal(0L, json["flags"]!.GetValue<long>());
        Assert.Equal(2, json["sessions"]!["agent"]!.GetValue<int>());
        Assert.Equal(("2.0.0", "2.1.0"), (json["knowledge"]!["version"]!.GetValue<string>(), json["knowledge"]!["pending"]!.GetValue<string>())); // SPEC/03 §17
        Assert.Equal(When.AddSeconds(5), DateTimeOffset.Parse(json["lastCallAt"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task Changes_are_written_at_most_every_250_ms_and_the_last_of_a_burst_always()
    {
        var time = new FakeTimeProvider(When);
        using var file = new StatusFile(StatusPath, View, _log, time);

        file.Changed();
        time.Advance(TimeSpan.Zero);
        await WaitForFileAsync();
        Assert.Equal("ready", Read().GetProperty("solidWorks").GetProperty("state").GetString());

        _slot = Snapshot(BridgeState.Recycling);
        file.Changed();
        time.Advance(TimeSpan.FromMilliseconds(100));
        Assert.Equal("ready", Read().GetProperty("solidWorks").GetProperty("state").GetString()); // not yet: 250 ms apart
        _slot = Snapshot(BridgeState.Starting);
        file.Changed();
        time.Advance(TimeSpan.FromMilliseconds(200));
        await FakeWorkers.Until(() => Read().GetProperty("solidWorks").GetProperty("state").GetString() == "starting", TimeSpan.FromSeconds(10), "the last change of the burst");
    }

    [Fact]
    public async Task A_reader_holding_the_file_delays_the_write_which_is_retried_until_it_lands()
    {
        using var file = new StatusFile(StatusPath, View, _log, TimeProvider.System);
        file.Changed();
        await WaitForFileAsync();

        _slot = Snapshot(BridgeState.Recovering);
        using (HoldWithoutDeleteSharing()) // a reader without delete sharing: the move fails
        {
            file.Changed();
            await FakeWorkers.Until(() => _log.Has("status.writeFailed"), TimeSpan.FromSeconds(10), "the blocked write");
            _slot = Snapshot(BridgeState.Starting); // a newer state supersedes the blocked one
            file.Changed();
            await Task.Delay(300, TestContext.Current.CancellationToken);
        }
        await FakeWorkers.Until(() => Read().GetProperty("solidWorks").GetProperty("state").GetString() == "starting", TimeSpan.FromSeconds(10), "the retried write");
    }

    [Fact]
    public async Task At_quit_the_last_state_says_stopped_and_nothing_follows()
    {
        using var file = new StatusFile(StatusPath, View, _log, TimeProvider.System);
        file.Changed();
        await WaitForFileAsync();

        file.WriteStopped();
        file.Changed();
        await Task.Delay(400, TestContext.Current.CancellationToken);

        var json = Read();
        Assert.Equal("stopped", json.GetProperty("solidWorks").GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("running").ValueKind);
        Assert.Equal(1234, json.GetProperty("bridge").GetProperty("pid").GetInt32()); // readers check this process is alive
    }

    [Fact]
    public async Task A_view_that_throws_is_logged_never_escapes_the_timer_and_never_hangs_quit()
    {
        var time = new FakeTimeProvider(When);
        using var file = new StatusFile(StatusPath, View, _log, time);

        _viewThrows = true;
        file.Changed();
        time.Advance(TimeSpan.Zero); // the timer's callback runs here: an escaping exception would throw out of Advance
        Assert.Contains(_log.Lines, l => l.StartsWith("status.writeFailed", StringComparison.Ordinal) && l.Contains("the view broke", StringComparison.Ordinal));
        Assert.False(File.Exists(StatusPath));

        _viewThrows = false;
        file.Changed(); // the next change writes
        time.Advance(StatusFile.MinInterval);
        await WaitForFileAsync();
        Assert.Equal("ready", Read().GetProperty("solidWorks").GetProperty("state").GetString());

        _viewThrows = true;
        var quit = Task.Run(file.WriteStopped, TestContext.Current.CancellationToken); // no write is left marked under way
        await quit.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal("ready", Read().GetProperty("solidWorks").GetProperty("state").GetString());
    }

    private Task WaitForFileAsync() => FakeWorkers.Until(() => File.Exists(StatusPath), TimeSpan.FromSeconds(10), "status.json");
}
