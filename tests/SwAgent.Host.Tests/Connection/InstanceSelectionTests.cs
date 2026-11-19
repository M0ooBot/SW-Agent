using SwAgent.Core.Ipc;
using SwAgent.Host.Connection;
using Xunit;

namespace SwAgent.Host.Tests.Connection;

/// <summary>
/// Which SolidWorks the attach may bind (SPEC/02 §9.2, §3.3, §2), decided before anything is bound: a
/// pin, other slots' instances, a Debug allow list, and how they combine with the ranking.
/// </summary>
public sealed class InstanceSelectionTests
{
    private static readonly DateTimeOffset Early = new(2026, 11, 18, 7, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Late = new(2026, 11, 18, 9, 0, 0, TimeSpan.Zero);
    private static readonly (int, DateTimeOffset?)[] Two = [(1, Early), (2, Late)];

    private static InstanceSelection Selection(InstanceRef? pinned = null, InstanceRef[]? excluded = null, InstanceRef[]? allowed = null) =>
        new(new SelectionMessage(excluded ?? [], pinned, allowed));

    private static bool? Running(int pid, DateTimeOffset start) => true;

    [Fact]
    public void Without_a_choice_every_moniker_may_be_bound_and_ranked()
    {
        var plan = InstanceRanking.ToBind(Two, InstanceSelection.None, null, Running);
        Assert.Equal([1, 2], plan.Pids);
        Assert.Null(plan.PinnedPid);
        Assert.Null(plan.WaitingReason);
        Assert.Null(plan.Note);
    }

    [Fact]
    public void Another_slots_instance_is_never_bound_and_a_reused_pid_is_not_it()
    {
        var plan = InstanceRanking.ToBind(Two, Selection(excluded: [new(1, Early)]), null, Running);
        Assert.Equal([2], plan.Pids);
        Assert.NotNull(plan.Note);

        var reused = InstanceRanking.ToBind(Two, Selection(excluded: [new(1, Late)]), null, Running);
        Assert.Equal([1, 2], reused.Pids);
    }

    [Fact]
    public void An_allow_list_admits_only_its_instances_and_an_empty_one_nothing()
    {
        Assert.Equal([2], InstanceRanking.ToBind(Two, Selection(allowed: [new(2, Late)]), null, Running).Pids);
        Assert.Empty(InstanceRanking.ToBind(Two, Selection(allowed: []), null, Running).Pids);
        // A start time that cannot be read is never on an allow list.
        Assert.Empty(InstanceRanking.ToBind([(3, null)], Selection(allowed: [new(3, Early)]), null, Running).Pids);
        Assert.False(Selection(allowed: [new(3, Early)]).Admits(3, null));
    }

    [Fact]
    public void A_process_whose_start_time_is_unknown_is_refused_while_its_pid_is_excluded()
    {
        // It may be the other slot's instance (§3.3: never bound); with no exclusion for its pid it is admitted.
        Assert.False(Selection(excluded: [new(3, Early)]).Admits(3, null));
        Assert.True(Selection(excluded: [new(4, Early)]).Admits(3, null));
        Assert.Empty(InstanceRanking.ToBind([(3, null)], Selection(excluded: [new(3, Early)]), null, Running).Pids);
        Assert.Equal([3], InstanceRanking.ToBind([(3, null)], InstanceSelection.None, null, Running).Pids);
    }

    [Fact]
    public void A_pin_binds_only_its_own_process_and_wins_over_the_ranking()
    {
        var plan = InstanceRanking.ToBind(Two, Selection(pinned: new(2, Late)), null, Running);
        Assert.Equal([2], plan.Pids);
        Assert.Equal(2, plan.PinnedPid);
        Assert.Equal(InstanceRanking.ByTray, plan.PinnedBy);

        // Instance 1 has the active document and would rank first; the pin still wins.
        var choice = InstanceRanking.Choose([Candidate(1, active: true), Candidate(2)], plan.PinnedPid, plan.PinnedBy);
        Assert.Equal(2, choice.Chosen?.Pid);
        Assert.Contains("the tray", choice.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_pinned_instance_that_is_still_starting_is_waited_for_without_falling_back()
    {
        var notYet = InstanceRanking.ToBind([(1, Early)], Selection(pinned: new(2, Late)), null, Running);
        Assert.Empty(notYet.Pids);
        Assert.StartsWith("waiting for the pinned SolidWorks (PID 2) to finish starting", notYet.WaitingReason, StringComparison.Ordinal);

        var plan = InstanceRanking.ToBind(Two, Selection(pinned: new(2, Late)), null, Running);
        var choice = InstanceRanking.Choose([Candidate(2) with { StillStarting = true, Started = null }], plan.PinnedPid, plan.PinnedBy);
        Assert.Null(choice.Chosen);
        Assert.StartsWith("waiting for the pinned SolidWorks (PID 2) to finish starting", choice.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_pin_whose_process_has_gone_is_ignored_and_the_ranking_runs()
    {
        var plan = InstanceRanking.ToBind(Two, Selection(pinned: new(7, Late)), null, (pid, _) => pid != 7);
        Assert.Equal([1, 2], plan.Pids);
        Assert.Null(plan.PinnedPid);
        Assert.Contains("no longer runs", plan.Note, StringComparison.Ordinal);
    }

    [Fact]
    public void A_pin_the_allow_list_leaves_out_is_ignored()
    {
        var plan = InstanceRanking.ToBind(Two, Selection(pinned: new(1, Early), allowed: [new(2, Late)]), null, Running);
        Assert.Equal([2], plan.Pids);
        Assert.Null(plan.PinnedPid);
    }

    [Fact]
    public void Sw_pid_wins_over_the_pin_but_not_over_the_exclusions_or_the_allow_list()
    {
        var plan = InstanceRanking.ToBind(Two, Selection(pinned: new(2, Late)), onlyPid: 1, Running);
        Assert.Equal([1], plan.Pids);
        Assert.Equal(1, plan.PinnedPid);
        Assert.Equal(InstanceRanking.BySwPid, plan.PinnedBy);

        Assert.Empty(InstanceRanking.ToBind(Two, Selection(excluded: [new(1, Early)]), onlyPid: 1, Running).Pids);
        Assert.Empty(InstanceRanking.ToBind(Two, Selection(allowed: [new(2, Late)]), onlyPid: 1, Running).Pids);
    }

    [Fact]
    public void The_selection_state_hands_back_what_it_replaced()
    {
        var state = new SelectionState();
        Assert.Same(InstanceSelection.None, state.Current);
        var next = Selection(pinned: new(2, Late));
        Assert.Same(InstanceSelection.None, state.Set(next));
        Assert.Same(next, state.Current);
        Assert.Contains("pinned=2@", next.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_refused_switch_puts_back_the_pin_and_allow_list_but_keeps_the_new_exclusions()
    {
        var previous = Selection(pinned: new(1, Early), excluded: [new(3, Early)], allowed: [new(1, Early), new(2, Late)]);
        var state = new SelectionState(previous);
        var refused = Selection(pinned: new(2, Late), excluded: [new(4, Late)], allowed: [new(2, Late)]);
        state.Set(refused);

        Assert.True(state.Restore(refused, previous));
        var now = state.Current;
        Assert.Equal(new InstanceRef(1, Early), now.Pinned);
        Assert.Equal([new InstanceRef(1, Early), new InstanceRef(2, Late)], now.AllowedOnly!.OrderBy(r => r.Pid));
        Assert.Equal([new InstanceRef(4, Late)], now.Excluded); // another slot's now: never ranked again
        Assert.False(now.Admits(4, Late));

        // A newer choice that came meanwhile is never undone.
        var newer = Selection();
        state.Set(newer);
        Assert.False(state.Restore(refused, previous));
        Assert.Same(newer, state.Current);
    }

    private static InstanceCandidate Candidate(int pid, bool active = false) =>
        new(pid, "34.0.0", active, Early.AddMinutes(pid));
}
