using System.Runtime.InteropServices;
using SwAgent.Core.Journal;
using SwAgent.Host.Documents;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Documents;

/// <summary>Which failure a restore reports: a lost SolidWorks wins over whatever failed before it.</summary>
public sealed class VisibilityRestorerTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 18, 8, 0, 0, TimeSpan.Zero);
    private readonly List<string> _events = [];
    private readonly UnrestoredVisibility _unrestored = new();

    [Fact]
    public void A_disconnect_after_another_failure_is_the_failure_reported()
    {
        // Review leftover: the read must end sw_lost, not with the earlier non-COM failure.
        var restorer = Restorer((_, type) => throw (type == 1
            ? new InvalidCastException("not a COM failure")
            : Marshal.GetExceptionForHR(unchecked((int)0x80010108))!));

        var failure = restorer.Restore([Entry("v1", 1), Entry("v2", 2), Entry("v3", 3)]);

        var com = Assert.IsType<COMException>(failure);
        Assert.Equal(unchecked((int)0x80010108), com.HResult);
        Assert.Equal(3, _unrestored.Entries.Count); // all three stay on record
    }

    [Fact]
    public void Without_a_disconnect_the_first_failure_is_reported_and_the_rest_are_set_back()
    {
        var set = new List<int>();
        var restorer = Restorer((_, type) =>
        {
            if (type != 3)
                throw new InvalidOperationException($"type {type} (test)");
            set.Add(type);
        });

        var failure = restorer.Restore([Entry("v1", 1), Entry("v2", 2), Entry("v3", 3)]);

        Assert.Equal("type 1 (test)", Assert.IsType<InvalidOperationException>(failure).Message);
        Assert.Equal([3], set);
        Assert.Equal([1, 2], _unrestored.Entries.Select(e => e.Type).Order());
    }

    [Fact]
    public void A_retry_that_meets_a_disconnect_says_so()
    {
        _unrestored.Add(Entry("v1", 1));
        var restorer = Restorer((_, _) => throw Marshal.GetExceptionForHR(unchecked((int)0x800706BA))!); // RPC_S_SERVER_UNAVAILABLE

        Assert.Equal(OutstandingVisibility.SolidWorksLost, restorer.RetryOutstanding());
    }

    [Fact]
    public void A_retry_reports_what_is_still_outstanding_or_that_all_is_back()
    {
        _unrestored.Add(Entry("v1", 1));
        Assert.Equal(OutstandingVisibility.StillOutstanding, Restorer((_, _) => throw new InvalidOperationException("refused (test)")).RetryOutstanding());
        Assert.Equal(OutstandingVisibility.AllBack, Restorer((_, _) => { }).RetryOutstanding());
    }

    private VisibilityRestorer Restorer(Action<bool, int> setVisible) =>
        new(setVisible, new RecordingJournal(_events), _unrestored, new TestLog(), "hidden");

    private static DocumentVisibleEntry Entry(string id, int type) => new(id, At, type, true);
}
