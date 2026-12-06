using System.Collections.Concurrent;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Watchdog;
using Xunit;

namespace SwAgent.Bridge.Tests.Watchdog;

/// <summary>
/// The dialog acknowledger (SPEC/11 §14) over a fake inspector: it verifies at the moment it answers, presses only a known
/// informational dialog's OK, never anything else, and tells each outcome once.
/// </summary>
public sealed class DialogAcknowledgerTests : IDisposable
{
    private const int Pid = 4242;
    private const nint Box = 0x4321;
    private static readonly DateTimeOffset Started = new(2026, 12, 5, 8, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private static readonly DialogButton Ok = new("OK", true);
    private readonly FakeDialogInspector _inspector = new();
    private readonly MemoryLog _log = new();
    private readonly BlockingCollection<DialogAcknowledgement> _done = [];
    private readonly DialogAcknowledger _acknowledger;

    public DialogAcknowledgerTests()
    {
        _acknowledger = new DialogAcknowledger(_inspector, TimeProvider.System, _log, closeWait: TimeSpan.FromMilliseconds(200));
        _acknowledger.Done += _done.Add;
    }

    public void Dispose()
    {
        _acknowledger.Dispose();
        _done.Dispose();
    }

    private static SeenDialog Seen(string? text, string title = "SOLIDWORKS Design") => new(Box, title, text, Started);

    private DialogAcknowledgement Next()
    {
        Assert.True(_done.TryTake(out var done, Wait), "no outcome");
        return done!;
    }

    [Fact]
    public void A_known_message_with_ok_alone_is_pressed_once_and_told()
    {
        _inspector.Show(Box, Pid, "SOLIDWORKS Design", KnownDialogs.ToolbarInconsistentText, Ok);
        Assert.True(_acknowledger.Consider(Seen(KnownDialogs.ToolbarInconsistentText), Pid, Started, owned: false, starting: false));
        var done = Next();
        Assert.True(done.Acknowledged);
        Assert.Equal(("OK", "toolbar-inconsistent", Pid, Started), (done.Pressed, done.Entry?.Id, done.Pid, done.Start));
        Assert.Equal((Box, "OK"), Assert.Single(_inspector.Presses));
        Assert.True(_log.Has("dialog.acknowledged"));

        Assert.True(_acknowledger.Consider(Seen(KnownDialogs.ToolbarInconsistentText), Pid, Started, false, false)); // pressed: closing
        Assert.False(_done.TryTake(out _, TimeSpan.FromMilliseconds(300)));
        Assert.Single(_inspector.Presses);
    }

    [Fact]
    public void Ok_and_cancel_with_the_known_text_is_read_and_left_alone_never_pressed()
    {
        _inspector.Show(Box, Pid, "SOLIDWORKS Design", KnownDialogs.ToolbarInconsistentText, Ok, new DialogButton("Cancel", true));
        _acknowledger.Consider(Seen(KnownDialogs.ToolbarInconsistentText), Pid, Started, owned: true, starting: false);
        var done = Next();
        Assert.False(done.Acknowledged);
        Assert.Contains("Cancel", done.Reason, StringComparison.Ordinal);
        Assert.Empty(_inspector.Presses);
        Assert.False(_acknowledger.IsHandling(Box));
        Assert.False(_acknowledger.Consider(Seen(KnownDialogs.ToolbarInconsistentText), Pid, Started, true, false)); // final for that window
        Assert.True(_log.Has("dialog.leftAlone"));
    }

    [Fact]
    public void A_dialog_whose_text_is_not_known_is_not_even_read_while_its_solidworks_is_attached()
    {
        _inspector.Show(Box, Pid, "SOLIDWORKS", "Rebuild errors occurred.", Ok);
        Assert.False(_acknowledger.Consider(Seen("Rebuild errors occurred.", "SOLIDWORKS"), Pid, Started, false, false));
        Assert.False(_acknowledger.Consider(Seen(null, "SOLIDWORKS"), Pid, Started, false, false)); // text not read yet
        Assert.False(_done.TryTake(out _, TimeSpan.FromMilliseconds(300)));
        Assert.Empty(_inspector.Presses);
    }

    [Fact]
    public void While_solidworks_starts_any_dialog_is_read_and_an_unknown_one_is_told_left_alone()
    {
        _inspector.Show(Box, Pid, "SOLIDWORKS", "Load SOLIDWORKS Simulation again?", new DialogButton("Yes", true), new DialogButton("No", true));
        Assert.True(_acknowledger.Consider(Seen(null, "SOLIDWORKS"), Pid, Started, false, starting: true));
        var done = Next();
        Assert.Equal((false, true, (KnownDialog?)null), (done.Acknowledged, done.Starting, done.Entry));
        Assert.Equal("Load SOLIDWORKS Simulation again?", done.Text);
        Assert.Empty(_inspector.Presses);
    }

    [Fact]
    public void A_box_of_another_process_over_solidworks_is_never_pressed()
    {
        _inspector.Show(Box, Pid + 1, "SOLIDWORKS Design", KnownDialogs.ToolbarInconsistentText, Ok);
        _acknowledger.Consider(Seen(KnownDialogs.ToolbarInconsistentText), Pid, Started, false, false);
        var done = Next();
        Assert.False(done.Acknowledged);
        Assert.Contains("not to SolidWorks", done.Reason, StringComparison.Ordinal);
        Assert.Empty(_inspector.Presses);
    }

    [Fact]
    public void A_press_that_is_not_delivered_is_tried_again_when_asked_and_given_up_after_three()
    {
        _inspector.Show(Box, Pid, "SOLIDWORKS Design", KnownDialogs.ToolbarInconsistentText, Ok);
        _inspector.RefusePress = true;
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Started);
        using var acknowledger = new DialogAcknowledger(_inspector, time, _log, closeWait: TimeSpan.FromMilliseconds(100));
        var outcomes = new BlockingCollection<DialogAcknowledgement>();
        acknowledger.Done += outcomes.Add;
        int Retries() => _log.Lines.Count(l => l.StartsWith("dialog.acknowledgeRetry ", StringComparison.Ordinal));
        for (var attempt = 1; attempt <= DialogAcknowledger.MaxAttempts; attempt++)
        {
            // The watchdog asks at each look; a retry is queued only once it is due.
            Assert.True(SpinWait.SpinUntil(() =>
            {
                acknowledger.Consider(Seen(KnownDialogs.ToolbarInconsistentText), Pid, Started, false, false);
                return _inspector.Presses.Count >= attempt;
            }, Wait), $"press {attempt}: {_inspector.Presses.Count} presses; {string.Join(" | ", _log.Lines)}");
            if (attempt == DialogAcknowledger.MaxAttempts)
                break;
            Assert.True(SpinWait.SpinUntil(() => Retries() == attempt, Wait), $"retry {attempt}: {string.Join(" | ", _log.Lines)}");
            Assert.Equal(attempt, _inspector.Presses.Count); // not again before it is due
            time.Advance(DialogAcknowledger.RetryAfter);
        }
        Assert.True(outcomes.TryTake(out var done, Wait));
        Assert.False(done!.Acknowledged);
        Assert.Contains("3 attempts", done.Reason, StringComparison.Ordinal);
        Assert.Equal(DialogAcknowledger.MaxAttempts, _inspector.Presses.Count);
    }

    [Fact]
    public void A_dialog_still_open_after_the_press_counts_as_not_answered()
    {
        _inspector.Show(Box, Pid, "SOLIDWORKS Design", KnownDialogs.ToolbarInconsistentText, Ok);
        _inspector.StaysOpen = true;
        _acknowledger.Consider(Seen(KnownDialogs.ToolbarInconsistentText), Pid, Started, false, false);
        Assert.True(SpinWait.SpinUntil(() => _log.Has("dialog.acknowledgeRetry"), Wait));
        Assert.True(_acknowledger.IsHandling(Box)); // a retry is waiting
    }

    [Fact]
    public void A_forgotten_dialog_is_asked_about_afresh()
    {
        _inspector.Show(Box, Pid, "SOLIDWORKS Design", KnownDialogs.ToolbarInconsistentText, Ok, new DialogButton("Cancel", true));
        _acknowledger.Consider(Seen(KnownDialogs.ToolbarInconsistentText), Pid, Started, false, false);
        Assert.False(Next().Acknowledged);
        _acknowledger.Forget(Box);
        _inspector.Show(Box, Pid, "SOLIDWORKS Design", KnownDialogs.ToolbarInconsistentText, Ok); // a reused handle
        Assert.True(_acknowledger.Consider(Seen(KnownDialogs.ToolbarInconsistentText), Pid, Started, false, false));
        Assert.True(Next().Acknowledged);
    }
}
