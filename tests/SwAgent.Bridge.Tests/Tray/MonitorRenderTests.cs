using SwAgent.Core.Ipc;
using SwAgent.Monitor;
using Xunit;

namespace SwAgent.Bridge.Tests.Tray;

public sealed class MonitorRenderTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Short_narrow_pane_keeps_both_slots_and_both_confirmations()
    {
        var writes = new[] { Write("user", "Jess"), Write("study", "CAD service") };
        var state = new MonitorState([], [new("user", "ready", null, writes[0]), new("study", "busy", null, writes[1])], writes, 0, null);
        var frame = new MonitorFrame(null, null, state, [Call("abcdef01"), Call("abcdef02")], [], 0, false, false);
        var screen = MonitorRender.Draw(frame, 29, 12).Text;
        Assert.Contains("Confirm user", screen, StringComparison.Ordinal);
        Assert.Contains("Confirm study", screen, StringComparison.Ordinal);
        Assert.Contains("user · ready", screen, StringComparison.Ordinal);
        Assert.Contains("study · busy", screen, StringComparison.Ordinal);
    }

    [Fact]
    public void Long_duplicate_client_labels_keep_the_distinguishing_suffix()
    {
        var frame = new MonitorFrame(null, null, null, [Call("abcdef01"), Call("abcdef02")], [], 0, false, false);
        var narrow = MonitorRender.Draw(frame, 29, 16).Text;
        Assert.Contains("abcdef01", narrow, StringComparison.Ordinal);
        Assert.Contains("abcdef02", narrow, StringComparison.Ordinal);
        var wide = MonitorRender.Draw(frame, 80, 16).Text;
        Assert.Contains("abcdef01", wide, StringComparison.Ordinal);
        Assert.Contains("abcdef02", wide, StringComparison.Ordinal);
    }

    [Fact]
    public void Detail_scroll_reaches_job_and_timings_after_resize_and_remains_on_selected_call()
    {
        var state = new MonitorState([], [new("user", "ready", null, null), new("study", "busy", null, null)], [], 0, null);
        var view = new MonitorView();
        Assert.True(view.Apply(new(1, "fixture", 2, "snapshot", "subscription", state, Calls: [Call("abcdef01"), Call("abcdef02")]), false));
        view.OnKey(ConsoleKey.Enter);
        var first = MonitorRender.Draw(view.Frame(), 75, 12);
        Assert.Contains("Fixture study", first.Text, StringComparison.Ordinal);
        Assert.True(first.DetailMax > 0);
        view.OnKey(ConsoleKey.PageDown, first.DetailMax, first.DetailPage);
        var narrow = MonitorRender.Draw(view.Frame(), 29, 12);
        Assert.Contains("study · busy", narrow.Text, StringComparison.Ordinal);
        Assert.Equal(0, view.Frame().Selection);
        view.OnKey(ConsoleKey.PageUp, narrow.DetailMax, narrow.DetailPage);
        var all = new System.Text.StringBuilder();
        for (var page = 0; page < 8; page++)
        {
            narrow = MonitorRender.Draw(view.Frame(), 29, 12);
            all.Append(narrow.Text);
            view.OnKey(ConsoleKey.PageDown, narrow.DetailMax, narrow.DetailPage);
        }
        Assert.Contains("Study · study-17", all.ToString(), StringComparison.Ordinal);
        Assert.Contains("SolidWorks · 220 ms", all.ToString(), StringComparison.Ordinal);
        Assert.Contains("estimated", all.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, view.Frame().Selection);
    }

    private static MonitorWrite Write(string slot, string who) => new("fixture", null, who, "confirming", Now, slot, null);

    private static MonitorCall Call(string id) => new(Now, Now, id,
        "A long shared client display name · Ubuntu · " + id, "sw_query", "ok", 400, 100,
        JobId: "fixture-job", Slot: "study", QueueWaitMs: 30, SolidWorksMs: 220, Turn: 2, EstimatedIdleMs: 180,
        Service: new("Fixture study", "study-17", id, "fixture-job"));
}
