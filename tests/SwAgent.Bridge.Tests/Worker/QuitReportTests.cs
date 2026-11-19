using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Tray;
using SwAgent.Bridge.Worker;
using SwAgent.Core;
using SwAgent.Core.Journal;
using Xunit;

namespace SwAgent.Bridge.Tests.Worker;

/// <summary>
/// A Quit that had to kill the worker (SPEC/01 §6): when the journal still holds entries for a
/// SolidWorks that runs, a report is written; the next bridge start reads it once and removes it.
/// </summary>
public sealed class QuitReportTests : IDisposable
{
    private static readonly DateTimeOffset Started = new(2026, 11, 18, 8, 0, 0, TimeSpan.Zero);
    private readonly TempFolder _temp = new();
    private readonly MemoryLog _log = new();

    private DataRoot Root => new(_temp.Path);

    [Fact]
    public void Visibility_left_off_and_hidden_documents_in_a_running_solidworks_are_reported_and_shown_once()
    {
        new JournalStore(Root.JournalPath(SlotId.User)).Save(JournalDocument.Empty
            .WithEntry(42, Started, new DocumentVisibleEntry("v2", Started, 2, true))
            .WithEntry(42, Started, new HiddenOpenEntry("open", Started, @"C:\Work\fixture.SLDASM", [])));

        var written = QuitReport.WriteIfNeeded(Root, _log, TimeProvider.System, (pid, start) => pid == 42 && start == Started);

        Assert.NotNull(written);
        Assert.Contains("SolidWorks PID 42", written, StringComparison.Ordinal);
        Assert.Contains("DocumentVisible off for assemblies", written, StringComparison.Ordinal);
        Assert.Contains("fixture.SLDASM", written, StringComparison.Ordinal);
        Assert.True(_log.Has("quit.reported"));

        Assert.Equal(new QuitReportFound(written, null), QuitReport.Take(Root, _log));
        Assert.Contains(_log.Lines, l => l == "quit.report " + written); // in full
        Assert.Null(QuitReport.Take(Root, _log)); // shown once
        Assert.False(File.Exists(QuitReport.PathIn(Root)));
    }

    [Fact]
    public void Every_slots_journal_is_read()
    {
        // SPEC/02 §7.1: a test slot's entries count as much as the user slot's.
        new JournalStore(Root.JournalPath(SlotId.Test(1))).Save(JournalDocument.Empty
            .WithEntry(77, Started, new CommandInProgressEntry("c", Started, false)));
        new JournalStore(Root.JournalPath(SlotId.User)).Save(JournalDocument.Empty
            .WithEntry(42, Started, new DocumentVisibleEntry("v", Started, 1, true)));

        var written = QuitReport.WriteIfNeeded(Root, _log, TimeProvider.System, (_, _) => true);

        Assert.Contains("SolidWorks PID 77", written, StringComparison.Ordinal);
        Assert.Contains("CommandInProgress set", written, StringComparison.Ordinal);
        Assert.Contains("SolidWorks PID 42", written, StringComparison.Ordinal);
    }

    [Fact]
    public void Nothing_is_reported_for_a_solidworks_that_has_gone_or_an_empty_journal()
    {
        Assert.Null(QuitReport.WriteIfNeeded(Root, _log, TimeProvider.System, (_, _) => true));

        new JournalStore(Root.JournalPath(SlotId.User)).Save(JournalDocument.Empty
            .WithEntry(42, Started, new DocumentVisibleEntry("v1", Started, 1, true)));
        Assert.Null(QuitReport.WriteIfNeeded(Root, _log, TimeProvider.System, (_, _) => false));
        Assert.False(File.Exists(QuitReport.PathIn(Root)));
        Assert.Null(QuitReport.Take(Root, _log));
    }

    [Fact]
    public void The_report_stays_until_the_log_has_it()
    {
        new JournalStore(Root.JournalPath(SlotId.User)).Save(JournalDocument.Empty
            .WithEntry(42, Started, new DocumentVisibleEntry("v1", Started, 1, true)));
        var written = QuitReport.WriteIfNeeded(Root, _log, TimeProvider.System, (_, _) => true);

        var kept = QuitReport.Take(Root, new FailingLog());
        Assert.Equal(new QuitReportFound(written!, QuitReport.PathIn(Root)), kept);
        Assert.True(File.Exists(QuitReport.PathIn(Root))); // not logged: kept for the next start
        Assert.Contains("quit-report.txt", TrayIcon.QuitBalloon(kept!), StringComparison.Ordinal); // the tray points at the file
        var logged = QuitReport.Take(Root, _log);
        Assert.Equal(new QuitReportFound(written!, null), logged);
        Assert.Contains("the bridge log", TrayIcon.QuitBalloon(logged!), StringComparison.Ordinal);
        Assert.False(File.Exists(QuitReport.PathIn(Root)));
    }

    [Fact]
    public void A_report_logged_but_not_removable_is_still_shown_from_the_log()
    {
        new JournalStore(Root.JournalPath(SlotId.User)).Save(JournalDocument.Empty
            .WithEntry(42, Started, new DocumentVisibleEntry("v1", Started, 1, true)));
        var written = QuitReport.WriteIfNeeded(Root, _log, TimeProvider.System, (_, _) => true);

        QuitReportFound? taken;
        using (new FileStream(QuitReport.PathIn(Root), FileMode.Open, FileAccess.Read, FileShare.Read)) // no delete sharing: the removal fails
            taken = QuitReport.Take(Root, _log);

        Assert.Equal(new QuitReportFound(written!, null), taken); // in the log: the tray points there
        Assert.Contains(_log.Lines, l => l == "quit.report " + written);
        Assert.True(_log.Has("quit.reportNotRemoved"));
        Assert.True(File.Exists(QuitReport.PathIn(Root)));
    }

    public void Dispose() => _temp.Dispose();

    private sealed class FailingLog : IBridgeLog
    {
        public void Event(string name, string detail = "")
        {
        }

        public bool TryEvent(string name, string detail) => false;
    }
}
