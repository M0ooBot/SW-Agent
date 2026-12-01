using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Time.Testing;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Watchdog;
using SwAgent.Core;
using Xunit;

namespace SwAgent.Bridge.Tests.Watchdog;

/// <summary>SolidWorks crash and hang reports read from the Application log (issue #12): the parsing, and the watchdog's reads.</summary>
public sealed class AppEventsTests
{
    private const int Pid = 18644; // 0x48d4
    private static readonly DateTimeOffset Started = new DateTimeOffset(2026, 11, 25, 3, 27, 48, TimeSpan.Zero).AddTicks(8049631);

    // An Application Error event as this machine's log holds it (SolidWorks 2024 SP5, 2026-11-25), record id and computer kept.
    private const string Crash =
        "<Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><Provider Name='Application Error' Guid='{a0e9b465-b939-57d7-b27d-95d8e925ff57}'/>" +
        "<EventID>1000</EventID><Version>0</Version><Level>2</Level><Task>100</Task><Opcode>0</Opcode><Keywords>0x8000000000000000</Keywords>" +
        "<TimeCreated SystemTime='2026-11-25T03:41:04.6677245Z'/><EventRecordID>783186</EventRecordID><Correlation/><Execution ProcessID='20804' ThreadID='37312'/>" +
        "<Channel>Application</Channel><Computer>LAPTOP</Computer><Security UserID='S-1-5-21-1-2-3-1001'/></System><EventData>" +
        "<Data Name='AppName'>SLDWORKS.exe</Data><Data Name='AppVersion'>32.5.0.48</Data><Data Name='AppTimeStamp'>6706bcbc</Data>" +
        "<Data Name='ModuleName'>OLEAUT32.dll</Data><Data Name='ModuleVersion'>10.0.26100.9974</Data><Data Name='ModuleTimeStamp'>49ef1c31</Data>" +
        "<Data Name='ExceptionCode'>c0000005</Data><Data Name='FaultingOffset'>0000000000033d96</Data><Data Name='ProcessId'>0x48d4</Data>" +
        "<Data Name='ProcessCreationTime'>0x1dd7c8cf1fba5df</Data><Data Name='AppPath'>C:\\Program Files\\SOLIDWORKS Corp\\SOLIDWORKS (2)\\SLDWORKS.exe</Data>" +
        "<Data Name='ModulePath'>C:\\Windows\\System32\\OLEAUT32.dll</Data><Data Name='IntegratorReportId'>5e20da0c-364f-405d-adb7-8db99317656a</Data>" +
        "<Data Name='PackageFullName'></Data><Data Name='PackageRelativeAppId'></Data></EventData></Event>";

    // An Application Hang event in the layout Windows 10 and 11 log (unnamed data): not yet seen for SolidWorks on this machine.
    private const string Hang =
        "<Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><Provider Name='Application Hang'/>" +
        "<EventID Qualifiers='0'>1002</EventID><Level>2</Level><TimeCreated SystemTime='2026-11-26T23:40:00.1000000Z'/><EventRecordID>790001</EventRecordID>" +
        "<Channel>Application</Channel></System><EventData><Data>SLDWORKS.exe</Data><Data>32.5.0.48</Data><Data>48d4</Data><Data>01dd7c8cf1fba5df</Data>" +
        "<Data>4294967295</Data><Data>C:\\Program Files\\SOLIDWORKS Corp\\SOLIDWORKS\\SLDWORKS.exe</Data><Data>a1b2</Data><Data></Data><Data></Data><Data>Quiesce</Data>" +
        "</EventData></Event>";

    [Fact]
    public void An_application_error_names_the_process_its_start_the_module_and_the_exception()
    {
        var report = AppEvents.Parse(Crash)!;
        Assert.Equal((783186L, AppEvent.ApplicationError, Pid), (report.RecordId, report.EventId, report.Pid));
        Assert.Equal(new DateTimeOffset(2026, 11, 25, 3, 41, 4, TimeSpan.Zero).AddTicks(6677245), report.At);
        Assert.Equal(Started, report.ProcessStart);
        Assert.Equal(("OLEAUT32.dll", "c0000005"), (report.Module, report.ExceptionCode));
        Assert.True(report.Of(Pid, Started));
        Assert.True(report.Of(Pid, Started.AddMilliseconds(900))); // a start time read with less precision
        Assert.False(report.Of(Pid, Started.AddMinutes(-5))); // the id reused by another process
        Assert.False(report.Of(Pid + 1, Started));
    }

    [Fact]
    public void An_application_hang_is_read_by_position()
    {
        var report = AppEvents.Parse(Hang)!;
        Assert.Equal((790001L, AppEvent.ApplicationHang, Pid, Started), (report.RecordId, report.EventId, report.Pid, report.ProcessStart));
        Assert.Equal((null, null), (report.Module, report.ExceptionCode));
    }

    [Theory]
    [InlineData("<Data Name='AppName'>SLDWORKS.exe</Data>", "<Data Name='AppName'>notepad.exe</Data>")] // another program
    [InlineData("Name='Application Error'", "Name='Some Service'")] // another provider's event 1000
    [InlineData("<Data Name='ProcessId'>0x48d4</Data>", "<Data Name='ProcessId'>?</Data>")]
    [InlineData("<EventRecordID>783186</EventRecordID>", "<EventRecordID></EventRecordID>")]
    [InlineData("</Event>", "")] // not well-formed
    public void Anything_else_is_not_a_solidworks_report(string find, string replace) =>
        Assert.Null(AppEvents.Parse(Crash.Replace(find, replace, StringComparison.Ordinal)));

    [Fact]
    public void The_query_asks_for_solidworks_reports_of_both_providers_since_the_time_in_utc()
    {
        var query = AppEvents.Query(new DateTimeOffset(2026, 11, 26, 18, 0, 0, 500, TimeSpan.FromHours(-5)));
        Assert.Equal(
            "*[System[((Provider[@Name='Application Error'] and EventID=1000) or (Provider[@Name='Application Hang'] and EventID=1002)) and TimeCreated[@SystemTime>='2026-11-26T23:00:00.500Z']]" +
            " and EventData[Data[@Name='AppName']='SLDWORKS.exe' or Data='SLDWORKS.exe']]",
            query);
    }

    [Fact]
    public void Later_reads_ask_only_for_records_past_the_newest_seen() =>
        Assert.Contains(" and EventRecordID>783186]", AppEvents.Query(Started, 783186), StringComparison.Ordinal);

    private static (AppEventWatch Watch, FakeAppEvents Events, FakeTimeProvider Time, MemoryLog Log, List<AppEvent> Published) Watch(
        Func<WatchTarget?> target, TimeSpan? readTimeout = null)
    {
        var time = new FakeTimeProvider(Started.AddHours(1));
        var events = new FakeAppEvents();
        var log = new MemoryLog();
        var watch = new AppEventWatch(SlotId.User, target, events, time, log, readTimeout);
        var published = new List<AppEvent>();
        watch.Seen += published.AddRange;
        return (watch, events, time, log, published);
    }

    [Fact]
    public void The_log_is_read_from_the_process_start_then_incrementally_every_interval()
    {
        WatchTarget? target = new(Pid, Started, Fast: false);
        var (watch, events, time, log, published) = Watch(() => target);
        using var owned = watch;

        Assert.Empty(watch.Poll());
        Assert.Equal((1, (DateTimeOffset?)Started, 0L), events.Asked);

        var crash = events.Crash(Pid, Started, Started.AddMinutes(50));
        events.Crash(Pid + 1, Started, Started.AddMinutes(51)); // another SolidWorks
        var lateOther = events.Crash(Pid, Started.AddDays(-1), Started.AddMinutes(52)); // the id's earlier owner, logged late
        Assert.Empty(watch.Poll()); // not due yet
        Assert.Equal(1, events.Asked.Reads);

        time.Advance(AppEventWatch.Interval);
        Assert.Equal(crash, Assert.Single(watch.Poll()));
        Assert.Equal(crash, Assert.Single(published));
        Assert.True(log.Has("appEvents.seen"));

        time.Advance(AppEventWatch.Interval);
        Assert.Empty(watch.Poll()); // nothing new
        Assert.Equal(lateOther.RecordId, events.Asked.LastAfter); // past the newest record read, whoever's

        var hang = events.Hang(Pid, Started, Started.AddMinutes(53));
        time.Advance(AppEventWatch.Interval);
        Assert.Equal(hang, Assert.Single(watch.Poll()));
    }

    [Fact]
    public void Another_target_starts_over_from_its_own_start_and_no_target_reads_nothing()
    {
        WatchTarget? target = null;
        var (watch, events, time, _, _) = Watch(() => target);
        using var owned = watch;
        Assert.Empty(watch.Poll());
        Assert.Equal(0, events.Asked.Reads);

        target = new WatchTarget(Pid, Started, Fast: true);
        var crash = events.Crash(Pid, Started, Started.AddMinutes(5));
        Assert.Equal(crash, Assert.Single(watch.Poll()));

        var restarted = Started.AddMinutes(30);
        target = new WatchTarget(Pid, restarted, Fast: true); // the same id, another process: read at once, from its start
        Assert.Empty(watch.Poll());
        Assert.Equal((2, (DateTimeOffset?)restarted, 0L), events.Asked);
        var second = events.Crash(Pid, restarted, restarted.AddMinutes(1));
        time.Advance(AppEventWatch.Interval);
        Assert.Equal(second, Assert.Single(watch.Poll()));
    }

    [Fact]
    public void A_failing_read_is_logged_once_until_a_read_succeeds_whatever_the_turns_between()
    {
        WatchTarget? target = new(Pid, Started, Fast: false);
        var (watch, events, time, log, _) = Watch(() => target);
        using var owned = watch;
        events.Failure = new UnauthorizedAccessException("The Application log is not readable.");

        for (var turn = 0; turn < 6; turn++)
        {
            Assert.Empty(watch.Poll());
            Assert.Empty(watch.Poll()); // a turn that is not due must not count as a success
            time.Advance(AppEventWatch.Interval);
        }
        Assert.Equal(6, events.Asked.Reads);
        Assert.Single(log.Lines, l => l.StartsWith("appEvents.failed", StringComparison.Ordinal));

        events.Failure = null;
        Assert.Empty(watch.Poll());
        time.Advance(AppEventWatch.Interval);
        events.Failure = new UnauthorizedAccessException("The Application log is not readable.");
        Assert.Empty(watch.Poll());
        Assert.Equal(2, log.Lines.Count(l => l.StartsWith("appEvents.failed", StringComparison.Ordinal))); // told again after a success
    }

    [Fact]
    public void A_slow_read_never_blocks_a_turn_for_long_and_is_taken_when_it_finishes()
    {
        WatchTarget? target = new(Pid, Started, Fast: false);
        var (watch, events, time, log, published) = Watch(() => target, TimeSpan.FromMilliseconds(50));
        using var owned = watch;
        var crash = events.Crash(Pid, Started, Started.AddMinutes(5));
        using var gate = new ManualResetEventSlim(false);
        events.Gate = gate;

        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Empty(watch.Poll());
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");
        time.Advance(AppEventWatch.Interval);
        Assert.Empty(watch.Poll()); // still running: no second read starts
        Assert.Single(log.Lines, l => l.StartsWith("appEvents.slow", StringComparison.Ordinal));

        gate.Set();
        SpinWait.SpinUntil(() => events.Asked.Reads == 1, TimeSpan.FromSeconds(10));
        Thread.Sleep(50);
        Assert.Equal(crash, Assert.Single(watch.Poll()));
        Assert.Equal(crash, Assert.Single(published));
        Assert.Equal(1, events.Asked.Reads);
    }

    [Theory]
    [InlineData(0L, 10L, false)] // the first read has no record filter to drop
    [InlineData(500L, 900L, false)] // records were added
    [InlineData(500L, 500L, false)] // nothing new
    [InlineData(500L, 20L, true)] // cleared: numbering started again below the cursor
    public void A_cleared_log_drops_the_record_filter_once(long after, long newest, bool restarted) =>
        Assert.Equal(restarted, AppEventWatch.Restarted(after, newest));

    [Fact]
    public void An_unknown_newest_record_keeps_the_record_filter() => Assert.False(AppEventWatch.Restarted(500, null));

    [Fact]
    public void Record_numbers_with_gaps_and_other_programs_records_are_not_a_cleared_log()
    {
        WatchTarget? target = new(Pid, Started, Fast: false);
        var (watch, events, time, log, published) = Watch(() => target);
        using var owned = watch;
        for (var i = 0; i < 3; i++)
        {
            events.Crash(Pid, Started, Started.AddMinutes(10 + i));
            events.Others(i * 50);
            watch.Poll();
            time.Advance(AppEventWatch.Interval);
            watch.Poll(); // a read with nothing new for SolidWorks
            time.Advance(AppEventWatch.Interval);
        }
        Assert.Equal(3, published.Count);
        Assert.False(log.Has("appEvents.logCleared"));
        Assert.Equal(3, log.Lines.Count(l => l.StartsWith("appEvents.seen", StringComparison.Ordinal))); // each report once
    }

    [Fact]
    public void After_the_log_is_cleared_a_new_report_is_still_read()
    {
        WatchTarget? target = new(Pid, Started, Fast: false);
        var (watch, events, time, log, published) = Watch(() => target);
        using var owned = watch;
        var first = events.Crash(Pid, Started, Started.AddMinutes(5));
        Assert.Equal(first, Assert.Single(watch.Poll()));

        events.Clear(); // numbering starts again at 1, below the cursor
        var second = events.Crash(Pid, Started, Started.AddMinutes(40));
        time.Advance(AppEventWatch.Interval);
        Assert.Equal(second, Assert.Single(watch.Poll()));
        Assert.Equal(0L, events.Asked.LastAfter); // the record filter was dropped for that read
        Assert.True(log.Has("appEvents.logCleared"));
        Assert.Equal([first, second], published);

        time.Advance(AppEventWatch.Interval);
        Assert.Empty(watch.Poll());
        Assert.Equal(second.RecordId, events.Asked.LastAfter); // the cursor follows the new numbering
    }

    [Fact]
    public void A_read_that_never_finishes_is_abandoned_and_at_most_a_few_are_left_running()
    {
        WatchTarget? target = new(Pid, Started, Fast: false);
        var (watch, events, time, log, published) = Watch(() => target, TimeSpan.FromMilliseconds(20));
        using var owned = watch;
        var crash = events.Crash(Pid, Started, Started.AddMinutes(5));
        using var gate = new ManualResetEventSlim(false);
        events.Gate = gate;

        Assert.Empty(watch.Poll()); // read 1, stuck
        for (var turn = 0; turn < 3; turn++)
        {
            time.Advance(AppEventWatch.AbandonAfter);
            Assert.Empty(watch.Poll());
        }
        SpinWait.SpinUntil(() => events.Calls == 1 + AppEventWatch.MaxAbandoned, TimeSpan.FromSeconds(10));
        Assert.Equal(1 + AppEventWatch.MaxAbandoned, events.Calls); // two abandoned, then the third waits: no more threads
        Assert.Equal(AppEventWatch.MaxAbandoned, log.Lines.Count(l => l.StartsWith("appEvents.abandoned", StringComparison.Ordinal)));

        gate.Set();
        Assert.True(SpinWait.SpinUntil(() => events.Asked.Reads == events.Calls, TimeSpan.FromSeconds(10)));
        Thread.Sleep(50);
        Assert.Equal(crash, Assert.Single(watch.Poll())); // the read still pending is taken; the abandoned ones' answers are not
        Assert.Equal(crash, Assert.Single(published));
    }

    [Fact]
    public async Task A_pending_read_for_a_process_no_longer_watched_is_dropped()
    {
        WatchTarget? target = new(Pid, Started, Fast: false);
        var (watch, events, _, log, published) = Watch(() => target, TimeSpan.FromMilliseconds(20));
        using var owned = watch;
        events.Crash(Pid, Started, Started.AddMinutes(5));
        using var gate = new ManualResetEventSlim(false);
        events.Gate = gate;
        Assert.Empty(watch.Poll());
        gate.Set();
        // Asked.Reads is incremented before the source returns. Wait for the actual background read.
        var field = typeof(AppEventWatch).GetField("_pending", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.True(field is not null, "The test must observe the watchdog's pending read task.");
        var pending = Assert.IsAssignableFrom<ITuple>(field.GetValue(watch));
        var read = Assert.IsAssignableFrom<Task>(pending[2]);
        await read.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        events.Gate = null;
        target = new WatchTarget(Pid + 1, Started, Fast: false); // a pin moved the slot to another SolidWorks
        Assert.Empty(watch.Poll());
        Assert.Empty(published); // the old process's crash is not published as the new one's
        Assert.False(log.Has("appEvents.abandoned")); // it had finished: nothing was abandoned
    }

    [Fact]
    public void A_read_still_running_when_the_target_changes_is_abandoned_within_the_cap()
    {
        WatchTarget? target = new(Pid, Started, Fast: false);
        var (watch, events, _, log, _) = Watch(() => target, TimeSpan.FromMilliseconds(20));
        using var owned = watch;
        using var gate = new ManualResetEventSlim(false);
        events.Gate = gate;
        Assert.Empty(watch.Poll());
        for (var i = 1; i <= AppEventWatch.MaxAbandoned + 1; i++)
        {
            target = new WatchTarget(Pid + i, Started, Fast: false);
            Assert.Empty(watch.Poll());
        }
        Assert.True(SpinWait.SpinUntil(() => events.Calls == 1 + AppEventWatch.MaxAbandoned, TimeSpan.FromSeconds(10)));
        Thread.Sleep(50);
        Assert.Equal(1 + AppEventWatch.MaxAbandoned, events.Calls); // past the cap the watch waits instead of starting more reads
        Assert.Equal(AppEventWatch.MaxAbandoned, log.Lines.Count(l => l.StartsWith("appEvents.abandoned", StringComparison.Ordinal)));
        gate.Set();
    }
}
