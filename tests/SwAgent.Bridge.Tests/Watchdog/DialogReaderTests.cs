using Microsoft.Extensions.Time.Testing;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Watchdog;
using Xunit;

namespace SwAgent.Bridge.Tests.Watchdog;

/// <summary>The dialog reader's pending / retry / abandon logic with a fake reader (SPEC/02 §5.2, §16).</summary>
public sealed class DialogReaderTests : IDisposable
{
    private const nint Box = 0x4321;
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 19, 10, 0, 0, TimeSpan.Zero));
    private readonly FakeDialogText _text = new();
    private readonly MemoryLog _log = new();
    private readonly DialogReader _reader;

    public DialogReaderTests()
    {
        _reader = new DialogReader(_text, _time, _log);
    }

    public void Dispose()
    {
        _text.Gate?.Release(100);
        _reader.Dispose();
    }

    private Task Reads(int count) => FakeWorkers.Until(() => _text.Reads >= count, Wait, $"{count} reads");

    private async Task<string> TextAsync()
    {
        string? text = null;
        await FakeWorkers.Until(() => (text = _reader.TextFor(Box)) is not null, Wait, "the text");
        return text!;
    }

    [Fact]
    public async Task The_text_is_pending_at_first_then_known_for_the_handles_life()
    {
        _text.Set(Box, "  Rebuild errors occurred.  ");
        var read = new TaskCompletionSource<nint>();
        _reader.TextRead += hwnd => read.TrySetResult(hwnd);

        Assert.Null(_reader.TextFor(Box)); // never waits: pending
        Assert.Equal(Box, await read.Task.WaitAsync(Wait, TestContext.Current.CancellationToken));
        Assert.Equal("Rebuild errors occurred.", _reader.TextFor(Box));
        Assert.Equal("Rebuild errors occurred.", _reader.TextFor(Box));
        Assert.Equal(1, _text.Reads); // read once
    }

    [Fact]
    public async Task An_empty_read_is_tried_again_every_second_while_the_handle_lives()
    {
        _text.Set(Box, ""); // a box being created shows no text yet
        Assert.Null(_reader.TextFor(Box));
        await Reads(1);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Null(_reader.TextFor(Box));
        _time.Advance(TimeSpan.FromMilliseconds(900));
        Assert.Null(_reader.TextFor(Box));
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal(1, _text.Reads); // not before the second has passed

        _text.Set(Box, "Save changes?");
        _time.Advance(TimeSpan.FromMilliseconds(100));
        Assert.Null(_reader.TextFor(Box)); // due again: queued
        Assert.Equal("Save changes?", await TextAsync());
        Assert.Equal(2, _text.Reads);
    }

    [Fact]
    public void After_three_quick_retries_the_wait_doubles_up_to_eight_seconds()
    {
        Assert.Equal([1, 1, 1, 2, 4, 8, 8, 8], Enumerable.Range(1, 8).Select(n => DialogReader.RetryAfter(n).TotalSeconds));
        Assert.Equal(DialogReader.MaxRetry, DialogReader.RetryAfter(int.MaxValue));
    }

    [Fact]
    public async Task A_dialog_that_stays_textless_is_tried_less_and_less_often()
    {
        _text.Set(Box, ""); // a box with no static text, the user's own say: each try is a UI Automation walk
        for (var reads = 1; reads <= 5; reads++)
        {
            _ = _reader.TextFor(Box); // due: queued
            await FakeWorkers.Until(() => _reader.EmptyReadsOf(Box) == reads, Wait, $"empty read {reads}");
            _time.Advance(DialogReader.RetryAfter(reads) - TimeSpan.FromMilliseconds(1));
            Assert.Null(_reader.TextFor(Box)); // not due yet: nothing queued
            await Task.Delay(50, TestContext.Current.CancellationToken);
            Assert.Equal(reads, _text.Reads);
            _time.Advance(TimeSpan.FromMilliseconds(1));
        }
        // 1, 1, 1, then 2 and 4 s: the fourth and fifth waits were longer than the first three.
        Assert.Equal(5, _text.Reads);
    }

    [Fact]
    public async Task A_failed_read_is_logged_and_tried_again()
    {
        _text.Throw = true;
        Assert.Null(_reader.TextFor(Box));
        await Reads(1);
        await FakeWorkers.Until(() => _log.Has("dialog.readFailed"), Wait, "the failure logged");
        _text.Throw = false;
        _text.Set(Box, "SOLIDWORKS");
        _time.Advance(DialogReader.Retry);
        _ = _reader.TextFor(Box);
        Assert.Equal("SOLIDWORKS", await TextAsync());
    }

    [Fact]
    public async Task A_read_that_hangs_is_abandoned_for_the_poll_and_its_late_result_used_while_the_handle_lives()
    {
        _text.Gate = new SemaphoreSlim(0);
        _text.Set(Box, "Rebuild errors occurred.");
        Assert.Null(_reader.TextFor(Box));
        await Reads(1);
        _time.Advance(TimeSpan.FromSeconds(1.5));
        Assert.Null(_reader.TextFor(Box)); // the poll goes on without it
        Assert.Null(_reader.TextFor(Box));
        Assert.Single(_log.Lines, l => l.StartsWith("dialog.readAbandoned", StringComparison.Ordinal)); // logged once
        _time.Advance(TimeSpan.FromSeconds(5));
        _ = _reader.TextFor(Box);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal(1, _text.Reads); // one read at a time: no second one beside the stuck one

        _text.Gate.Release();
        Assert.Equal("Rebuild errors occurred.", await TextAsync());
    }

    [Fact]
    public async Task A_late_result_for_a_handle_that_is_gone_is_dropped()
    {
        _text.Gate = new SemaphoreSlim(0);
        _text.Set(Box, "old box");
        Assert.Null(_reader.TextFor(Box));
        await Reads(1);
        _reader.Forget(Box); // the watchdog no longer sees it
        _text.Gate.Release();
        await Task.Delay(200, TestContext.Current.CancellationToken);
        _text.Gate = null;
        _text.Set(Box, "a new window with the same handle");
        Assert.Null(_reader.TextFor(Box)); // not the old box's text
        Assert.Equal("a new window with the same handle", await TextAsync());
    }

    [Fact]
    public async Task Text_is_cut_at_500_characters()
    {
        _text.Set(Box, new string('x', 2000));
        _ = _reader.TextFor(Box);
        var text = await TextAsync();
        Assert.Equal(DialogReader.MaxText, text.Length);
        Assert.EndsWith("…", text, StringComparison.Ordinal);
    }
}
