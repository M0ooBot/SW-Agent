using SwAgent.Core.Logging;
using Xunit;

namespace SwAgent.Core.Tests.Logging;

/// <summary>The worker's and the bridge's log lines: one per event, whatever the detail holds.</summary>
public sealed class LogLineTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 18, 20, 23, 22, 772, TimeSpan.Zero);

    [Fact]
    public void An_event_is_time_process_name_and_detail_on_one_line() =>
        Assert.Equal("2026-11-18T20:23:22.772Z [42] job.done j_1 run=3ms" + Environment.NewLine, LogLine.Format(At, 42, "job.done", "j_1 run=3ms"));

    [Fact]
    public void A_detail_that_spans_lines_is_joined_so_the_event_stays_one_line()
    {
        var detail = "j_1 Query: rejected_symbol: The query uses what a read-only query may not:\n  line 1, column 1: `typeof` is not allowed in a query\r\nA query may use Kit.Read.\n";

        var line = LogLine.Format(At, 42, "job.failed", detail);

        Assert.Equal(
            "2026-11-18T20:23:22.772Z [42] job.failed j_1 Query: rejected_symbol: The query uses what a read-only query may not: | line 1, column 1: `typeof` is not allowed in a query | A query may use Kit.Read." + Environment.NewLine,
            line);
    }

    [Theory]
    [InlineData("\v")]
    [InlineData("\f")]
    [InlineData("\u0085")]
    [InlineData("\u2028")]
    [InlineData("\u2029")]
    public void Every_kind_of_line_break_is_joined(string lineBreak) =>
        Assert.Equal("2026-11-18T20:23:22.772Z [42] job.failed a | b" + Environment.NewLine, LogLine.Format(At, 42, "job.failed", "a" + lineBreak + "b"));

    [Fact]
    public void An_empty_detail_leaves_no_trailing_space() =>
        Assert.Equal("2026-11-18T20:23:22.772Z [42] worker.exit" + Environment.NewLine, LogLine.Format(At, 42, "worker.exit", ""));
}
