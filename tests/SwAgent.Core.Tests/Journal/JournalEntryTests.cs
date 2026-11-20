using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Core.Journal;
using Xunit;

namespace SwAgent.Core.Tests.Journal;

/// <summary>The journal entries SPEC/02 §7.2 adds: their JSON (beside Phase A's, in the same version 2 file) and preference values.</summary>
public sealed class JournalEntryTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 11, 18, 8, 0, 0, TimeSpan.Zero);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SwAgent.Core.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void The_new_entries_round_trip_beside_phase_a_ones()
    {
        var store = new JournalStore(Path.Combine(_dir, "journal", "user.json"));
        var document = JournalDocument.Empty
            .WithEntry(42, Start, new DocumentVisibleEntry("v", Start, 1, true))
            .WithEntry(42, Start, new GraphicsEntry("g", Start, @"C:\Work\part.SLDPRT", GraphicsTarget.View, [true, false]))
            .WithEntry(42, Start, new CommandInProgressEntry("c", Start, false))
            .WithEntry(42, Start, new PreferenceEntry("p", Start, PreferenceType.DoubleValue, 77, PreferenceEntry.ToJson(0.5)));

        store.Save(document);
        var json = JsonNode.Parse(File.ReadAllText(store.Path))!;
        var entries = json["instances"]![0]!["entries"]!.AsArray();
        var back = store.Load()!.EntriesFor(42, Start);

        Assert.Equal(2, json["version"]!.GetValue<int>());
        Assert.Equal(["documentVisible", "graphics", "commandInProgress", "preference"], entries.Select(e => e!["kind"]!.GetValue<string>()));
        Assert.Equal("view", entries[1]!["target"]!.GetValue<string>());
        Assert.Equal("double", entries[3]!["valueType"]!.GetValue<string>());
        Assert.Equal(77, entries[3]!["preference"]!.GetValue<int>());
        Assert.Equal(0.5, entries[3]!["old"]!.GetValue<double>());
        var graphics = Assert.IsType<GraphicsEntry>(back[1]);
        Assert.Equal([true, false], graphics.Old);
        Assert.False(Assert.IsType<CommandInProgressEntry>(back[2]).Old);
        Assert.Equal(0.5, Assert.IsType<PreferenceEntry>(back[3]).Old.GetDouble());
    }

    [Fact]
    public void Scoped_and_legacy_hidden_opens_have_distinct_recovery_contracts()
    {
        var store = new JournalStore(Path.Combine(_dir, "journal", "user.json"));
        const string target = @"C:\Work\target.SLDASM";
        const string part = @"C:\Work\dep.SLDPRT";
        store.Save(JournalDocument.Empty
            .WithEntry(42, Start, new HiddenOpenEntry("legacy", Start, target, []))
            .WithEntry(42, Start, new ScopedHiddenOpenEntry("scoped", Start, target, [], [target, part], [target])));

        var text = File.ReadAllText(store.Path);
        var entries = store.Load()!.EntriesFor(42, Start);
        Assert.IsType<HiddenOpenEntry>(entries[0]);
        var scoped = Assert.IsType<ScopedHiddenOpenEntry>(entries[1]);
        Assert.Equal([target, part], scoped.Scope);
        Assert.Equal([target], scoped.OwnedPaths);
        File.WriteAllText(store.Path, text.Replace("scopedHiddenOpen", "unrecognizedHiddenOpen", StringComparison.Ordinal));
        Assert.Throws<JournalCorruptException>(() => store.Load());
    }

    [Fact]
    public void A_takeover_exclusion_is_durable_independently_of_the_primary_journal()
    {
        var store = new JournalStore(Path.Combine(_dir, "journal", "user.json"));
        const string document = @"C:\Work\taken.SLDPRT";
        var entry = new ScopedHiddenOpenEntry("owned", Start, document, [], [document], [document]);
        store.Save(JournalDocument.Empty.WithEntry(42, Start, entry));
        using (var held = new FileStream(store.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
            store.SaveHiddenOpenExclusions(entry.Id, [document]);

        var successor = new JournalStore(store.Path);
        Assert.Equal([document], successor.HiddenOpenExclusions(entry.Id));
        Assert.Equal([document], Assert.IsType<ScopedHiddenOpenEntry>(Assert.Single(successor.Load()!.EntriesFor(42, Start))).OwnedPaths);
        successor.ClearHiddenOpenExclusions(entry.Id);
        Assert.Empty(successor.HiddenOpenExclusions(entry.Id));
    }

    [Theory]
    [InlineData(PreferenceType.Toggle, "true", true)]
    [InlineData(PreferenceType.Toggle, "1", false)]
    [InlineData(PreferenceType.IntegerValue, "3", true)]
    [InlineData(PreferenceType.IntegerValue, "3.5", false)]
    [InlineData(PreferenceType.IntegerValue, "9999999999", false)]
    [InlineData(PreferenceType.DoubleValue, "3.5", true)]
    [InlineData(PreferenceType.DoubleValue, "\"3.5\"", false)]
    [InlineData(PreferenceType.StringValue, "\"x\"", true)]
    [InlineData(PreferenceType.StringValue, "null", false)]
    public void Preference_values_match_their_type(PreferenceType type, string json, bool valid)
    {
        using var value = JsonDocument.Parse(json);
        Assert.Equal(valid, PreferenceEntry.IsValueOf(type, value.RootElement));
    }

    [Fact]
    public void A_double_read_back_counts_as_the_same_value_within_rounding()
    {
        Assert.True(PreferenceEntry.SameValue(PreferenceType.DoubleValue, PreferenceEntry.ToJson(0.1 + 0.2), PreferenceEntry.ToJson(0.3)));
        Assert.False(PreferenceEntry.SameValue(PreferenceType.DoubleValue, PreferenceEntry.ToJson(0.3), PreferenceEntry.ToJson(0.31)));
        Assert.True(PreferenceEntry.SameValue(PreferenceType.StringValue, PreferenceEntry.ToJson("a\"b"), PreferenceEntry.ToJson("a\"b")));
        Assert.False(PreferenceEntry.SameValue(PreferenceType.Toggle, PreferenceEntry.ToJson(true), PreferenceEntry.ToJson(1)));
        Assert.Throws<ArgumentException>(() => PreferenceEntry.ToJson(double.NaN));
        Assert.Throws<ArgumentException>(() => PreferenceEntry.ToJson(1L));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }
}
