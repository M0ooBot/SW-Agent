using SwAgent.Host.Sta;
using Xunit;

namespace SwAgent.Host.Tests.Sta;

/// <summary>The message filter's retry policy (SPEC/01 §5.2: retry with backoff for up to 10 s, then fail as sw_rejected).</summary>
public sealed class ComMessageFilterTests
{
    private const int Window = 10_000;

    [Theory]
    [InlineData(0, 100)]
    [InlineData(300, 100)]
    [InlineData(800, 200)]
    [InlineData(2_000, 500)]
    [InlineData(4_000, 1000)]
    [InlineData(9_000, 1000)]
    [InlineData(9_950, 100)]
    public void Retries_wait_longer_as_the_call_waits_longer(int elapsed, int delay) =>
        Assert.Equal(delay, ComMessageFilter.RetryDelay(elapsed, Window));

    [Theory]
    [InlineData(10_000)]
    [InlineData(25_000)]
    [InlineData(-1)]
    public void The_call_is_cancelled_once_the_window_is_over(int elapsed) =>
        Assert.Equal(ComMessageFilter.CancelCall, ComMessageFilter.RetryDelay(elapsed, Window));

    [Fact]
    public void Every_delay_is_one_com_waits_on_and_none_runs_far_past_the_window()
    {
        for (var elapsed = 0; elapsed < Window; elapsed += 37)
        {
            var delay = ComMessageFilter.RetryDelay(elapsed, Window);
            Assert.InRange(delay, ComMessageFilter.MinDelayMs, ComMessageFilter.MaxDelayMs);
            Assert.True(elapsed + delay <= Window + ComMessageFilter.MinDelayMs, $"{elapsed} + {delay}");
        }
    }

    [Fact]
    public void The_filter_counts_retries_and_cancellations_and_accepts_incoming_calls()
    {
        var filter = new ComMessageFilter();
        Assert.Equal(TimeSpan.FromSeconds(10), filter.RetryWindow);
        Assert.Equal(100, filter.RetryRejectedCall(0, 0, 2));
        Assert.Equal(-1, filter.RetryRejectedCall(0, 10_000, 2));
        Assert.Equal(1, filter.Retries);
        Assert.Equal(1, filter.Cancelled);
        Assert.Equal(0, filter.HandleInComingCall(0, 0, 0, 0)); // SERVERCALL_ISHANDLED
        Assert.Equal(2, filter.MessagePending(0, 0, 0)); // PENDINGMSG_WAITDEFPROCESS
    }
}
