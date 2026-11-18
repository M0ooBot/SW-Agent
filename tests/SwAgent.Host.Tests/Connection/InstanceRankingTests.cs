using SwAgent.Host.Connection;
using Xunit;

namespace SwAgent.Host.Tests.Connection;

/// <summary>Which SolidWorks the worker attaches to (DESIGN.md §7.2, SPEC/01 §5.2), over fake ROT entries.</summary>
public sealed class InstanceRankingTests
{
    private static readonly DateTimeOffset Early = new(2026, 11, 18, 7, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Late = Early.AddHours(1);

    [Theory]
    [InlineData("SolidWorks_PID_1234", 1234)]
    [InlineData("!SolidWorks_PID_1234", 1234)]
    [InlineData("!solidworks_pid_77", 77)]
    public void Monikers_name_their_process(string displayName, int pid)
    {
        Assert.True(RotMonikers.TryParsePid(displayName, out var parsed));
        Assert.Equal(pid, parsed);
        Assert.Equal("SolidWorks_PID_" + pid, RotMonikers.NameOf(pid));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("SolidWorks_PID_")]
    [InlineData("SolidWorks_PID_12a")]
    [InlineData("SolidWorks_PID_-5")]
    [InlineData("SolidWorks_PID_0")]
    [InlineData("SolidWorks_PID_99999999999")]
    [InlineData("SolidWorks_PID_ 12")]
    [InlineData("!!SolidWorks_PID_12")]
    [InlineData("SldWorks.Application")]
    [InlineData("clsid:{afbec3b2-0000}")]
    public void Anything_else_is_not_a_solidworks_moniker(string? displayName) =>
        Assert.False(RotMonikers.TryParsePid(displayName, out _));

    [Fact]
    public void An_active_document_wins_over_a_newer_revision()
    {
        var choice = InstanceRanking.Choose([
            Candidate(1, "34.1.1", active: false),
            Candidate(2, "33.0.0", active: true),
        ]);
        Assert.Equal(2, choice.Chosen?.Pid);
    }

    [Fact]
    public void Then_the_highest_revision_compared_as_numbers()
    {
        var choice = InstanceRanking.Choose([
            Candidate(1, "34.0.0"),
            Candidate(2, "34.10.0"),
            Candidate(3, "34.9.5"),
        ]);
        Assert.Equal(2, choice.Chosen?.Pid);
    }

    [Fact]
    public void Then_the_longest_running_then_the_lowest_pid()
    {
        Assert.Equal(2, InstanceRanking.Choose([Candidate(1, "34.0.0", started: Late), Candidate(2, "34.0.0", started: Early)]).Chosen?.Pid);
        Assert.Equal(3, InstanceRanking.Choose([Candidate(4, "34.0.0"), Candidate(3, "34.0.0")]).Chosen?.Pid);
    }

    [Fact]
    public void Older_than_2024_unreadable_or_unanswered_instances_are_never_chosen()
    {
        var choice = InstanceRanking.Choose([
            Candidate(1, "31.5.0", active: true),
            Candidate(2, "beta", active: true),
            Candidate(3, null, active: true, problem: "RPC_E_CALL_REJECTED"),
            Candidate(4, "34.0.0", active: true, noStartTime: true),
            Candidate(5, "32.5.0"),
        ]);
        Assert.Equal(5, choice.Chosen?.Pid);
        Assert.Equal("the only usable instance (of 5)", choice.Reason);
    }

    [Fact]
    public void An_instance_still_starting_is_not_chosen_until_its_start_up_completes()
    {
        var starting = Candidate(1, "34.0.0", active: true, stillStarting: true);
        var choice = InstanceRanking.Choose([starting, Candidate(2, "32.5.0")]);
        Assert.Equal(2, choice.Chosen?.Pid);

        var pinned = InstanceRanking.Choose([starting], pinnedPid: 1);
        Assert.Null(pinned.Chosen);
        Assert.Contains("is still starting", pinned.Reason, StringComparison.Ordinal);
        Assert.Equal(1, InstanceRanking.Choose([starting with { StillStarting = false }], pinnedPid: 1).Chosen?.Pid);
    }

    [Fact]
    public void Nothing_usable_says_why_for_each()
    {
        var choice = InstanceRanking.Choose([Candidate(1, "31.0.0"), Candidate(2, null, problem: "busy")]);
        Assert.Null(choice.Chosen);
        Assert.Contains("PID 1 is revision 31.0.0", choice.Reason, StringComparison.Ordinal);
        Assert.Contains("PID 2 did not answer: busy", choice.Reason, StringComparison.Ordinal);
        Assert.Null(InstanceRanking.Choose([]).Chosen);
    }

    [Fact]
    public void A_pinned_pid_overrides_the_ranking_but_not_the_usability_rules()
    {
        IReadOnlyCollection<InstanceCandidate> candidates = [Candidate(1, "34.0.0", active: true), Candidate(2, "33.0.0"), Candidate(3, "30.0.0")];
        Assert.Equal(2, InstanceRanking.Choose(candidates, pinnedPid: 2).Chosen?.Pid);
        Assert.Null(InstanceRanking.Choose(candidates, pinnedPid: 3).Chosen);
        var missing = InstanceRanking.Choose(candidates, pinnedPid: 9);
        Assert.Null(missing.Chosen);
        Assert.Contains("--sw-pid", missing.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("34.0.0", new[] { 34, 0, 0 })]
    [InlineData(" 32.5 ", new[] { 32, 5 })]
    public void Revisions_parse_as_numbers(string text, int[] expected) =>
        Assert.Equal(expected, InstanceRanking.ParseRevision(text));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("34..0")]
    [InlineData("34.x")]
    [InlineData("-1.0")]
    public void Unreadable_revisions_do_not_parse(string? text) => Assert.Null(InstanceRanking.ParseRevision(text));

    private static InstanceCandidate Candidate(
        int pid, string? revision, bool active = false, DateTimeOffset? started = null, string? problem = null, bool noStartTime = false, bool stillStarting = false) =>
        new(pid, revision, active, noStartTime ? null : started ?? Early, problem, stillStarting);
}
