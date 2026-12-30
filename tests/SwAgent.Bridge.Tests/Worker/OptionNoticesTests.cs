using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Worker;
using SwAgent.Core;
using SwAgent.Core.Journal;
using Xunit;

namespace SwAgent.Bridge.Tests.Worker;

public sealed class OptionNoticesTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 25, 8, 0, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "SwAgent.Bridge.Tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private IReadOnlyList<string> Read(PreferenceEntry entry, bool running)
    {
        var data = new DataRoot(_root);
        new JournalStore(data.JournalPath(SlotId.User)).Save(JournalDocument.Empty.WithEntry(42, Start, entry, swMajor: 32));
        return OptionNotices.Read(data, (_, _) => running);
    }

    private static PreferenceEntry Entry(bool owed) => new("p", Start, PreferenceType.Toggle, 10, PreferenceEntry.ToJson(true),
        Owed: owed, Says: "'Input dimension value' was on.");

    // Through the bridge: sw_status carries the notice, and a quit puts it in the report the next start shows.
    [Fact]
    public async Task The_bridge_tells_an_option_in_sw_status_and_reports_it_at_quit()
    {
        var cancel = TestContext.Current.CancellationToken;
        await using var bridge = await BridgeUnderTest.StartAsync(null, null, null, testCommands: false,
            beforeStart: data => new JournalStore(data.JournalPath(SlotId.User)).Save(JournalDocument.Empty
                .WithEntry(999_999, Start, Entry(owed: true), swMajor: 32)));
        await using var client = await bridge.ConnectAsync();

        var (status, _) = await client.CallAsync("sw_status");
        await bridge.Host.StopAsync().WaitAsync(TimeSpan.FromSeconds(60), cancel);

        Assert.Equal("SOLIDWORKS 2024: 'Input dimension value' was on.", Assert.Single(status["unrestoredOptions"]!.AsArray())!.GetValue<string>());
        Assert.Contains("'Input dimension value' was on.", File.ReadAllText(QuitReport.PathIn(bridge.DataRoot)), StringComparison.Ordinal);
    }

    [Fact]
    public void A_closed_SolidWorks_snippet_entry_is_never_told_as_not_set_back() =>
        Assert.Empty(Read(Entry(owed: true) with { Watch = true }, running: false));

    [Fact]
    public void A_forced_quit_names_an_owed_option_once()
    {
        var data = new DataRoot(_root);
        new JournalStore(data.JournalPath(SlotId.User)).Save(JournalDocument.Empty.WithEntry(42, Start, Entry(owed: true), swMajor: 32));
        var log = new MemoryLog();

        QuitReport.WriteIfNeeded(data, log, TimeProvider.System, (_, _) => true);
        OptionNotices.ReportAtQuit(data, log, (_, _) => true);

        var report = File.ReadAllText(QuitReport.PathIn(data));
        Assert.DoesNotContain("user preference", report, StringComparison.Ordinal);
        Assert.Contains("'Input dimension value' was on.", report, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void An_update_waits_for_a_running_SolidWorks_preference_and_not_for_a_gone_one(bool running, bool waits)
    {
        var journal = JournalDocument.Empty.WithEntry(42, Start, Entry(owed: true), swMajor: 32);

        Assert.Equal(waits, BridgeHost.UnfinishedRecovery(journal, (_, _) => running));
    }

    [Fact]
    public void An_entry_a_running_job_holds_is_not_told() => Assert.Empty(Read(Entry(owed: false), running: true));

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void An_owed_entry_and_one_whose_SolidWorks_is_gone_name_the_version_and_the_option(bool owed, bool running) =>
        Assert.Equal(["SOLIDWORKS 2024: 'Input dimension value' was on."], Read(Entry(owed), running));
}
