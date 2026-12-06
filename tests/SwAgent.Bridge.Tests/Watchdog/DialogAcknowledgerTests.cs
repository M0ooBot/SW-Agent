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
        Assert.Equal(AcknowledgeState.Pending, _acknowledger.Consider(Seen(KnownDialogs.ToolbarInconsistentText), Pid, Started, owned: false, starting: false));
        var done = Next();
        Assert.True(done.Acknowledged);
        Assert.Equal(("OK", "toolbar-inconsistent", Pid, Started), (done.Pressed, done.Entry?.Id, done.Pid, done.Start));
        Assert.Equal((Box, "OK"), Assert.Single(_inspector.Presses));
        Assert.True(_log.Has("dialog.acknowledged"));

        Assert.Equal(AcknowledgeState.Pressed, _acknowledger.Consider(Seen(KnownDialogs.ToolbarInconsistentText), Pid, Started, false, false)); // pressed: closing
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
        Assert.Equal(AcknowledgeState.LeftAlone, _acknowledger.StateOf(Box));
        Assert.Equal(AcknowledgeState.LeftAlone, _acknowledger.Consider(Seen(KnownDialogs.ToolbarInconsistentText), Pid, Started, true, false)); // final for that window
        Assert.True(_log.Has("dialog.leftAlone"));
    }

    [Fact]
    public void A_dialog_whose_text_is_not_known_is_not_even_read_while_its_solidworks_is_attached()
    {
        _inspector.Show(Box, Pid, "SOLIDWORKS", "Rebuild errors occurred.", Ok);
        Assert.Equal(AcknowledgeState.None, _acknowledger.Consider(Seen("Rebuild errors occurred.", "SOLIDWORKS"), Pid, Started, false, false));
        Assert.Equal(AcknowledgeState.None, _acknowledger.Consider(Seen(null, "SOLIDWORKS"), Pid, Started, false, false)); // text not read yet
        Assert.False(_done.TryTake(out _, TimeSpan.FromMilliseconds(300)));
        Assert.Empty(_inspector.Presses);
    }

    [Fact]
    public void While_solidworks_starts_any_dialog_is_read_and_an_unknown_one_is_told_left_alone()
    {
        _inspector.Show(Box, Pid, "SOLIDWORKS", "Load SOLIDWORKS Simulation again?", new DialogButton("Yes", true), new DialogButton("No", true));
        Assert.Equal(AcknowledgeState.Pending, _acknowledger.Consider(Seen(null, "SOLIDWORKS"), Pid, Started, false, starting: true));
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
    public void A_press_sent_but_not_confirmed_is_never_made_again_and_the_dialog_is_left_alone()
    {
        _inspector.Show(Box, Pid, "SOLIDWORKS Design", KnownDialogs.ToolbarInconsistentText, Ok);
        _inspector.UnconfirmedPress = true;
        _inspector.StaysOpen = true;
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Started);
        using var acknowledger = new DialogAcknowledger(_inspector, time, _log, closeWait: TimeSpan.FromMilliseconds(100));
        var outcomes = new BlockingCollection<DialogAcknowledgement>();
        acknowledger.Done += outcomes.Add;
        Assert.Equal(AcknowledgeState.Pending, acknowledger.Consider(Seen(KnownDialogs.ToolbarInconsistentText), Pid, Started, false, false));
        Assert.True(outcomes.TryTake(out var done, Wait));
        Assert.False(done!.Acknowledged);
        Assert.Contains("not confirmed", done.Reason, StringComparison.Ordinal);
        Assert.Contains(_log.Lines, l => l.StartsWith("dialog.leftAlone ", StringComparison.Ordinal) && l.Contains("not confirmed", StringComparison.Ordinal));
        for (var look = 0; look < 3; look++)
        {
            time.Advance(DialogAcknowledger.RetryAfter);
            Assert.Equal(AcknowledgeState.LeftAlone, acknowledger.Consider(Seen(KnownDialogs.ToolbarInconsistentText), Pid, Started, false, false));
        }
        Assert.Single(_inspector.Presses);
        Assert.DoesNotContain(_log.Lines, l => l.StartsWith("dialog.acknowledgeRetry ", StringComparison.Ordinal));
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
        Assert.Equal(AcknowledgeState.Pending, _acknowledger.Consider(Seen(KnownDialogs.ToolbarInconsistentText), Pid, Started, false, false));
        Assert.True(Next().Acknowledged);
    }
    [Fact]
    public void A_dialog_whose_content_changes_between_its_reading_and_the_press_is_not_pressed_then_and_is_decided_afresh()
    {
        // A task dialog can show another page under the same window: here, after the read that decided, a question.
        _inspector.Show(Box, Pid, "SOLIDWORKS Design", KnownDialogs.ToolbarInconsistentText, Ok);
        _inspector.AfterInspect = (hwnd, reads) =>
        {
            if (reads == 1)
                _inspector.Show(hwnd, Pid, "SOLIDWORKS Design", "Save the document?", new DialogButton("Yes", true), new DialogButton("No", true));
        };
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Started);
        using var acknowledger = new DialogAcknowledger(_inspector, time, _log);
        var outcomes = new BlockingCollection<DialogAcknowledgement>();
        acknowledger.Done += outcomes.Add;
        acknowledger.Consider(Seen(KnownDialogs.ToolbarInconsistentText), Pid, Started, false, false);
        Assert.True(SpinWait.SpinUntil(() => _log.Has("dialog.acknowledgeRetry"), Wait));
        Assert.Contains(_log.Lines, l => l.Contains("changed between its reading and the press", StringComparison.Ordinal));
        Assert.Empty(_inspector.Presses);
        time.Advance(DialogAcknowledger.RetryAfter);
        acknowledger.Consider(Seen(KnownDialogs.ToolbarInconsistentText), Pid, Started, false, false); // the next look
        Assert.True(outcomes.TryTake(out var done, Wait));
        Assert.Equal((false, (KnownDialog?)null), (done!.Acknowledged, done.Entry)); // the question is not on the list
        Assert.Empty(_inspector.Presses);
    }

    [Fact]
    public void A_window_that_belongs_to_another_process_by_the_press_is_never_pressed()
    {
        _inspector.Show(Box, Pid, "SOLIDWORKS Design", KnownDialogs.ToolbarInconsistentText, Ok);
        _inspector.AfterInspect = (hwnd, reads) =>
        {
            if (reads == 1) // the handle now names another process's window with the same face
                _inspector.Show(hwnd, Pid + 1, "SOLIDWORKS Design", KnownDialogs.ToolbarInconsistentText, Ok);
        };
        _acknowledger.Consider(Seen(KnownDialogs.ToolbarInconsistentText), Pid, Started, false, false);
        var done = Next();
        Assert.False(done.Acknowledged);
        Assert.Contains("not to SolidWorks", done.Reason, StringComparison.Ordinal);
        Assert.Empty(_inspector.Presses);
    }

    [Theory]
    [InlineData("")] // the text is not drawn yet
    [InlineData("disabled")] // its OK is not enabled yet
    [InlineData("unreadable")] // a failed read
    public void A_box_being_built_is_read_again_and_answered_once_complete(string state)
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Started);
        using var acknowledger = new DialogAcknowledger(_inspector, time, _log);
        var outcomes = new BlockingCollection<DialogAcknowledgement>();
        acknowledger.Done += outcomes.Add;
        if (state == "")
            _inspector.Show(Box, Pid, "SOLIDWORKS Design", "", Ok);
        else if (state == "disabled")
            _inspector.Show(Box, Pid, "SOLIDWORKS Design", KnownDialogs.ToolbarInconsistentText, new DialogButton("OK", false));
        else
            _inspector.Show(Box, Pid, "SOLIDWORKS Design", KnownDialogs.ToolbarInconsistentText, Ok);
        if (state == "unreadable")
            _inspector.AfterInspect = (hwnd, reads) => { if (reads == 1) throw new InvalidOperationException("UI Automation failed"); };
        Assert.Equal(AcknowledgeState.Pending, acknowledger.Consider(Seen(null), Pid, Started, false, starting: true));
        Assert.True(SpinWait.SpinUntil(() => _log.Has("dialog.acknowledgeRetry"), Wait));
        Assert.Equal(AcknowledgeState.Pending, acknowledger.StateOf(Box)); // not left alone: still being built
        _inspector.AfterInspect = null;
        _inspector.Show(Box, Pid, "SOLIDWORKS Design", KnownDialogs.ToolbarInconsistentText, Ok);
        time.Advance(DialogAcknowledger.RetryAfter);
        acknowledger.Consider(Seen(null), Pid, Started, false, starting: true);
        Assert.True(outcomes.TryTake(out var done, Wait));
        Assert.True(done!.Acknowledged);
    }

    [Fact]
    public void A_box_still_incomplete_after_its_grace_is_left_alone()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Started);
        using var acknowledger = new DialogAcknowledger(_inspector, time, _log);
        var outcomes = new BlockingCollection<DialogAcknowledgement>();
        acknowledger.Done += outcomes.Add;
        _inspector.Show(Box, Pid, "SOLIDWORKS Design", KnownDialogs.ToolbarInconsistentText, new DialogButton("OK", false));
        acknowledger.Consider(Seen(null), Pid, Started, false, starting: true);
        Assert.True(SpinWait.SpinUntil(() => _log.Has("dialog.acknowledgeRetry"), Wait));
        time.Advance(DialogAcknowledger.IncompleteGrace);
        acknowledger.Consider(Seen(null), Pid, Started, false, starting: true);
        Assert.True(outcomes.TryTake(out var done, Wait));
        Assert.False(done!.Acknowledged);
        Assert.Contains("first seen", done.Reason, StringComparison.Ordinal);
        Assert.Empty(_inspector.Presses);
    }

    [Fact]
    public void Nothing_is_queued_once_it_is_disposed()
    {
        var acknowledger = new DialogAcknowledger(_inspector, TimeProvider.System, _log);
        acknowledger.Dispose();
        _inspector.Show(Box, Pid, "SOLIDWORKS Design", KnownDialogs.ToolbarInconsistentText, Ok);
        Assert.Equal(AcknowledgeState.None, acknowledger.Consider(Seen(KnownDialogs.ToolbarInconsistentText), Pid, Started, false, false));
    }
}
