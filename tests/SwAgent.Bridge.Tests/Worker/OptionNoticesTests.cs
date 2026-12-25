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

    [Fact]
    public void An_entry_a_running_job_holds_is_not_told() => Assert.Empty(Read(Entry(owed: false), running: true));

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void An_owed_entry_and_one_whose_SolidWorks_is_gone_name_the_version_and_the_option(bool owed, bool running) =>
        Assert.Equal(["SOLIDWORKS 2024: 'Input dimension value' was on."], Read(Entry(owed), running));
}
