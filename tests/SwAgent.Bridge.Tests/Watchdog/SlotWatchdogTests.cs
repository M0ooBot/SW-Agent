using Microsoft.Extensions.Time.Testing;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Watchdog;
using SwAgent.Core;
using Xunit;

namespace SwAgent.Bridge.Tests.Watchdog;

/// <summary>A slot's watchdog on recorded window snapshots (SPEC/02 §5.2, §16): the dialog rule, its title and text, the hung frame, what it watches.</summary>
public sealed class SlotWatchdogTests
{
    private const int Pid = 4242;
    private static readonly DateTimeOffset Started = new(2026, 11, 18, 8, 0, 0, TimeSpan.Zero);
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 19, 10, 0, 0, TimeSpan.Zero));
    private readonly FakeWindows _windows = new();
    private readonly MemoryLog _log = new();
    private readonly List<WatchdogReport> _changes = [];
    private WatchTarget? _target = new(Pid, Started, Fast: true);

    private SlotWatchdog Watchdog(DialogReader? reader = null)
    {
        var watchdog = new SlotWatchdog(SlotId.User, () => _target, _windows, reader, _time, _log);
        watchdog.Changed += _changes.Add;
        return watchdog;
    }

    [Fact]
    public void A_box_over_the_frame_is_seen_with_its_title_and_since_kept_while_it_stays()
    {
        using var watchdog = Watchdog();
        _windows.Frame(Pid);
        Assert.Null(watchdog.Poll().Dialog);
        Assert.Equal(Pid, Assert.Single(_changes).Pid); // now watching that SolidWorks
        _changes.Clear();
        watchdog.Poll();
        Assert.Empty(_changes); // nothing changed

        _windows.Dialog(Pid, "SOLIDWORKS");
        var seen = watchdog.Poll().Dialog!;
        Assert.Equal((FakeWindows.DialogOf(Pid), "SOLIDWORKS", (string?)null, _time.GetUtcNow()), (seen.Hwnd, seen.Title, seen.Text, seen.Since));
        Assert.True(_log.Has("watchdog.dialog"));

        _time.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(seen.Since, watchdog.Poll().Dialog!.Since);
        Assert.Single(_changes); // the same dialog again is no change

        _windows.Close(Pid);
        Assert.Null(watchdog.Poll().Dialog);
        Assert.Equal(2, _changes.Count);
        Assert.True(_log.Has("watchdog.dialogClosed"));
    }

    [Fact]
    public void A_box_with_no_caption_is_named_by_its_class()
    {
        using var watchdog = Watchdog();
        _windows.Dialog(Pid, "");
        Assert.Equal("#32770", watchdog.Poll().Dialog!.Title);
    }

    [Fact]
    public void Another_processs_box_and_a_modeless_window_are_not_its_dialogs()
    {
        using var watchdog = Watchdog();
        _windows.Dialog(Pid + 1, "Another program's box");
        Assert.Null(watchdog.Poll().Dialog);
    }

    [Fact]
    public void A_hung_frame_is_reported()
    {
        using var watchdog = Watchdog();
        _windows.Frame(Pid);
        _windows.Hang(Pid, true);
        Assert.True(watchdog.Poll().Hung);
        Assert.True(_log.Has("watchdog.hung"));
        _windows.Hang(Pid, false);
        Assert.False(watchdog.Poll().Hung);
        Assert.True(_log.Has("watchdog.responding"));
    }

    [Fact]
    public void The_hung_test_looks_at_the_frame_not_at_the_right_click_menu_above_it()
    {
        // SolidWorks' right-click menu is an unowned, shown, topmost window of its own (spike 4): first in Z order, owning
        // nothing, on a thread that answers. The frame owns its panes.
        using var watchdog = Watchdog();
        var frame = FakeWindows.FrameOf(Pid);
        _windows.Set(
        [
            new(0x9100, Pid, 0, 0x9100, true, true, false, "Afx:0000000140000000:20803"),
            new(0x9000, Pid, frame, frame, true, true, false, "swDockingPaneMiniWnd"),
            new(frame, Pid, 0, frame, true, true, false, "Afx:0000000140000000:8"),
        ]);
        _windows.Hang(Pid, true);
        Assert.True(watchdog.Poll().Hung);
        Assert.Equal(frame, SlotWatchdog.MainFrame(_windows.TopLevel(), Pid, null));
    }

    [Fact]
    public void While_a_dialog_is_up_the_frame_is_the_root_of_its_owner_chain()
    {
        var frame = FakeWindows.FrameOf(Pid);
        // A box over a pane: its chain names the frame, though a helper window that owns more comes first.
        IReadOnlyList<SwAgent.Win32.Windows.TopWindow> windows =
        [
            new(0x9001, Pid, 0x9000, frame, true, true, false, "#32770"),
            new(0x9100, Pid, 0, 0x9100, true, true, false, "Helper"),
            new(0x9101, Pid, 0x9100, 0x9100, false, false, false, "IME"),
            new(0x9102, Pid, 0x9100, 0x9100, false, false, false, "MSCTFIME UI"),
            new(0x9000, Pid, frame, frame, true, false, false, "Pane"),
            new(frame, Pid, 0, frame, true, true, false, "SWFrame"),
        ];
        var box = SwAgent.Win32.Windows.DialogRule.FindHold(windows, Pid);
        Assert.Equal(0x9001, box?.Hwnd);
        Assert.Equal(frame, SlotWatchdog.MainFrame(windows, Pid, box));
        Assert.Equal(0x9100, SlotWatchdog.MainFrame(windows, Pid, null)); // without the chain, the owner count decides
        Assert.Equal(0, SlotWatchdog.MainFrame([], Pid, null));
    }

    [Fact]
    public void Nothing_is_watched_without_a_target_or_when_its_process_is_gone()
    {
        using var watchdog = Watchdog();
        _windows.Dialog(Pid, "SOLIDWORKS");
        _target = null;
        Assert.Equal((null, false, (int?)null), (watchdog.Poll().Dialog, watchdog.Report.Hung, watchdog.Report.Pid));
        _target = new WatchTarget(Pid, Started, false);
        Assert.NotNull(watchdog.Poll().Dialog);
        _windows.Gone.Add(Pid); // the same pid with another start time is another process
        Assert.Null(watchdog.Poll().Dialog);
    }

    [Fact]
    public async Task The_text_comes_from_the_reader_without_making_the_watchdog_wait()
    {
        var text = new FakeDialogText();
        text.Set(FakeWindows.DialogOf(Pid), "Rebuild errors occurred.");
        using var reader = new DialogReader(text, _time, _log);
        using var watchdog = Watchdog(reader);
        _windows.Dialog(Pid, "SOLIDWORKS");

        Assert.Null(watchdog.Poll().Dialog!.Text); // published at once, text pending
        await FakeWorkers.Until(() => watchdog.Poll().Dialog!.Text is not null, TimeSpan.FromSeconds(10), "the text");
        Assert.Equal("Rebuild errors occurred.", watchdog.Report.Dialog!.Text);
        Assert.Equal(2, _changes.Count); // the dialog, then its text
    }

    [Fact]
    public void Recorded_snapshots_follow_the_dialog_rule_of_SwAgent_Win32()
    {
        using var watchdog = Watchdog();
        var frame = FakeWindows.FrameOf(Pid);
        // A modeless pane of the frame (the FeatureManager floating): nothing holds.
        _windows.Set(
        [
            new(0x9000, Pid, frame, frame, true, true, false, "Pane"),
            new(frame, Pid, 0, frame, true, true, false, "SWFrame"),
        ]);
        Assert.Null(watchdog.Poll().Dialog);
        // A modal box over that pane: the pane disabled, the frame enabled; and the IME helpers of its thread left out.
        _windows.Set(
        [
            new(0x9002, Pid, frame, frame, false, false, false, "IME"),
            new(0x9001, Pid, 0x9000, frame, true, true, false, "#32770"),
            new(0x9000, Pid, frame, frame, true, false, false, "Pane"),
            new(frame, Pid, 0, frame, true, true, false, "SWFrame"),
        ]);
        Assert.Equal(0x9001, watchdog.Poll().Dialog?.Hwnd);
    }

    [Fact]
    public void While_nothing_is_attached_a_starting_solidworks_box_over_its_splash_is_reported_as_holding_its_start()
    {
        _target = null;
        IReadOnlyList<Core.Ipc.InstanceRef> starting = [new(Pid, Started)];
        using var watchdog = new SlotWatchdog(SlotId.User, () => _target, _windows, null, _time, _log, () => new StartingTargets(starting, []));
        watchdog.Changed += _changes.Add;
        _windows.Splash(Pid);
        Assert.Null(watchdog.Poll().Dialog);

        _windows.StartupDialog(Pid);
        var report = watchdog.Poll();
        Assert.Equal((true, Pid, Started, FakeWindows.DialogOf(Pid), "SOLIDWORKS Design"), (report.Starting, report.Pid, report.Start, report.Dialog!.Hwnd, report.Dialog.Title));
        Assert.False(report.Hung);
        Assert.True(_log.Has("watchdog.startupDialog"));

        _windows.Gone.Add(Pid); // it exited
        Assert.Null(watchdog.Poll().Dialog);
    }

    [Fact]
    public void The_attached_solidworks_comes_first_and_its_box_is_no_startup_dialog()
    {
        IReadOnlyList<Core.Ipc.InstanceRef> starting = [new(Pid, Started)];
        using var watchdog = new SlotWatchdog(SlotId.User, () => _target, _windows, null, _time, _log, () => new StartingTargets(starting, []));
        _windows.Dialog(Pid, "SOLIDWORKS");
        Assert.False(watchdog.Poll().Starting);
    }

    [Fact]
    public async Task A_known_startup_message_is_handed_to_the_acknowledger_which_presses_ok_and_the_watchdog_tells_it()
    {
        _target = null;
        IReadOnlyList<Core.Ipc.InstanceRef> starting = [new(Pid, Started)];
        var box = FakeWindows.DialogOf(Pid);
        var inspector = new FakeDialogInspector();
        inspector.Show(box, Pid, "SOLIDWORKS Design", KnownDialogs.ToolbarInconsistentText, new DialogButton("OK", true));
        using var acknowledger = new DialogAcknowledger(inspector, TimeProvider.System, _log);
        var owned = new List<(int, DateTimeOffset)>();
        using var watchdog = new SlotWatchdog(SlotId.User, () => _target, _windows, null, _time, _log, () => new StartingTargets(starting, []), acknowledger,
            (pid, start) => { owned.Add((pid, start)); return false; });
        var told = new TaskCompletionSource<DialogAcknowledgement>(TaskCreationOptions.RunContinuationsAsynchronously);
        watchdog.Acknowledged += done => told.TrySetResult(done);
        _windows.StartupDialog(Pid);
        watchdog.Poll(); // no text yet (no reader): while starting, the acknowledger reads it itself

        var done = await told.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal((true, true, Pid, "toolbar-inconsistent"), (done.Acknowledged, done.Starting, done.Pid, done.Entry?.Id));
        Assert.Equal((box, "OK"), Assert.Single(inspector.Presses));
        Assert.Equal((Pid, Started), Assert.Single(owned.Distinct()));
        _windows.Splash(Pid);
        Assert.Null(watchdog.Poll().Dialog);
    }

    [Fact]
    public async Task While_one_solidworks_is_attached_another_starting_ones_known_message_is_answered_but_not_reported()
    {
        const int other = Pid + 7;
        IReadOnlyList<Core.Ipc.InstanceRef> starting = [new(other, Started)];
        var box = FakeWindows.DialogOf(other);
        var inspector = new FakeDialogInspector();
        inspector.Show(box, other, "SOLIDWORKS Design", KnownDialogs.ToolbarInconsistentText, new DialogButton("OK", true));
        var text = new FakeDialogText();
        text.Set(box, KnownDialogs.ToolbarInconsistentText);
        using var reader = new DialogReader(text, _time, _log);
        using var acknowledger = new DialogAcknowledger(inspector, TimeProvider.System, _log);
        using var watchdog = new SlotWatchdog(SlotId.User, () => _target, _windows, reader, _time, _log, () => new StartingTargets(starting, []), acknowledger);
        var told = new TaskCompletionSource<DialogAcknowledgement>(TaskCreationOptions.RunContinuationsAsynchronously);
        watchdog.Acknowledged += done => told.TrySetResult(done);
        _windows.Set([.. FrameAnd(Pid), new(box, other, FakeWindows.SplashOf(other), FakeWindows.SplashOf(other), true, true, false, "#32770"),
            new(FakeWindows.SplashOf(other), other, 0, FakeWindows.SplashOf(other), true, false, false, "Afx:splash")]);

        _windows.SetCaption(box, "SOLIDWORKS Design");
        var report = watchdog.Poll();
        Assert.Equal((Pid, false, (SeenDialog?)null), (report.Pid, report.Starting, report.Dialog)); // the attached one's state
        Assert.True(SpinWait.SpinUntil(() => { watchdog.Poll(); return !inspector.Presses.IsEmpty; }, TimeSpan.FromSeconds(10))); // once its text is read
        Assert.True((await told.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)).Acknowledged);
    }

    [Fact]
    public void An_unknown_dialog_of_the_attached_solidworks_is_never_handed_over_for_pressing()
    {
        var inspector = new FakeDialogInspector();
        inspector.Show(FakeWindows.DialogOf(Pid), Pid, "SOLIDWORKS", "Save changes to Part1?", new DialogButton("Yes", true), new DialogButton("No", true));
        var text = new FakeDialogText();
        text.Set(FakeWindows.DialogOf(Pid), "Save changes to Part1?");
        using var acknowledger = new DialogAcknowledger(inspector, TimeProvider.System, _log);
        using var reader = new DialogReader(text, _time, _log);
        using var watchdog = new SlotWatchdog(SlotId.User, () => _target, _windows, reader, _time, _log, null, acknowledger);
        _windows.Dialog(Pid, "SOLIDWORKS");
        Assert.True(SpinWait.SpinUntil(() => watchdog.Poll().Dialog?.Text is not null, TimeSpan.FromSeconds(10)));
        Thread.Sleep(300);
        Assert.Empty(inspector.Presses);
        Assert.False(acknowledger.IsHandling(FakeWindows.DialogOf(Pid)));
    }

    [Fact]
    public void Once_the_frame_is_shown_a_box_over_it_is_no_startup_dialog()
    {
        // A SolidWorks that has started but refused the attach: its Save As box is the user's (review I4).
        _target = null;
        IReadOnlyList<Core.Ipc.InstanceRef> starting = [new(Pid, Started)];
        using var watchdog = new SlotWatchdog(SlotId.User, () => _target, _windows, null, _time, _log, () => new StartingTargets(starting, []));
        var frame = FakeWindows.FrameOf(Pid);
        _windows.Set([new(FakeWindows.DialogOf(Pid), Pid, frame, frame, true, true, false, "#32770"),
            new(frame, Pid, 0, frame, true, false, false, "Afx:frame", SwAgent.Win32.Windows.TopWindow.Caption)]);
        Assert.Null(watchdog.Poll().Dialog);
    }

    [Fact]
    public async Task A_startup_dialog_is_answering_until_the_acknowledger_leaves_it_alone()
    {
        _target = null;
        IReadOnlyList<Core.Ipc.InstanceRef> starting = [new(Pid, Started)];
        var box = FakeWindows.DialogOf(Pid);
        var inspector = new FakeDialogInspector();
        inspector.Show(box, Pid, "SOLIDWORKS", "Load SOLIDWORKS Simulation again?", new DialogButton("Yes", true), new DialogButton("No", true));
        using var acknowledger = new DialogAcknowledger(inspector, TimeProvider.System, _log);
        using var watchdog = new SlotWatchdog(SlotId.User, () => _target, _windows, null, _time, _log, () => new StartingTargets(starting, []), acknowledger);
        var told = new TaskCompletionSource<DialogAcknowledgement>(TaskCreationOptions.RunContinuationsAsynchronously);
        watchdog.Acknowledged += done => told.TrySetResult(done);
        _windows.StartupDialog(Pid, "SOLIDWORKS");
        var first = watchdog.Poll();
        Assert.Equal((true, true), (first.Starting, first.Answering)); // queued: a call waits rather than being told waiting_on_dialog
        Assert.False((await told.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)).Acknowledged);
        var after = watchdog.Poll();
        Assert.Equal((true, false), (after.Starting, after.Answering)); // left alone: now it waits on the user
        Assert.Empty(inspector.Presses);
    }

    [Fact]
    public async Task While_a_pin_is_set_only_the_pinned_process_is_reported_and_another_ones_known_message_is_answered_beside_it()
    {
        _target = null;
        const int other = Pid + 7;
        var pinned = new Core.Ipc.InstanceRef(Pid, Started);
        var beside = new Core.Ipc.InstanceRef(other, Started);
        var box = FakeWindows.DialogOf(other);
        var text = new FakeDialogText();
        text.Set(box, KnownDialogs.ToolbarInconsistentText);
        using var reader = new DialogReader(text, _time, _log);
        var inspector = new FakeDialogInspector();
        inspector.Show(box, other, "SOLIDWORKS Design", KnownDialogs.ToolbarInconsistentText, new DialogButton("OK", true));
        using var acknowledger = new DialogAcknowledger(inspector, TimeProvider.System, _log);
        using var watchdog = new SlotWatchdog(SlotId.User, () => _target, _windows, reader, _time, _log, () => new StartingTargets([pinned], [beside]), acknowledger);
        var told = new TaskCompletionSource<DialogAcknowledgement>(TaskCreationOptions.RunContinuationsAsynchronously);
        watchdog.Acknowledged += done => told.TrySetResult(done);
        _windows.StartupDialog(other);

        // Not reported: the slot waits for the pinned one, which shows nothing.
        Assert.True(SpinWait.SpinUntil(() => watchdog.Poll().Dialog is null && !inspector.Presses.IsEmpty, TimeSpan.FromSeconds(10)));
        var done = await told.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal((true, false), (done.Acknowledged, done.Starting)); // beside: no "waiting on you" notice for it
    }

    [Fact]
    public void A_beside_processs_dialog_is_not_read_until_its_text_matches_a_known_message()
    {
        const int other = Pid + 7;
        var box = FakeWindows.DialogOf(other);
        var inspector = new FakeDialogInspector();
        inspector.Show(box, other, "SOLIDWORKS", "Load SOLIDWORKS Simulation again?", new DialogButton("Yes", true), new DialogButton("No", true));
        var text = new FakeDialogText();
        text.Set(box, "Load SOLIDWORKS Simulation again?");
        using var reader = new DialogReader(text, _time, _log);
        using var acknowledger = new DialogAcknowledger(inspector, TimeProvider.System, _log);
        using var watchdog = new SlotWatchdog(SlotId.User, () => _target, _windows, reader, _time, _log,
            () => new StartingTargets([], [new(other, Started)]), acknowledger);
        _windows.Set([.. FrameAnd(Pid), new(box, other, FakeWindows.SplashOf(other), FakeWindows.SplashOf(other), true, true, false, "#32770"),
            new(FakeWindows.SplashOf(other), other, 0, FakeWindows.SplashOf(other), true, false, false, "Afx:splash")]);
        for (var i = 0; i < 10; i++)
        {
            watchdog.Poll();
            Thread.Sleep(50);
        }
        Assert.Equal(AcknowledgeState.None, acknowledger.StateOf(box)); // never queued: unknown text, a process the slot does not report
        Assert.False(_log.Has("dialog.leftAlone"));
    }

    private static List<SwAgent.Win32.Windows.TopWindow> FrameAnd(int pid) => [new(FakeWindows.FrameOf(pid), pid, 0, FakeWindows.FrameOf(pid), true, true, false, "SWFrame")];
}
