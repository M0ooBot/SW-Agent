using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class FrameInputHoldTests
{
    [Fact]
    public void A_held_or_slow_Escape_does_not_release_the_frame()
    {
        var escape = new FrameInputHold.DoubleEscape();

        Assert.False(escape.Observe(down: true, onFrame: true, 100));
        Assert.False(escape.Observe(down: true, onFrame: true, 350));
        Assert.False(escape.Observe(down: false, onFrame: false, 400));
        Assert.False(escape.Observe(down: true, onFrame: true, 850));
        Assert.False(escape.Observe(down: false, onFrame: false, 900));
        Assert.True(escape.Observe(down: true, onFrame: true, 1000));
    }

    [Fact]
    public void Escape_on_a_dialog_cannot_be_part_of_the_frame_release_gesture()
    {
        var escape = new FrameInputHold.DoubleEscape();

        Assert.False(escape.Observe(down: true, onFrame: true, 100));
        Assert.False(escape.Observe(down: false, onFrame: false, 120));
        Assert.False(escape.Observe(down: true, onFrame: false, 200));
        Assert.False(escape.Observe(down: true, onFrame: true, 220));
        Assert.False(escape.Observe(down: false, onFrame: false, 250));
        Assert.False(escape.Observe(down: true, onFrame: true, 300));
        Assert.False(escape.Observe(down: false, onFrame: false, 330));
        Assert.True(escape.Observe(down: true, onFrame: true, 400));
    }

    [Fact]
    public void An_invalid_frame_never_announces_an_active_input_hold()
    {
        var observed = new List<(int, string?)>();
        using var hold = new FrameInputHold(Environment.ProcessId, 0, TimeSpan.FromSeconds(3),
            (seconds, reason) => observed.Add((seconds, reason)));
        hold.Start();
        hold.Dispose();

        Assert.Equal([(0, "unavailable")], observed);
        Assert.NotNull(hold.Failure);
        Assert.Null(hold.RemovalError);
    }
}
