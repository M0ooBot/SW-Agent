using SwAgent.Smoke;
using Xunit;

namespace SwAgent.Host.Tests.Smoke;

/// <summary>Phase B Smoke's pin-case query sizing (src/SwAgent.Smoke/QuerySizing.cs, linked in).</summary>
public sealed class QuerySizingTests
{
    private static readonly TimeSpan Target = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan JobTimeout = TimeSpan.FromSeconds(120);

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    [Fact]
    public void The_calls_come_from_the_difference_of_the_two_queries_leaving_their_overhead_out()
    {
        // 15 ms a call and 0.5 s of overhead each: 0.8 s and 2.0 s, so 1.2 s / 80 = 15 ms a call; 10 s is 666 calls.
        Assert.Equal(666, QuerySizing.CallsFor(Target, JobTimeout, S(0.8), S(2.0)));
    }

    [Fact]
    public void A_per_call_estimate_under_2_ms_counts_as_2_ms()
    {
        // The two took the same time (noise): 10 s / 2 ms, not a division by nothing.
        Assert.Equal(5000, QuerySizing.CallsFor(Target, JobTimeout, S(0.1), S(0.1)));
        Assert.Equal(5000, QuerySizing.CallsFor(Target, JobTimeout, S(0.2), S(0.1)));
    }

    [Fact]
    public void The_cap_keeps_the_job_within_half_its_timeout_at_the_large_querys_whole_time_per_call()
    {
        // Big overhead (10 s each) makes the difference small: 0.4 s / 80 = 5 ms, 2000 calls; but 104 ms a call
        // overall caps it at 60 s / 0.104 s = 576.
        Assert.Equal(576, QuerySizing.CallsFor(Target, JobTimeout, S(10), S(10.4)));
    }

    [Fact]
    public void At_least_100_calls_even_when_the_cap_is_under_100()
    {
        // 0.1 s a call overall and a 2 s timeout cap it at 10 calls: the floor wins.
        Assert.Equal(QuerySizing.MinCalls, QuerySizing.CallsFor(Target, S(2), S(9), S(10)));
    }
}
