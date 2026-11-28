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
    public void The_watchdog_reads_the_log_from_the_process_start_every_interval_and_publishes_each_report_once()
    {
        var time = new FakeTimeProvider(Started.AddHours(1));
        var events = new FakeAppEvents();
        var log = new MemoryLog();
        WatchTarget? target = new(Pid, Started, Fast: false);
        using var watchdog = new SlotWatchdog(SlotId.User, () => target, new FakeWindows(), null, time, log, events);
        var published = new List<AppEvent>();
        watchdog.AppEventsSeen += published.AddRange;

        Assert.Empty(watchdog.PollAppEvents());
        Assert.Equal((1, (DateTimeOffset?)Started), events.Asked);

        var crash = events.Crash(Pid, Started, Started.AddMinutes(50));
        events.Crash(Pid + 1, Started, Started.AddMinutes(51)); // another SolidWorks
        events.Crash(Pid, Started.AddDays(-1), Started.AddMinutes(52)); // the id's earlier owner, logged late
        Assert.Empty(watchdog.PollAppEvents()); // not due yet
        Assert.Equal(1, events.Asked.Reads);

        time.Advance(SlotWatchdog.AppEventInterval);
        Assert.Equal(crash, Assert.Single(watchdog.PollAppEvents()));
        Assert.Equal(crash, Assert.Single(published));
        Assert.True(log.Has("watchdog.appEvent"));

        time.Advance(SlotWatchdog.AppEventInterval);
        Assert.Empty(watchdog.PollAppEvents()); // the same record is not published again
        Assert.Equal(Started.AddMinutes(52), events.Asked.LastSince); // the next read starts at the newest seen

        var hang = events.Hang(Pid, Started, Started.AddMinutes(53));
        time.Advance(SlotWatchdog.AppEventInterval);
        Assert.Equal(hang, Assert.Single(watchdog.PollAppEvents()));
    }

    [Fact]
    public void Another_target_starts_over_from_its_own_start_and_no_target_reads_nothing()
    {
        var time = new FakeTimeProvider(Started.AddHours(1));
        var events = new FakeAppEvents();
        WatchTarget? target = null;
        using var watchdog = new SlotWatchdog(SlotId.User, () => target, new FakeWindows(), null, time, new MemoryLog(), events);
        Assert.Empty(watchdog.PollAppEvents());
        Assert.Equal(0, events.Asked.Reads);

        target = new WatchTarget(Pid, Started, Fast: true);
        var crash = events.Crash(Pid, Started, Started.AddMinutes(5));
        Assert.Equal(crash, Assert.Single(watchdog.PollAppEvents()));

        var restarted = Started.AddMinutes(30);
        target = new WatchTarget(Pid, restarted, Fast: true); // the same id, another process: read at once, from its start
        Assert.Empty(watchdog.PollAppEvents());
        Assert.Equal((2, (DateTimeOffset?)restarted), events.Asked);
        var second = events.Crash(Pid, restarted, restarted.AddMinutes(1));
        time.Advance(SlotWatchdog.AppEventInterval);
        Assert.Equal(second, Assert.Single(watchdog.PollAppEvents()));
    }

    [Fact]
    public void Without_a_source_nothing_is_read_and_a_failing_read_is_the_callers_to_log()
    {
        var time = new FakeTimeProvider(Started.AddHours(1));
        WatchTarget? target = new(Pid, Started, Fast: false);
        using (var none = new SlotWatchdog(SlotId.User, () => target, new FakeWindows(), null, time, new MemoryLog()))
            Assert.Empty(none.PollAppEvents());

        var events = new FakeAppEvents { Failure = new UnauthorizedAccessException("The Application log is not readable.") };
        using var failing = new SlotWatchdog(SlotId.User, () => target, new FakeWindows(), null, time, new MemoryLog(), events);
        Assert.Throws<UnauthorizedAccessException>(() => failing.PollAppEvents()); // the watchdog's loop logs it once and goes on
    }
}
