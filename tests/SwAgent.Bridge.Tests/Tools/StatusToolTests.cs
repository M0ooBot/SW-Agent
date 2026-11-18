using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Worker;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Bridge.Tests.Tools;

/// <summary><c>sw_status</c> from the bridge's cache (SPEC/01 §7.2).</summary>
public sealed class StatusToolTests
{
    private static readonly BridgeVersions Versions = new("0.1.0", HelloLine.ProtocolVersion, "0.0.0+abcdef0");
    private static readonly DateTimeOffset When = new(2026, 11, 18, 9, 0, 0, TimeSpan.Zero);

    private static SupervisorSnapshot Snapshot(BridgeState state, ConnectionState? connection = null, StateMessage? instance = null, StatusMessage? status = null) =>
        new(state, When, "the worker exited with code 70", null, 1234, "0.1.0", connection, instance, status);

    [Fact]
    public void An_attached_solidworks_is_described_with_its_active_document_for_the_caller()
    {
        var snapshot = Snapshot(
            BridgeState.Ready,
            ConnectionState.Attached,
            new StateMessage(ConnectionState.Attached, 4242, When, "34.0.0"),
            new StatusMessage(2, When, new ActiveDocumentInfo(@"D:\Jobs\frame.SLDASM", DocumentKind.Assembly, "Default")));
        var json = StatusTool.Answer(snapshot, null, CallerInfo.Wsl("Ubuntu"), Versions, packageLoaded: true, null).ToJson();

        Assert.Equal("SolidWorks 34.0.0 (PID 4242) attached; 2 documents open, active: /mnt/d/Jobs/frame.SLDASM.", json["summary"]!.GetValue<string>());
        Assert.Equal("assembly", json["activeDocument"]!["type"]!.GetValue<string>());
        Assert.Equal(2, json["openDocuments"]!.GetValue<int>());
        Assert.Equal(When, DateTimeOffset.Parse(json["asOf"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture));
        Assert.Null(json["problem"]); // only shown while not ready
        Assert.True(json["versions"]!["packageInstalled"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData(nameof(BridgeState.Recovering), "recovering: recovering after a stopped call")]
    [InlineData(nameof(BridgeState.NotAnswering), "starting: SolidWorks is not answering")]
    [InlineData(nameof(BridgeState.WaitingForSolidWorks), "waiting_for_solidworks: waiting for SolidWorks to respond; a SolidWorks dialog may be waiting: answer No")]
    [InlineData(nameof(BridgeState.LeftOpen), "left_open: SolidWorks was left with documents open or settings changed; restart SolidWorks")]
    [InlineData(nameof(BridgeState.StartFailed), "start_failed: worker failed to start")]
    public void A_worker_that_is_not_ready_is_reported_by_its_state(string stateName, string summary)
    {
        var state = Enum.Parse<BridgeState>(stateName);
        var json = StatusTool.Answer(Snapshot(state), null, CallerInfo.Windows, Versions, packageLoaded: false, null).ToJson();
        Assert.StartsWith(summary, json["summary"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(state.ToWire(), json["state"]!.GetValue<string>());
        Assert.Equal("the worker exited with code 70", json["problem"]!.GetValue<string>());
        Assert.Equal("windows", json["caller"]!["kind"]!.GetValue<string>());
    }

    [Fact]
    public void A_dialog_replay_holds_for_is_named()
    {
        var snapshot = Snapshot(BridgeState.WaitingForSolidWorks) with { Dialog = "SOLIDWORKS" };
        var json = StatusTool.Answer(snapshot, null, CallerInfo.Windows, Versions, packageLoaded: false, null).ToJson();
        Assert.StartsWith("waiting_for_solidworks: a SolidWorks dialog is waiting: SOLIDWORKS (since ", json["summary"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public void No_solidworks_says_to_start_it()
    {
        var json = StatusTool.Answer(Snapshot(BridgeState.Ready, ConnectionState.NoSolidWorks), null, CallerInfo.Windows, Versions, packageLoaded: true, null).ToJson();
        Assert.Contains("ask the user to start it", json["summary"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Null(json["solidWorks"]);
    }
}
