#if DEBUG
using SwAgent.Bridge.Slots;
using SwAgent.Bridge.Tray;
using SwAgent.Bridge.Worker;
using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Bridge.Tests.Tray;

public sealed class SaveSetStopAcceptanceTests
{
    [Theory]
    [InlineData("Stop", true)]
    [InlineData("Release", false)]
    [InlineData("ForceNotification", false)]
    [InlineData("ConfirmForce", false)]
    public void CooperativeStopFixtureExcludesReleaseAndForce(string action, bool allowed) =>
        Assert.Equal(allowed, TrayIcon.AllowsSaveSetAcceptanceAction("pause-stop", action));

    [Fact]
    public void Fixed_process_attachment_does_not_require_a_runtime_pin()
    {
        // The archived SP5 run passed public attachment with pinned=false. Its subsequent
        // pin command was refused because the bridge was launched with --sw-pid.
        var target = new InstanceRef(56816, new DateTimeOffset(639319790885472060, TimeSpan.Zero));
        var other = target with { Start = target.Start.AddTicks(1) };
        const string generation = "SwAgent-worker-017bfc28cf7d41c38f46cc8fb8a17833";
        var connection = new StateMessage(ConnectionState.Attached, target.Pid, target.Start, "32.5.0");
        var snapshot = new SupervisorSnapshot(BridgeState.Ready, target.Start, null, null, 77120, null,
            connection.State, connection, null, new("8", null, CallAnswer.Run, "ready"),
            Selection: new([], AllowedOnly: [target]), WorkerGeneration: generation);

        Assert.Null(snapshot.Pinned);
        Assert.True(TrayIcon.MatchesSaveSetAttachment(snapshot, target, generation));
        Assert.False(TrayIcon.MatchesSaveSetAttachment(snapshot, other, generation));
        Assert.False(TrayIcon.MatchesSaveSetAttachment(snapshot, target, "other-worker"));
        Assert.False(TrayIcon.MatchesSaveSetAttachment(snapshot with { SelectionPending = true }, target, generation));
        Assert.False(TrayIcon.MatchesSaveSetAttachment(snapshot with { Selection = new([], AllowedOnly: [target, other]) }, target, generation));
        Assert.False(TrayIcon.MatchesSaveSetAttachment(snapshot with { Selection = new([], Pinned: target) }, target, generation));

        const string replacement = "SwAgent-worker-replacement";
        snapshot = snapshot with { WorkerGeneration = replacement, WorkerPid = 77200 };
        Assert.False(TrayIcon.MatchesSaveSetAttachment(snapshot, target, generation));
        Assert.True(TrayIcon.MatchesSaveSetAttachment(snapshot, target, replacement));
    }
}
#endif
