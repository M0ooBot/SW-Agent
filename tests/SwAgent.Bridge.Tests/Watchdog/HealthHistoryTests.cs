using SwAgent.Bridge.Watchdog;
using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Bridge.Tests.Watchdog;

/// <summary>The bounded health history the bridge keeps from watchdog reports, job faults and Application-log reports (issue #12).</summary>
public sealed class HealthHistoryTests
{
    private const int Pid = 4242;
    private const string RollbackText = "One of the components of this assembly is in rollback state. The assembly is inaccessible now.";
    private static readonly DateTimeOffset Started = new(2026, 11, 26, 22, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset T0 = new(2026, 11, 26, 23, 19, 30, TimeSpan.Zero);
    private static readonly InstanceRef Instance = new(Pid, Started);

    private static HealthHistory Attached()
    {
        var history = new HealthHistory();
        Assert.False(history.Attach(Instance)); // nothing to clear yet
        return history;
    }

    private static WatchdogReport Seen(DateTimeOffset at, bool hung = false, SeenDialog? dialog = null, int? pid = Pid) => new(dialog, hung, at, pid);

    [Fact]
    public void Nothing_seen_is_ok_with_no_warnings()
    {
        var report = new HealthHistory().Report(T0);
        Assert.Equal((HealthState.Ok, (InstanceRef?)null), (report.State, report.Instance));
        Assert.Empty(report.Warnings);
        Assert.Equal((HealthState.Ok, Instance), (Attached().Report(T0).State, Attached().Report(T0).Instance));
    }

    [Fact]
    public void A_hang_window_is_kept_with_its_start_end_and_pid_after_the_frame_answers_again()
    {
        var history = Attached();
        var opened = Assert.Single(history.Observe(Seen(T0, hung: true)));
        Assert.True(opened.Ongoing);
        Assert.Equal((HealthKind.Hang, T0, Pid), (opened.Kind, opened.At, opened.Pid));
        Assert.Empty(history.Observe(Seen(T0.AddSeconds(2), hung: true))); // still the same window

        var closed = Assert.Single(history.Observe(Seen(T0.AddSeconds(4))));
        Assert.Equal(T0.AddSeconds(4), closed.Until);
        Assert.False(closed.Ongoing);
        Assert.Contains("did not respond for 4 s", closed.Message, StringComparison.Ordinal);

        var report = history.Report(T0.AddMinutes(1));
        Assert.Equal(HealthState.Warning, report.State); // a hang alone does not call for a restart: a long rebuild hangs too
        Assert.Null(report.RestartReason);
        Assert.Equal(closed, Assert.Single(report.Warnings));
    }

    [Fact]
    public void A_hang_ends_when_the_watchdog_stops_watching_that_process()
    {
        var history = Attached();
        history.Observe(Seen(T0, hung: true));
        var closed = Assert.Single(history.Observe(Seen(T0.AddSeconds(9), pid: null))); // the process went away
        Assert.Equal(T0.AddSeconds(9), closed.Until);

        history.Observe(Seen(T0.AddSeconds(10), hung: true));
        Assert.Equal(T0.AddSeconds(11), Assert.Single(history.Observe(Seen(T0.AddSeconds(11), hung: true, pid: Pid + 1))).Until);
        Assert.Equal(2, history.Report(T0.AddSeconds(12)).Warnings.Count);
    }

    [Fact]
    public void Reports_about_another_process_or_before_any_attach_record_nothing()
    {
        Assert.Empty(new HealthHistory().Observe(Seen(T0, hung: true, dialog: Rollback(T0))));
        var history = Attached();
        Assert.Empty(history.Observe(Seen(T0, hung: true, dialog: Rollback(T0), pid: Pid + 1)));
        Assert.Empty(history.Report(T0).Warnings);
    }

    [Fact]
    public void The_rollback_lock_dialog_is_kept_once_with_its_text_and_calls_for_a_restart_after_it_closes()
    {
        var history = Attached();
        var dialog = Rollback(T0);
        var warning = Assert.Single(history.Observe(Seen(T0.AddSeconds(1), dialog: dialog)));
        Assert.Equal((HealthKind.Dialog, T0, Pid, "assembly-rollback-lock"), (warning.Kind, warning.At, warning.Pid, warning.Pattern));
        Assert.Equal(("SOLIDWORKS", RollbackText), (warning.Title, warning.Text));
        Assert.Empty(history.Observe(Seen(T0.AddSeconds(3), dialog: dialog))); // the same dialog again
        Assert.Empty(history.Observe(Seen(T0.AddSeconds(5)))); // it closed: the entry stays

        var report = history.Report(T0.AddMinutes(5));
        Assert.Equal(HealthState.RestartRecommended, report.State);
        Assert.Equal(warning, report.RestartReason);
    }

    [Fact]
    public void A_dialog_matched_on_its_title_gets_its_text_when_the_reader_has_it()
    {
        var history = Attached();
        var pending = new SeenDialog(0x2001, "The assembly is inaccessible", null, T0);
        Assert.Null(Assert.Single(history.Observe(Seen(T0, dialog: pending))).Text);
        var told = Assert.Single(history.Observe(Seen(T0.AddSeconds(1), dialog: pending with { Text = RollbackText })));
        Assert.Equal(RollbackText, told.Text);
        Assert.Equal(RollbackText, Assert.Single(history.Report(T0).Warnings).Text);
    }

    [Fact]
    public void An_ordinary_dialog_is_not_a_health_warning()
    {
        var history = Attached();
        Assert.Empty(history.Observe(Seen(T0, dialog: new SeenDialog(0x2001, "SOLIDWORKS", "Rebuild errors occurred.", T0))));
        Assert.Empty(history.Observe(Seen(T0, dialog: new SeenDialog(0x2002, "System Options - General", null, T0))));
        Assert.Equal(HealthState.Ok, history.Report(T0).State);
    }

    [Fact]
    public void Another_solidworks_attached_clears_the_history_and_the_same_one_keeps_it()
    {
        var history = Attached();
        history.Observe(Seen(T0, dialog: Rollback(T0)));
        Assert.False(history.Attach(Instance with { })); // the same process again (a worker restart)
        Assert.Single(history.Report(T0).Warnings);

        Assert.True(history.Attach(Instance with { Start = Started.AddSeconds(1) })); // the PID reused by another process
        Assert.Empty(history.Report(T0).Warnings);
        history.Observe(Seen(T0, dialog: Rollback(T0)));
        Assert.True(history.Attach(new InstanceRef(Pid + 1, Started)));
        var report = history.Report(T0);
        Assert.Equal((HealthState.Ok, new InstanceRef(Pid + 1, Started)), (report.State, report.Instance));
        // A dialog seen for the old process again is the new history's business only if it is about the new process.
        Assert.Empty(history.Observe(Seen(T0, dialog: Rollback(T0))));
    }

    [Fact]
    public void A_fault_is_sticky_for_its_solidworks_and_follows_it()
    {
        var history = Attached();
        var fault = history.RecordFault(Instance, T0, "j_1")!;
        Assert.Equal((HealthKind.Fault, T0, Pid), (fault.Kind, fault.At, fault.Pid));
        Assert.Contains("0x80010105", fault.Message, StringComparison.Ordinal);
        Assert.Contains("j_1", fault.Message, StringComparison.Ordinal);
        history.Observe(Seen(T0.AddSeconds(1), hung: true));
        history.Observe(Seen(T0.AddSeconds(2)));
        var report = history.Report(T0.AddHours(1));
        Assert.Equal(HealthState.RestartRecommended, report.State);
        Assert.Equal(fault, report.RestartReason);

        // A fault reported for a SolidWorks the history is not about (no longer attached) is not this one's.
        Assert.Null(history.RecordFault(new InstanceRef(Pid + 1, Started), T0, "j_2"));
        Assert.Equal(Instance, history.Report(T0).Instance);
        Assert.Equal(2, history.Report(T0).Warnings.Count);

        // Before any attach, the fault's SolidWorks is the one the history is about.
        var fresh = new HealthHistory();
        Assert.NotNull(fresh.RecordFault(Instance, T0, "j_3"));
        Assert.Equal(Instance, fresh.Instance);
    }

    [Fact]
    public void A_finished_hang_stops_counting_toward_the_state_after_a_while_but_stays_listed()
    {
        var history = Attached();
        history.Observe(Seen(T0, hung: true));
        history.Observe(Seen(T0.AddSeconds(8)));
        Assert.Equal(HealthState.Warning, history.Report(T0.AddSeconds(8) + HealthHistory.RecentHangs).State);
        var later = history.Report(T0.AddSeconds(9) + HealthHistory.RecentHangs);
        Assert.Equal(HealthState.Ok, later.State);
        Assert.Single(later.Warnings);

        history.Observe(Seen(T0.AddHours(1), hung: true)); // an ongoing hang always counts
        Assert.Equal(HealthState.Warning, history.Report(T0.AddHours(3)).State);
    }

    [Fact]
    public void A_window_handle_reused_by_a_later_dialog_is_a_new_entry_but_a_missed_poll_is_not()
    {
        var history = Attached();
        Assert.Single(history.Observe(Seen(T0, dialog: Rollback(T0))));
        history.Observe(Seen(T0.AddMinutes(10), hung: true, dialog: Rollback(T0))); // still up, long after
        history.Observe(Seen(T0.AddMinutes(10).AddSeconds(1), dialog: Rollback(T0)));
        Assert.Empty(history.Observe(Seen(T0.AddMinutes(11)))); // one poll missed it
        Assert.Empty(history.Observe(Seen(T0.AddMinutes(11).AddSeconds(1), dialog: Rollback(T0.AddMinutes(11).AddSeconds(1))))); // its since restarted
        Assert.Single(history.Report(T0.AddMinutes(12)).Warnings, w => w.Kind == HealthKind.Dialog);

        history.Observe(Seen(T0.AddMinutes(12)));
        var later = T0.AddMinutes(12) + HealthHistory.DialogGap + TimeSpan.FromSeconds(1);
        Assert.Single(history.Observe(Seen(later, dialog: Rollback(later)))); // the handle reused by a new box
        Assert.Equal(2, history.Report(later).Warnings.Count(w => w.Kind == HealthKind.Dialog));
    }

    [Fact]
    public void A_full_history_never_drops_the_entry_just_recorded()
    {
        var history = Attached();
        for (var i = 0; i < HealthHistory.Capacity; i++)
            history.RecordFault(Instance, T0.AddSeconds(i), $"j_{i}");
        var report = history.RecordAppEvent(new AppEvent(9, AppEvent.ApplicationHang, T0.AddHours(1), Pid, Started, null, null));
        var warnings = history.Report(T0.AddHours(1)).Warnings;
        Assert.Equal(HealthHistory.Capacity, warnings.Count);
        Assert.Equal(report, warnings[^1]);
        Assert.Contains("j_1 ", warnings[0].Message, StringComparison.Ordinal); // the oldest fault went
    }

    [Fact]
    public void Crash_reports_call_for_a_restart_hang_reports_warn_and_both_count_once()
    {
        var history = Attached();
        var crash = new AppEvent(7, AppEvent.ApplicationError, T0, Pid, Started, "slduiu.dll", "c0000005");
        var warning = history.RecordAppEvent(crash)!;
        Assert.Equal((HealthKind.Crash, T0, Pid), (warning.Kind, warning.At, warning.Pid));
        Assert.Contains("exception c0000005 in slduiu.dll", warning.Message, StringComparison.Ordinal);
        Assert.Null(history.RecordAppEvent(crash)); // the same record
        Assert.Equal(HealthState.RestartRecommended, history.Report(T0).State);

        var hung = Attached();
        Assert.Equal(HealthKind.HangReport, hung.RecordAppEvent(new AppEvent(8, AppEvent.ApplicationHang, T0, Pid, null, null, null))!.Kind);
        Assert.Equal(HealthState.Warning, hung.Report(T0).State);
    }

    [Fact]
    public void Reports_about_another_process_are_ignored()
    {
        var history = Attached();
        Assert.Null(history.RecordAppEvent(new AppEvent(1, AppEvent.ApplicationError, T0, Pid + 1, Started, null, null)));
        Assert.Null(history.RecordAppEvent(new AppEvent(2, AppEvent.ApplicationError, T0, Pid, Started.AddMinutes(-30), null, null))); // pid reused
        Assert.Null(new HealthHistory().RecordAppEvent(new AppEvent(3, AppEvent.ApplicationError, T0, Pid, Started, null, null)));
        Assert.Empty(history.Report(T0).Warnings);
    }

    [Fact]
    public void The_history_is_bounded_and_drops_finished_hangs_before_what_calls_for_a_restart()
    {
        var history = Attached();
        history.RecordFault(Instance, T0, "j_first");
        for (var i = 0; i < HealthHistory.Capacity + 5; i++)
        {
            history.Observe(Seen(T0.AddSeconds(10 * i + 1), hung: true));
            history.Observe(Seen(T0.AddSeconds(10 * i + 2)));
        }
        history.Observe(Seen(T0.AddHours(1), hung: true)); // an ongoing hang is never dropped

        var warnings = history.Report(T0.AddHours(2)).Warnings;
        Assert.Equal(HealthHistory.Capacity, warnings.Count);
        Assert.Equal(HealthKind.Fault, warnings[0].Kind);
        Assert.True(warnings[^1].Ongoing);
        Assert.Equal(T0.AddSeconds(10 * 7 + 1), warnings[1].At); // the seven oldest finished hangs went, the fault stayed
    }

    private static SeenDialog Rollback(DateTimeOffset since) => new(0x2001, "SOLIDWORKS", RollbackText, since);
}

/// <summary>The maintained list of "SolidWorks is unusable" dialog texts (issue #12).</summary>
public sealed class UnusableDialogsTests
{
    [Theory]
    [InlineData("SOLIDWORKS", "One of the components of this assembly is in rollback state. The assembly is inaccessible now.")]
    [InlineData("SOLIDWORKS", "One of the components of this assembly is in\r\nrollback   state.")]
    [InlineData("The ASSEMBLY is inaccessible", null)]
    public void The_rollback_lock_is_known_whatever_the_case_and_line_breaks(string title, string? text) =>
        Assert.Equal("assembly-rollback-lock", UnusableDialogs.Match(title, text)?.Id);

    [Theory]
    [InlineData("SOLIDWORKS", "Rebuild errors occurred.")]
    [InlineData("System Options - General", null)]
    [InlineData("", "")]
    [InlineData(null, null)]
    public void Ordinary_dialogs_are_not(string? title, string? text) =>
        Assert.Null(UnusableDialogs.Match(title, text));

    [Fact]
    public void Every_pattern_has_an_id_phrases_and_a_meaning()
    {
        Assert.NotEmpty(UnusableDialogs.Known);
        Assert.Equal(UnusableDialogs.Known.Count, UnusableDialogs.Known.Select(p => p.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.All(UnusableDialogs.Known, p =>
        {
            Assert.NotEmpty(p.Phrases);
            Assert.All(p.Phrases, phrase => Assert.False(string.IsNullOrWhiteSpace(phrase)));
            Assert.False(string.IsNullOrWhiteSpace(p.Meaning));
        });
    }
}
