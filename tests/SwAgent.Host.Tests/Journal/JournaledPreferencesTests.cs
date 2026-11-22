using SwAgent.Core.Journal;
using SwAgent.Host.Journal;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Journal;

public sealed class JournaledPreferencesTests : IDisposable
{
    private const int Preference = 100;
    private const PreferenceType Type = PreferenceType.IntegerValue;
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "SwAgentPrefs-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void A_preference_is_journaled_before_mutation_and_restored_when_the_action_throws()
    {
        var store = new JournalStore(Path.Combine(_directory, "journal.json"));
        var journal = Open(store);
        var writes = new List<string>();
        var settings = new FakeSettings(writes) { Snapshot = () => store.Load()!.Instances.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        var guarded = new JournaledPreferences(settings, journal);
        var error = Assert.Throws<InvalidOperationException>(() => guarded.With(Type, Preference, PreferenceEntry.ToJson(214), () =>
        {
            Assert.Equal(214, settings.GetPreference(Type, Preference).GetInt32());
            Assert.Single(journal.Entries);
            throw new InvalidOperationException("The script failed.");
        }, TestContext.Current.CancellationToken));
        Assert.Equal("The script failed.", error.Message);
        Assert.Equal(0, settings.GetPreference(Type, Preference).GetInt32());
        Assert.Equal(2, writes.Count);
        Assert.All(writes, write => Assert.EndsWith("1", write, StringComparison.Ordinal));
        Assert.Empty(store.Load()!.Instances);
    }

    [Fact]
    public void Refused_apply_never_runs_the_action_and_failed_restore_leaves_the_durable_original()
    {
        var store = new JournalStore(Path.Combine(_directory, "journal.json"));
        var journal = Open(store);
        var settings = new FakeSettings([]);
        var guarded = new JournaledPreferences(settings, journal);
        settings.Sticky.Add(Preference);
        var refused = Assert.Throws<InvalidOperationException>(() => guarded.With(Type, Preference, PreferenceEntry.ToJson(214),
            () => throw new Xunit.Sdk.XunitException("The script must not run."), TestContext.Current.CancellationToken));
        Assert.Contains("did not apply", refused.Message, StringComparison.Ordinal);
        Assert.Empty(journal.Entries);

        settings.Sticky.Clear();
        var unrestored = Assert.Throws<InvalidOperationException>(() => guarded.With(Type, Preference, PreferenceEntry.ToJson(214),
            () => settings.Sticky.Add(Preference), TestContext.Current.CancellationToken));
        Assert.Contains("did not restore", unrestored.Message, StringComparison.Ordinal);
        Assert.Equal(0, Assert.IsType<PreferenceEntry>(Assert.Single(journal.Entries)).Old.GetInt32());
        Assert.Single(store.Load()!.Instances);
    }

    private static WorkerJournal Open(JournalStore store) => WorkerJournal.Open(store, 42, DateTimeOffset.UnixEpoch,
        (_, _) => true, new TestLog(), TimeProvider.System, swMajor: 34);

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }
}
