using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Host.Jobs;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class CheapReadStampTests
{
    private static readonly ActiveReadDocument Bracket = new(@"C:\models\bracket", "", true);
    private static readonly ActiveReadDocument Shaft = new(@"C:\models\shaft", "", true);
    private readonly List<JobFinding> _findings = [];
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void A_pure_query_does_not_sample_solidworks()
    {
        var stamp = new CheapReadStamp(() => throw new InvalidOperationException("Unexpected capture"), _findings);
        stamp.Verify(workSucceeded: true, Ct);
        Assert.Empty(_findings);
    }

    [Fact]
    public void Repeated_kit_calls_collect_two_samples_even_with_many_open_documents()
    {
        var calls = new List<string>();
        var model = StandIn.Create<ModelDoc2>(
            ("GetPathName", _ => Record("path", "")),
            ("GetTitle", _ => Record("title", "Part3")),
            ("get_Visible", _ => Record("visible", true)));
        var app = StandIn.Create<ISldWorks>(
            ("GetDocumentCount", _ => Record("count", 25_000)),
            ("get_ActiveDoc", _ => Record("active", model)));
        var stamp = new CheapReadStamp(() => ReadSessionStamp.Capture(app), _findings);

        stamp.Begin();
        stamp.Begin();
        stamp.Verify(workSucceeded: true, Ct);
        stamp.Verify(workSucceeded: false, Ct);

        Assert.Equal(["count", "active", "path", "title", "visible", "count", "active", "path", "title", "visible"], calls);
        Assert.Empty(_findings);

        object Record(string call, object value)
        {
            calls.Add(call);
            return value;
        }
    }

    [Fact]
    public void A_new_visible_document_may_stay_open_and_active()
    {
        var stamp = Start(new(6, Bracket), new(7, Shaft));

        stamp.Verify(workSucceeded: true, Ct);

        Assert.Collection(_findings,
            finding => Assert.Equal("openDocumentCountChanged", finding.Kind),
            finding =>
            {
                Assert.Equal("activeDocumentChanged", finding.Kind);
                Assert.Equal(Shaft.Path, finding.Path);
            });
    }

    [Fact]
    public void A_switch_with_the_same_count_still_reports_the_latest_untitled_document()
    {
        var stamp = Start(new(6, Bracket), new(6, new("", "Part3", true)));

        stamp.Verify(workSucceeded: true, Ct);

        var finding = Assert.Single(_findings);
        Assert.Equal("activeDocumentChanged", finding.Kind);
        Assert.Contains("Part3", finding.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void A_document_shown_for_the_user_can_remain_active_when_there_was_no_active_document()
    {
        _findings.Add(new("shownForUser", Shaft.Path, "Shown."));
        var stamp = Start(new(1, null), new(1, Shaft));

        stamp.Verify(workSucceeded: true, Ct);

        Assert.Equal("shownForUser", Assert.Single(_findings).Kind);
    }

    [Fact]
    public void An_unexplained_invisible_active_document_fails_without_assuming_ownership()
    {
        var stamp = Start(new(6, Bracket), new(6, Shaft with { Visible = false }));

        Assert.Throws<ReadCleanupVerificationException>(() => stamp.Verify(workSucceeded: true, Ct));

        var finding = Assert.Single(_findings);
        Assert.Equal("activeDocumentUncertain", finding.Kind);
        Assert.Equal(Shaft.Path, finding.Path);
    }

    [Theory]
    [InlineData("ownedDocumentLeftOpen")]
    [InlineData("hiddenCleanupUncertain")]
    [InlineData("visibilityNotRestored")]
    [InlineData("activationUncertain")]
    [InlineData("outsideScopeUncertain")]
    public void A_kit_cleanup_failure_takes_precedence_over_an_observed_switch(string residual)
    {
        _findings.Add(new(residual, Shaft.Path, "Cleanup failed."));
        var stamp = Start(new(6, Bracket), new(7, Shaft));

        Assert.Throws<ReadCleanupVerificationException>(() => stamp.Verify(workSucceeded: true, Ct));

        Assert.Contains(_findings, finding => finding.Kind == residual);
        Assert.Contains(_findings, finding => finding.Kind == "activeDocumentChanged");
    }

    [Fact]
    public void A_missing_final_sample_is_reported_without_overriding_a_failed_or_cancelled_read()
    {
        var calls = 0;
        var stamp = new CheapReadStamp(() => calls++ == 0 ? new(6, Bracket) : throw new InvalidOperationException("Cannot sample"),
            _findings);
        stamp.Begin();

        stamp.Verify(workSucceeded: false, Ct);

        Assert.Equal("readStampUnavailable", Assert.Single(_findings).Kind);
    }

    [Fact]
    public void Cancellation_during_the_final_sample_wins_and_retains_the_cleanup_findings()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var calls = 0;
        var stamp = new CheapReadStamp(() =>
        {
            if (++calls == 1)
                return new(1, Bracket);
            cancel.Cancel();
            return new(2, Shaft with { Visible = false });
        }, _findings);
        stamp.Begin();

        Assert.Throws<OperationCanceledException>(() => stamp.Verify(workSucceeded: true, cancel.Token));

        Assert.Contains(_findings, finding => finding.Kind == "activeDocumentUncertain");
    }

    [Theory]
    [InlineData("lateOutsideScope")]
    [InlineData("priorOwnedDocumentLeftOpen")]
    public void A_reportable_change_does_not_fail_the_read(string findingKind)
    {
        _findings.Add(new(findingKind, Shaft.Path, "Reported."));
        var stamp = Start(new(1, Bracket), new(1, Bracket));

        stamp.Verify(workSucceeded: true, Ct);

        Assert.Equal(findingKind, Assert.Single(_findings).Kind);
    }

    private CheapReadStamp Start(ReadSessionStamp before, ReadSessionStamp after)
    {
        var samples = new Queue<ReadSessionStamp>([before, after]);
        var stamp = new CheapReadStamp(samples.Dequeue, _findings);
        stamp.Begin();
        return stamp;
    }
}
