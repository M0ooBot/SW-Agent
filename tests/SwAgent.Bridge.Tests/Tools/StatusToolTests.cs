using SwAgent.Bridge.Knowledge;
using SwAgent.Bridge.Slots;
using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Watchdog;
using SwAgent.Bridge.Worker;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Bridge.Tests.Tools;

/// <summary><c>sw_status</c> from the bridge's cache (SPEC/01 §7.2).</summary>
public sealed class StatusToolTests
{
    private static readonly BridgeVersions Versions = new("0.1.0", HelloLine.ProtocolVersion);
    private static readonly KnowledgeStatus Knowledge = KnowledgeStatus.None with { Current = "2.0.0" };
    private static readonly KnowledgeStatus NoKnowledge = KnowledgeStatus.None;
    private static readonly DateTimeOffset When = new(2026, 11, 18, 9, 0, 0, TimeSpan.Zero);

    private static SupervisorSnapshot Snapshot(BridgeState state, ConnectionState? connection = null, StateMessage? instance = null, StatusMessage? status = null,
        string? dialog = null, SelectionMessage? selection = null, InstancesMessage? instances = null, InstanceRef? pinWait = null, SeenDialog? held = null) =>
        new(state, When, "the worker exited with code 70", null, 1234, "0.1.0", connection, instance, status,
            SlotAnswer.For(new SlotSituation(state, connection, connection, dialog is null ? null : new SeenDialog(0, dialog, null, When), PinWaitingFor: pinWait, HeldDialog: held)),
            dialog, null, selection, pinWait, instances);

    [Fact]
    public void An_attached_solidworks_is_described_with_its_active_document_for_the_caller()
    {
        var snapshot = Snapshot(
            BridgeState.Ready,
            ConnectionState.Attached,
            new StateMessage(ConnectionState.Attached, 4242, When, "34.0.0"),
            new StatusMessage(2, When, new ActiveDocumentInfo(@"D:\Jobs\frame.SLDASM", DocumentKind.Assembly, "Default")));
        var json = StatusTool.Answer(snapshot, null, CallerInfo.Wsl("Ubuntu"), Versions, Knowledge, null).ToJson();

        Assert.Equal("SolidWorks 34.0.0 (PID 4242) attached; 2 documents open, active: /mnt/d/Jobs/frame.SLDASM.", json["summary"]!.GetValue<string>());
        Assert.Equal("assembly", json["activeDocument"]!["type"]!.GetValue<string>());
        Assert.Equal(2, json["openDocuments"]!.GetValue<int>());
        Assert.Equal(When, DateTimeOffset.Parse(json["asOf"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture));
        Assert.Null(json["problem"]); // only shown while not ready
        Assert.True(json["versions"]!["packageInstalled"]!.GetValue<bool>());
        Assert.Equal("attached", json["connection"]!.GetValue<string>()); // SPEC/02 §5.1's wire name
        Assert.False(json["pinned"]!.GetValue<bool>());
        Assert.Null(json["waitingFor"]);
        Assert.Null(json["instances"]); // only with detail "full"
    }

    [Fact]
    public void A_pin_waiting_for_its_instance_says_so_and_why()
    {
        var pin = new InstanceRef(5151, When);
        var instances = new InstancesMessage([new InstanceInfo(5151, InRot: true, Usable: false, When, "34.1.0.53", Reason: "still starting")], When);
        var snapshot = Snapshot(BridgeState.Ready, ConnectionState.NoSolidWorks, selection: new SelectionMessage([], pin), instances: instances, pinWait: pin);

        var json = StatusTool.Answer(snapshot, null, CallerInfo.Windows, Versions, Knowledge, null).ToJson();

        Assert.True(json["pinned"]!.GetValue<bool>());
        Assert.Equal(5151, json["waitingFor"]!["pid"]!.GetValue<int>());
        Assert.Equal("still starting", json["waitingFor"]!["reason"]!.GetValue<string>());
        Assert.Equal("no_solidworks", json["connection"]!.GetValue<string>());
        Assert.Equal("Pinned: waiting for the pinned SolidWorks (PID 5151) to finish starting.", json["summary"]!.GetValue<string>());
    }

    [Fact]
    public void A_solidworks_that_withdrew_its_registration_and_still_runs_is_no_longer_registered_not_never()
    {
        // SPEC/02 §9.3: the scan saw 8181 registered, then without its moniker past the closing wait; 7171 it never saw registered.
        var instances = new InstancesMessage(
        [
            new InstanceInfo(4242, InRot: true, Usable: true, When, "34.1.0.53", "34.0.0", StartupDone: true),
            new InstanceInfo(7171, InRot: false, Usable: false, When, "34.1.0.53", Reason: "not-registered", Certain: true),
            new InstanceInfo(8181, InRot: false, Usable: false, When, "34.1.0.53", Reason: "not-registered", Certain: true, WasRegistered: true),
        ], When);
        instances.Validate();
        var snapshot = Snapshot(BridgeState.Ready, ConnectionState.Attached, new StateMessage(ConnectionState.Attached, 4242, When, "34.0.0"), instances: instances);

        var summary = StatusTool.Answer(snapshot, null, CallerInfo.Windows, Versions, Knowledge, null, new StatusExtras(1, BridgeElevated: false, Full: false)).ToJson()["summary"]!.GetValue<string>();

        Assert.Contains(" SolidWorks PID 7171 runs but never registered for automation (still starting, or broken).", summary, StringComparison.Ordinal);
        Assert.Contains(" SolidWorks PID 8181 runs but is no longer registered for automation", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("8181 runs but never", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("7171 runs but is no longer", summary, StringComparison.Ordinal);
    }

    [Fact]
    public void Elevation_sessions_and_with_full_detail_the_instances_are_reported()
    {
        var instances = new InstancesMessage(
        [
            new InstanceInfo(4242, InRot: true, Usable: true, When, "34.1.0.53", "34.0.0", StartupDone: true, Title: "SOLIDWORKS Premium 2026"),
            new InstanceInfo(6161, InRot: false, Usable: false, When, "34.1.0.53", Reason: "elevation-mismatch", Certain: true),
        ], When);
        var snapshot = Snapshot(BridgeState.Ready, ConnectionState.Attached, new StateMessage(ConnectionState.Attached, 4242, When, "34.0.0"), instances: instances);

        var summary = StatusTool.Answer(snapshot, null, CallerInfo.Windows, Versions, Knowledge, null, new StatusExtras(2, BridgeElevated: false, Full: false)).ToJson();
        var full = StatusTool.Answer(snapshot, null, CallerInfo.Windows, Versions, Knowledge, null, new StatusExtras(2, BridgeElevated: true, Full: true)).ToJson();

        Assert.Equal(2, summary["sessions"]!.GetValue<int>());
        var unreachable = Assert.Single(summary["elevation"]!["unreachable"]!.AsArray())!;
        Assert.Equal((6161, "elevation-mismatch", true), (unreachable["pid"]!.GetValue<int>(), unreachable["reason"]!.GetValue<string>(), unreachable["certain"]!.GetValue<bool>()));
        Assert.Contains(" SolidWorks PID 6161 runs at a different elevation than SW-Agent (one as administrator): restart SolidWorks normally.", summary["summary"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Null(summary["instances"]);
        Assert.True(full["elevation"]!["bridge"]!.GetValue<bool>());
        Assert.Contains("running as administrator", full["summary"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal([4242, 6161], full["instances"]!.AsArray().Select(i => i!["pid"]!.GetValue<int>()));
    }

    [Fact]
    public void Recycling_is_a_state_of_its_own()
    {
        var json = StatusTool.Answer(Snapshot(BridgeState.Recycling, ConnectionState.Attached), null, CallerInfo.Windows, Versions, Knowledge, null).ToJson();
        Assert.Equal("recycling", json["state"]!.GetValue<string>());
        Assert.StartsWith("recycling: the SolidWorks worker is restarting", json["summary"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("attached", json["connection"]!.GetValue<string>()); // as last known
    }

    [Theory]
    [InlineData(nameof(BridgeState.Recovering), "recovering: recovering after a stopped call")]
    [InlineData(nameof(BridgeState.NotAnswering), "starting: SolidWorks is not answering")]
    [InlineData(nameof(BridgeState.WaitingForSolidWorks), "waiting_for_solidworks: waiting for SolidWorks to respond")]
    [InlineData(nameof(BridgeState.LeftOpen), "left_open: SolidWorks was left with documents open or settings changed; restart SolidWorks")]
    [InlineData(nameof(BridgeState.StartFailed), "start_failed: worker failed to start")]
    public void A_worker_that_is_not_ready_is_reported_by_its_state(string stateName, string summary)
    {
        var state = Enum.Parse<BridgeState>(stateName);
        var json = StatusTool.Answer(Snapshot(state), null, CallerInfo.Windows, Versions, NoKnowledge, null).ToJson();
        Assert.StartsWith(summary, json["summary"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(state.ToWire(), json["state"]!.GetValue<string>());
        Assert.Equal("the worker exited with code 70", json["problem"]!.GetValue<string>());
        Assert.Equal("windows", json["caller"]!["kind"]!.GetValue<string>());
    }

    [Fact]
    public void A_dialog_replay_holds_for_is_named()
    {
        var snapshot = Snapshot(BridgeState.WaitingForSolidWorks, dialog: "SOLIDWORKS");
        var json = StatusTool.Answer(snapshot, null, CallerInfo.Windows, Versions, NoKnowledge, null).ToJson();
        Assert.StartsWith("waiting_for_solidworks: a SolidWorks dialog is waiting: “SOLIDWORKS” (since ", json["summary"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("modal_dialog", json["connection"]!.GetValue<string>());
        Assert.Equal("SOLIDWORKS", json["dialog"]!["title"]!.GetValue<string>());
    }

    [Fact]
    public void A_dialog_holding_the_running_call_is_modal_dialog_with_its_title_text_and_since()
    {
        var held = new SeenDialog(0x1234, "SOLIDWORKS", "Rebuild errors occurred.", When.AddSeconds(-7));
        var snapshot = Snapshot(BridgeState.Ready, ConnectionState.Attached, new StateMessage(ConnectionState.Attached, 4242, When, "34.0.0"), held: held);

        var json = StatusTool.Answer(snapshot, null, CallerInfo.Windows, Versions, Knowledge, null).ToJson();

        Assert.Equal("modal_dialog", json["connection"]!.GetValue<string>());
        Assert.Equal(("SOLIDWORKS", "Rebuild errors occurred."), (json["dialog"]!["title"]!.GetValue<string>(), json["dialog"]!["text"]!.GetValue<string>()));
        Assert.Equal(held.Since, DateTimeOffset.Parse(json["dialog"]!["since"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture));
        Assert.Null(json["userDialog"]);
        Assert.Equal("SolidWorks dialog waiting: “SOLIDWORKS” (“Rebuild errors occurred.”); SW-Agent's running call waits for the user's answer: tell the user.", json["summary"]!.GetValue<string>());
    }

    [Fact]
    public void A_dialog_the_user_opened_and_a_hung_window_are_reported_and_change_nothing_else()
    {
        var snapshot = Snapshot(BridgeState.Ready, ConnectionState.Attached, new StateMessage(ConnectionState.Attached, 4242, When, "34.0.0")) with { UserDialog = new SeenDialog(0x2001, "System Options - General", null, When), NotResponding = true };

        var json = StatusTool.Answer(snapshot, null, CallerInfo.Windows, Versions, Knowledge, null).ToJson();

        Assert.Equal("attached", json["connection"]!.GetValue<string>());
        Assert.Null(json["dialog"]);
        Assert.Equal("System Options - General", json["userDialog"]!["title"]!.GetValue<string>());
        Assert.True(json["notResponding"]!.GetValue<bool>());
        var summary = json["summary"]!.GetValue<string>();
        Assert.Contains("The user has a SolidWorks dialog open (“System Options - General”)", summary, StringComparison.Ordinal);
        Assert.Contains("main window is not responding", summary, StringComparison.Ordinal);
    }

    [Fact]
    public void Health_is_ok_with_no_warnings_until_something_is_seen()
    {
        var json = StatusTool.Answer(Snapshot(BridgeState.Ready, ConnectionState.NoSolidWorks), null, CallerInfo.Windows, Versions, Knowledge, null).ToJson();
        Assert.Equal("ok", json["health"]!["state"]!.GetValue<string>());
        Assert.Null(json["health"]!["pid"]);
        Assert.Empty(json["health"]!["warnings"]!.AsArray());
    }

    [Fact]
    public void A_dialog_that_says_solidworks_is_unusable_is_not_called_harmless()
    {
        const string text = "One of the components of this assembly is in rollback state. The assembly is inaccessible now.";
        var dialog = new SeenDialog(0x2001, "SOLIDWORKS", text, When);
        var history = new HealthHistory();
        history.Attach(new InstanceRef(4242, When), When);
        history.Observe(new WatchdogReport(dialog, false, When, 4242));
        var snapshot = Snapshot(BridgeState.Ready, ConnectionState.Attached, new StateMessage(ConnectionState.Attached, 4242, When, "32.5.0"))
            with { UserDialog = dialog, Health = history.Report(When.AddSeconds(5)) };

        var json = StatusTool.Answer(snapshot, null, CallerInfo.Windows, Versions, Knowledge, null).ToJson();

        Assert.Equal(("SOLIDWORKS", text), (json["userDialog"]!["title"]!.GetValue<string>(), json["userDialog"]!["text"]!.GetValue<string>()));
        Assert.Equal(When, DateTimeOffset.Parse(json["userDialog"]!["since"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture));
        var summary = json["summary"]!.GetValue<string>();
        Assert.Contains($"SolidWorks shows “SOLIDWORKS” (“{text}”): a component of the open assembly is locked in rollback state", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("reads of open documents go on", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("Health:", summary, StringComparison.Ordinal); // said once, by the dialog
        Assert.Equal("restart_recommended", json["health"]!["state"]!.GetValue<string>());
        var warning = Assert.Single(json["health"]!["warnings"]!.AsArray())!;
        Assert.Equal(("dialog", "assembly-rollback-lock", 4242), (warning["kind"]!.GetValue<string>(), warning["pattern"]!.GetValue<string>(), warning["pid"]!.GetValue<int>()));
        Assert.Null(warning["until"]); // only hangs carry their end
    }

    [Fact]
    public void The_summary_speaks_of_health_only_for_the_attached_solidworks()
    {
        var history = new HealthHistory();
        var instance = new InstanceRef(4242, When);
        history.RecordFault(instance, When.AddMinutes(1), "j_1");
        var attached = new StateMessage(ConnectionState.Attached, 4242, When, "34.0.0");

        var faulted = StatusTool.Answer(Snapshot(BridgeState.Ready, ConnectionState.Attached, attached) with { Health = history.Report(When.AddMinutes(2)) },
            null, CallerInfo.Windows, Versions, Knowledge, null).ToJson();
        Assert.Contains("Health: restart recommended: SolidWorks failed inside a call of SW-Agent job j_1", faulted["summary"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(4242, faulted["health"]!["pid"]!.GetValue<int>());
        Assert.True(faulted["health"]!["attached"]!.GetValue<bool>());

        // The history is about a SolidWorks no longer attached (it exited): the field says so, the summary does not.
        var gone = StatusTool.Answer(Snapshot(BridgeState.Ready, ConnectionState.NoSolidWorks) with { Health = history.Report(When.AddMinutes(2)) },
            null, CallerInfo.Windows, Versions, Knowledge, null).ToJson();
        Assert.DoesNotContain("Health:", gone["summary"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("restart_recommended", gone["health"]!["state"]!.GetValue<string>());
        Assert.False(gone["health"]!["attached"]!.GetValue<bool>()); // agents must not ask for a restart of a closed SolidWorks
    }

    [Fact]
    public void Hang_windows_are_counted_with_the_last_one_and_an_ongoing_one_runs_to_now()
    {
        var history = new HealthHistory();
        history.Attach(new InstanceRef(4242, When), When);
        history.Observe(new WatchdogReport(null, true, When, 4242));
        history.Observe(new WatchdogReport(null, false, When.AddSeconds(6), 4242));
        history.Observe(new WatchdogReport(null, true, When.AddMinutes(1), 4242));
        var snapshot = Snapshot(BridgeState.Ready, ConnectionState.Attached, new StateMessage(ConnectionState.Attached, 4242, When, "34.0.0"))
            with { Health = history.Report(When.AddMinutes(1).AddSeconds(12)), NotResponding = true };

        var json = StatusTool.Answer(snapshot, null, CallerInfo.Windows, Versions, Knowledge, null).ToJson();

        Assert.Equal("warning", json["health"]!["state"]!.GetValue<string>());
        var hangs = json["health"]!["warnings"]!.AsArray();
        Assert.Equal((6L, false), (hangs[0]!["seconds"]!.GetValue<long>(), hangs[0]!["ongoing"]!.GetValue<bool>()));
        Assert.Equal((12L, true), (hangs[1]!["seconds"]!.GetValue<long>(), hangs[1]!["ongoing"]!.GetValue<bool>()));
        Assert.Null(hangs[1]!["until"]);
        Assert.Contains("Health: SolidWorks stopped responding 2 times lately (last at 2026-11-18T09:01:00.0000000+00:00, still, for 12 s so far).",
            json["summary"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public void No_solidworks_says_to_start_it()
    {
        var json = StatusTool.Answer(Snapshot(BridgeState.Ready, ConnectionState.NoSolidWorks), null, CallerInfo.Windows, Versions, Knowledge, null).ToJson();
        Assert.Contains("ask the user to start it", json["summary"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Null(json["solidWorks"]);
    }

    [Fact]
    public void The_package_version_is_the_live_one_and_a_pending_update_is_said()
    {
        var snapshot = Snapshot(BridgeState.Ready, ConnectionState.NoSolidWorks);
        var when = new DateTimeOffset(2026, 11, 19, 8, 0, 0, TimeSpan.Zero);
        var knowledge = new KnowledgeStatus("2.0.0", "1.9.0", "2.1.0", null, when, "2.1.0 waits for review", "1.9.0");

        var json = StatusTool.Answer(snapshot, null, CallerInfo.Windows, Versions, knowledge, null).ToJson();
        var full = StatusTool.Answer(snapshot, null, CallerInfo.Windows, Versions, knowledge, null, new StatusExtras(0, false, Full: true)).ToJson();

        Assert.Equal("2.0.0", json["versions"]!["package"]!.GetValue<string>());
        Assert.True(json["versions"]!["packageInstalled"]!.GetValue<bool>());
        Assert.Contains("Knowledge update 2.1.0 waiting for review", json["summary"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Null(json["knowledge"]); // only with detail "full"
        var state = full["knowledge"]!;
        Assert.Equal(("2.0.0", "1.9.0", "2.1.0", "2.1.0 waits for review"), (state["current"]!.GetValue<string>(), state["previous"]!.GetValue<string>(),
            state["pending"]!.GetValue<string>(), state["lastOutcome"]!.GetValue<string>()));
        Assert.Equal(when, DateTimeOffset.Parse(state["lastCheck"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture));

        var none = StatusTool.Answer(snapshot, null, CallerInfo.Windows, Versions, NoKnowledge, null).ToJson();
        Assert.Null(none["versions"]!["package"]);
        Assert.False(none["versions"]!["packageInstalled"]!.GetValue<bool>());
        Assert.DoesNotContain("Knowledge update", none["summary"]!.GetValue<string>(), StringComparison.Ordinal);
    }
}
