using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Core.Tests.Ipc;

/// <summary>SPEC/11 §9 item 4: the counts <c>--timing-report</c> and the monitor read from the timing log.</summary>
public sealed class SafetyTallyTests
{
    [Fact]
    public void Timing_log_lines_count_each_change_read_and_advisory_once_by_rule()
    {
        var tally = new SafetyTally();
        string[] lines =
        [
            """{"kind":"flag","flag":"direct_com","sourceId":"a1","client":"codex"}""",
            """{"kind":"flag","flag":"direct_com","sourceId":"a1","client":"codex"}""",
            """{"kind":"flag","flag":"direct_com","sourceId":"a2"}""",
            """{"kind":"safety","event":"waived_change","id":"c_1","ruleIds":["scope.step-equations","scope.live-target-hidden"]}""",
            """{"kind":"safety","event":"waived_change","id":"c_1","ruleIds":["scope.step-equations","scope.live-target-hidden"]}""",
            """{"kind":"safety","event":"waived_change","id":"c_2","ruleIds":["scope.step-equations","scope.step-equations"]}""",
            """{"kind":"safety","event":"observed_read","id":"j_1","ruleIds":["mode.observed-read"]}""",
        ];
        Assert.All(lines, line => Assert.True(tally.TryAddLine(line)));

        // Not safety measures: a call, another flag, an unknown event, a torn line.
        Assert.False(tally.TryAddLine("""{"tool":"sw_query","totalMs":4,"time":"2026-12-06T12:00:00Z"}"""));
        Assert.False(tally.TryAddLine("""{"kind":"flag","flag":"queue_wait"}"""));
        Assert.False(tally.TryAddLine("""{"kind":"safety","event":"other","id":"x"}"""));
        Assert.False(tally.TryAddLine("""{"kind":"safety","event":"waived_change","id":"c_3","ruleIds":["""));

        var day = new DateOnly(2026, 12, 6);
        var counts = tally.Snapshot(day);
        Assert.Equal((day, 2L, 2L, 1L), (counts.Day, counts.DirectCom, counts.WaivedChanges, counts.ObservedReads));
        Assert.Equal([new MonitorRuleCount("scope.step-equations", 2), new MonitorRuleCount("scope.live-target-hidden", 1)], counts.Waived);
        Assert.Equal([new MonitorRuleCount("mode.observed-read", 1)], counts.Observed);

        var report = tally.Render();
        Assert.Matches(@"direct-COM advisories\s+2", report);
        Assert.Matches(@"waived changes\s+2", report);
        Assert.Matches(@"  scope\.step-equations\s+2", report);
        Assert.Matches(@"observed reads\s+1", report);
    }

    [Fact]
    public void An_advisory_without_a_source_id_always_counts_and_an_empty_tally_still_reports_its_rows()
    {
        var tally = new SafetyTally();
        Assert.True(tally.AddDirectCom(null));
        Assert.True(tally.AddDirectCom(null));
        Assert.Equal(2, tally.DirectCom);

        var empty = new SafetyTally().Render();
        Assert.Matches(@"direct-COM advisories\s+0", empty);
        Assert.Matches(@"waived changes\s+0", empty);
        Assert.Matches(@"observed reads\s+0", empty);
    }
}
