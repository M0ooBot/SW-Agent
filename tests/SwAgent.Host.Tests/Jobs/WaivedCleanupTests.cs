using SwAgent.Core.Ipc;
using Xunit;
using static SwAgent.Host.Jobs.AgentDocuments;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>
/// SPEC/11 §6.6 item 2: when a waived cleanup asks before closing an agent-made document, when SW-Agent may count a job's notices as
/// its own, and which documents a recycled worker adopts. Closing asks only for unsaved work SW-Agent cannot show is its own; a hand
/// edit before an agent job is never laundered into the job; and a title two documents share adopts nothing.
/// </summary>
public sealed class WaivedCleanupTests
{
    private static DispositionEvidence Evidence(bool dirty = true, NoticeCoverage coverage = NoticeCoverage.Complete, string? gap = null,
        bool unattributed = false, string? first = null, string? drift = null, bool mismatch = false, bool copyFailed = false) =>
        new(dirty, coverage, gap, unattributed, first, drift, mismatch, copyFailed);

    [Fact]
    public void SW_Agents_own_unproven_part_closes_without_a_question() =>
        Assert.Null(DiscardReasons(Evidence()));

    [Theory]
    [InlineData(false, "no change notices")]
    [InlineData(true, "cannot tell your edits from its own: its change notices stopped arriving (handler threw)")]
    public void Missing_or_incomplete_notices_ask_for_a_dirty_part(bool incomplete, string reason)
    {
        var coverage = incomplete ? NoticeCoverage.Incomplete : NoticeCoverage.Missing;
        var reasons = DiscardReasons(Evidence(coverage: coverage, gap: coverage == NoticeCoverage.Incomplete ? "its change notices stopped arriving (handler threw)" : null));
        Assert.Contains(reasons!, text => text.Contains(reason, StringComparison.Ordinal));
        // A clean part loses nothing when it closes, so nothing is asked.
        Assert.Null(DiscardReasons(Evidence(dirty: false, coverage: coverage, gap: "x")));
    }

    [Fact]
    public void A_notice_no_SW_Agent_job_made_asks_and_names_the_first_notice()
    {
        Assert.Contains("first notice: a feature, dimension, property, undo or redo change",
            Assert.Single(DiscardReasons(Evidence(unattributed: true, first: "a feature, dimension, property, undo or redo change"))!), StringComparison.Ordinal);
        Assert.Contains("after SW-Agent's last edit", Assert.Single(DiscardReasons(Evidence(unattributed: true))!), StringComparison.Ordinal);
    }

    [Fact]
    public void A_state_drift_no_notice_explains_asks()
    {
        // A geometry edit SolidWorks raised no notice for still moves the update stamp.
        var reason = Assert.Single(DiscardReasons(Evidence(drift: "update stamp 102 to 117"))!);
        Assert.Contains("update stamp 102 to 117", reason, StringComparison.Ordinal);
        Assert.Contains("no change notice explains it", reason, StringComparison.Ordinal);
        // With notices that already explain the change, the drift is not a second reason.
        Assert.Single(DiscardReasons(Evidence(unattributed: true, drift: "update stamp 102 to 117"))!);
    }

    [Fact]
    public void A_content_mismatch_asks_only_when_nothing_else_explains_it()
    {
        Assert.Contains("no longer matches", Assert.Single(DiscardReasons(Evidence(mismatch: true))!), StringComparison.Ordinal);
        Assert.DoesNotContain(DiscardReasons(Evidence(drift: "configuration 'A' to 'B'", mismatch: true))!,
            text => text.Contains("no longer matches", StringComparison.Ordinal));
    }

    [Fact]
    public void A_failed_copy_asks_even_for_a_clean_part()
    {
        var reasons = DiscardReasons(Evidence(dirty: false, copyFailed: true))!;
        Assert.Contains("No copy of it could be saved", Assert.Single(reasons), StringComparison.Ordinal);
        Assert.Equal(3, DiscardReasons(Evidence(coverage: NoticeCoverage.Incomplete, gap: "its change notices exceeded their limit",
            drift: "update stamp 1 to 2", copyFailed: true))!.Length);
    }

    [Fact]
    public void Every_reason_fits_the_plan_limits()
    {
        var reasons = DiscardReasons(Evidence(coverage: NoticeCoverage.Incomplete, gap: new string('x', 220), drift: "update stamp 1 to 2", copyFailed: true))!;
        Assert.InRange(reasons.Length, 1, 4);
        Assert.All(reasons, reason => Assert.InRange(reason.Length, 1, 512));
    }

    [Theory]
    [InlineData(0L, 0L, 3L, true)] // a fresh artifact's first agent edit
    [InlineData(3L, 3L, 5L, true)] // a later edit after an attributed one
    [InlineData(2L, 0L, 5L, false)] // a hand edit came before the job: never laundered
    [InlineData(4L, 3L, 6L, false)]
    public void Only_notices_since_the_last_attributed_count_are_attributed(long start, long attributed, long now, bool expected) =>
        Assert.Equal(expected, OwnedArtifactRules.ShouldAttribute(start, attributed, now));

    [Fact]
    public void Missing_or_incomplete_notices_are_never_attributed()
    {
        Assert.False(OwnedArtifactRules.ShouldAttribute(null, 0, 3));
        Assert.False(OwnedArtifactRules.ShouldAttribute(0, 0, null));
    }

    [Fact]
    public void State_drift_names_the_stamp_configuration_and_save_flag()
    {
        var recorded = State("Part3", stamp: 102, dirty: false);
        Assert.Null(StateDriftOf(recorded, recorded));
        Assert.Null(StateDriftOf(State("Part3", stamp: 102, dirty: true), State("Part3", stamp: 102, dirty: false)));
        var drift = StateDriftOf(recorded, State("Part3", stamp: 117, dirty: true, configuration: "Other"))!;
        Assert.Contains("update stamp 102 to 117", drift, StringComparison.Ordinal);
        Assert.Contains("configuration 'Default' to 'Other'", drift, StringComparison.Ordinal);
        Assert.Contains("unsaved changes", drift, StringComparison.Ordinal);
    }

    private static AgentDocumentState State(string title, int stamp = 5, bool dirty = true, string configuration = "Default", int type = 1,
        bool visible = true, string path = "", string? reference = null) =>
        new(reference ?? "document:" + title.ToLowerInvariant(), path, title, configuration, dirty, stamp, type, visible);

    private static AgentDocumentArtifact Artifact(string id, string title, int type = 1) =>
        new("artifact:" + id.PadLeft(32, '0'), "c_00000000000000000000000001", State(title, type: type, reference: "document:old-" + id));

    [Fact]
    public void A_recycled_worker_adopts_an_artifact_by_its_unique_untitled_title_and_type()
    {
        var adopted = Assert.Single(MatchInherited([Artifact("1", "Part7")], [State("Part7"), State("Part8")], [], []));
        Assert.Equal("document:part7", adopted.Document.DocumentRef);
    }

    [Fact]
    public void A_shared_title_a_claimed_document_a_known_artifact_or_another_type_adopts_nothing()
    {
        // Two open untitled documents with the title (titles compare without case).
        Assert.Empty(MatchInherited([Artifact("1", "Part7")], [State("Part7"), State("PART7", reference: "document:other")], [], []));
        // Two inherited artifacts claim the same document.
        Assert.Empty(MatchInherited([Artifact("1", "Part7"), Artifact("2", "Part7")], [State("Part7")], [], []));
        // A document another artifact already owns, or an artifact this worker knows.
        Assert.Empty(MatchInherited([Artifact("1", "Part7")], [State("Part7")], [], ["document:part7"]));
        Assert.Empty(MatchInherited([Artifact("1", "Part7")], [State("Part7")], [Artifact("1", "Part7").ArtifactRef], []));
        // A hidden, saved or other-type document with the title.
        Assert.Empty(MatchInherited([Artifact("1", "Part7")], [State("Part7", visible: false)], [], []));
        Assert.Empty(MatchInherited([Artifact("1", "Part7")], [State("Part7", path: @"C:\parts\Part7.SLDPRT")], [], []));
        Assert.Empty(MatchInherited([Artifact("1", "Part7", type: 2)], [State("Part7")], [], []));
    }
}
