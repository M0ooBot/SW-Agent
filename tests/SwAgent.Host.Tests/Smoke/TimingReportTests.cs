using SwAgent.Smoke;
using Xunit;

namespace SwAgent.Host.Tests.Smoke;

public sealed class TimingReportTests
{
    private static string Line(string job, string route, long snippet, long backup, string members) =>
        $$"""
        {"time":"2026-12-24T10:00:00+00:00","tool":"sw_run_snippet","outcome":"ok","totalMs":{{snippet + backup}},"jobId":"{{job}}","workerJobId":"{{job}}","isWorkerObservation":true,"workerMs":{{snippet + backup}},"route":"{{route}}","phases":[{"name":"backup","ms":{{backup}}},{"name":"snippet","ms":{{snippet}}}],"calls":[{{members}}]}
        """.Trim();

    [Fact]
    public void Writes_are_summarised_per_route_with_median_p90_and_the_costliest_members()
    {
        var lines = Enumerable.Range(1, 10).Select(i => Line("j" + i, "agent-v1/LiveEdit", i * 100, 50,
            """{"member":"IModelDoc2.ForceRebuild3","count":2,"ms":40}""")).Append(
            Line("k", "unrestricted", 7, 1, """{"member":"ISldWorks.OpenDoc6","count":1,"ms":900}""")).Append(
            // A line from an older bridge has no route, phases or calls.
            """{"time":"2026-12-24T10:00:00+00:00","tool":"sw_query","outcome":"ok","totalMs":5}""");

        var report = TimingReport.Render(lines, slowest: 0, out var skipped);

        Assert.Equal(0, skipped);
        Assert.Contains("agent-v1/LiveEdit: 10 job(s)", report, StringComparison.Ordinal);
        Assert.Matches(@"snippet\s+550\s+900", report);
        Assert.Matches(@"backup\s+50\s+50", report);
        Assert.Matches(@"worker total\s+600\s+950", report);
        Assert.Contains("unrestricted: 1 job(s)", report, StringComparison.Ordinal);
        Assert.Matches(@"ISldWorks\.OpenDoc6\s+1\s+900[\s\S]*IModelDoc2\.ForceRebuild3\s+20\s+400", report);
    }

    [Fact]
    public void Writes_without_phases_are_counted_and_kept_out_of_the_figures()
    {
        string Unanswered(string job, string route) =>
            $$"""
            {"time":"2026-12-24T10:00:00+00:00","tool":"sw_run_snippet","outcome":"sw_lost","totalMs":600000,"jobId":"{{job}}","workerJobId":"{{job}}","isWorkerObservation":true,"route":"{{route}}"}
            """.Trim();

        var report = TimingReport.Render([Line("a", "unrestricted", 100, 0, ""), Unanswered("b", "unrestricted"),
            Unanswered("c", "agent-v1/LiveEdit")], slowest: 0, out var skipped);

        Assert.Equal(0, skipped);
        Assert.Contains("unrestricted: 1 job(s), 1 without phases (not in the figures; median 600000 ms", report, StringComparison.Ordinal);
        Assert.Contains("agent-v1/LiveEdit: 0 job(s), 1 without phases", report, StringComparison.Ordinal);
        Assert.Matches(@"worker total\s+100\s+100", report);
    }

    [Fact]
    public void A_log_with_no_writes_has_no_write_section()
    {
        var report = TimingReport.Render(["""{"time":"2026-12-24T10:00:00+00:00","tool":"sw_query","outcome":"ok","totalMs":5}"""], 0, out _);

        Assert.DoesNotContain("Writes:", report, StringComparison.Ordinal);
    }
}
