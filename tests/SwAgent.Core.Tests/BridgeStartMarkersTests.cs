using System.Text;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Core.Tests;

/// <summary>The start markers (SPEC/02 §11.3, §11.6), the task and quit-event names (§11.1), and the protocol-2 hello (§10.5).</summary>
public sealed class BridgeStartMarkersTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "swagent-markers-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void The_markers_live_in_the_data_root()
    {
        var dataRoot = new DataRoot(_root);
        Assert.Equal(Path.Combine(_root, "quit-by-user.json"), BridgeStartMarkers.QuitByUserPath(dataRoot));
        Assert.Equal(Path.Combine(_root, "start-failed.json"), BridgeStartMarkers.StartFailedPath(dataRoot));
    }

    [Fact]
    public void Quit_by_user_is_written_with_its_time()
    {
        var path = BridgeStartMarkers.QuitByUserPath(new DataRoot(_root));
        var at = new DateTimeOffset(2026, 11, 19, 10, 0, 0, TimeSpan.Zero);
        BridgeStartMarkers.WriteQuitByUser(path, at);
        Assert.Equal("""{"at":"2026-11-19T10:00:00.0000000+00:00"}""", File.ReadAllText(path));
        Assert.Null(BridgeStartMarkers.TryDelete(path));
        Assert.False(File.Exists(path));
        Assert.Null(BridgeStartMarkers.TryDelete(path)); // absent is fine
    }

    [Fact]
    public void A_start_failure_round_trips_and_holds_for_10_minutes()
    {
        var path = BridgeStartMarkers.StartFailedPath(new DataRoot(_root));
        Assert.Null(BridgeStartMarkers.ReadStartFailed(path));
        var at = new DateTimeOffset(2026, 11, 19, 10, 0, 0, TimeSpan.Zero);
        BridgeStartMarkers.WriteStartFailed(path, at, "SW-Agent cannot open its agent pipe: \"taken\"");
        var failure = BridgeStartMarkers.ReadStartFailed(path);
        Assert.Equal(new StartFailure(at, "SW-Agent cannot open its agent pipe: \"taken\""), failure);
        Assert.True(failure!.HoldsAt(at + TimeSpan.FromMinutes(9.9)));
        Assert.False(failure.HoldsAt(at + TimeSpan.FromMinutes(10)));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
    }

    [Fact]
    public void An_unreadable_start_failure_still_holds_from_its_write_time()
    {
        var path = BridgeStartMarkers.StartFailedPath(new DataRoot(_root));
        Directory.CreateDirectory(_root);
        File.WriteAllText(path, "{not json");
        var failure = BridgeStartMarkers.ReadStartFailed(path);
        Assert.NotNull(failure);
        Assert.True(failure.HoldsAt(DateTimeOffset.UtcNow));
        Assert.Contains("could not be read", failure.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Task_and_quit_event_names_carry_the_sid_and_the_instance()
    {
        const string sid = "S-1-5-21-1-2-3-1001";
        Assert.Equal("SwAgent-Bridge-S-1-5-21-1-2-3-1001", Endpoints.BridgeTaskName(sid));
        Assert.Equal("SwAgent-Bridge-S-1-5-21-1-2-3-1001-e2e-1", Endpoints.BridgeTaskName(sid, "e2e-1"));
        Assert.Equal(@"Local\SwAgent.Bridge.Quit.S-1-5-21-1-2-3-1001", Endpoints.BridgeQuitEventName(sid));
        Assert.Equal(@"Local\SwAgent.Bridge.Quit.S-1-5-21-1-2-3-1001-e2e-1", Endpoints.BridgeQuitEventName(sid, "e2e-1"));
        Assert.Throws<ArgumentException>(() => Endpoints.BridgeTaskName("nope"));
        Assert.Throws<ArgumentException>(() => Endpoints.BridgeQuitEventName(sid, "Bad"));
    }

    [Fact]
    public void The_hello_says_resumed_only_when_it_is()
    {
        var first = new AgentHello(ClientRole.Agent, HelloLine.ProtocolVersion, "0.1.0", "s", CallerPlatform.Windows);
        Assert.DoesNotContain("resumed", Encoding.UTF8.GetString(IpcSerializer.Serialize(first)), StringComparison.Ordinal);
        var again = first with { Resumed = true };
        Assert.Contains("\"resumed\":true", Encoding.UTF8.GetString(IpcSerializer.Serialize(again)), StringComparison.Ordinal);
        Assert.Equal(again, IpcSerializer.DeserializeHello(IpcSerializer.Serialize(again)));
        Assert.Equal(2, HelloLine.ProtocolVersion);

        // A protocol-1 shim's hello (no resumed) still reads.
        var old = IpcSerializer.DeserializeHello("""{"role":"agent","protocol":1,"client":"0.1.0","sessionId":"s","caller":"windows"}"""u8);
        Assert.Null(old.Resumed);
    }

    [Fact]
    public void The_test_role_needs_no_caller()
    {
        var hello = IpcSerializer.DeserializeHello("""{"role":"test","protocol":2,"client":"t","sessionId":"s"}"""u8);
        Assert.Equal(ClientRole.Test, hello.Role);
    }
}
