using System.Runtime.InteropServices;
using System.Text.Json;
using SwAgent.Core.Journal;
using SwAgent.Host.Jobs;
using SwAgent.Host.Journal;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>
/// The Debug test jobs (SPEC/02 §7.3) against a stand-in SolidWorks: each change is journaled on disk
/// before it is made and the entry removed once it is set back, also when the hold is cancelled; a
/// state that cannot be set back leaves its entry for replay.
/// </summary>
public sealed class TestJobsTests : IDisposable
{
    private const string Part = @"C:\Work\part.SLDPRT";
    private static readonly DateTimeOffset Start = new(2026, 11, 18, 8, 0, 0, TimeSpan.Zero);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SwAgent.Host.Tests", Guid.NewGuid().ToString("N"));
    private readonly List<string> _events = [];
    private readonly FakeSettings _settings;
    private readonly WorkerJournal _journal;

    public TestJobsTests()
    {
        _settings = new FakeSettings(_events) { Snapshot = () => $"journal: {string.Join(",", OnDisk().Select(e => e.GetType().Name))}" };
        _journal = WorkerJournal.Open(Store, 42, Start, (_, _) => true, new TestLog(), TimeProvider.System);
    }

    private JournalStore Store => new(Path.Combine(_dir, "journal", "user.json"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Read_created_part_flags_leaves_settings_and_journal_intact()
    {
        var state = Run("readCreatedPartFlags", new { });

        Assert.True(state["prompt"]!.GetValue<bool>());
        Assert.False(state["batch"]!.GetValue<bool>());
        Assert.Empty(_events);
        Assert.Empty(OnDisk());
    }

    [Fact]
    public void Set_preference_is_journaled_before_the_change_and_cleared_after_it_is_set_back()
    {
        var result = Run("setPreference", new { kind = "toggle", id = 123, value = false, holdMs = 10 });

        Assert.Equal(
            ["preference 123 false | journal: PreferenceEntry", "preference 123 true | journal: PreferenceEntry"],
            _events);
        Assert.Empty(OnDisk());
        Assert.True(_settings.GetPreference(PreferenceType.Toggle, 123).GetBoolean());
        Assert.Contains("set to false", result["summary"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("integer", 7)]
    [InlineData("double", 2.5)]
    [InlineData("string", "x")]
    public void Every_preference_type_is_set_and_set_back(string kind, object value)
    {
        Run("setPreference", new { kind, id = 5, value, holdMs = 0 });
        Assert.Equal(2, _events.Count);
        Assert.Empty(OnDisk());
    }

    [Fact]
    public void A_cancelled_hold_still_sets_the_value_back_and_clears_the_entry()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        Assert.Throws<OperationCanceledException>(() => TestJobs.Run(Payload("setCommandInProgress", new { holdMs = 60_000 }), _settings, _journal, cancel.Token));

        Assert.Equal(["commandInProgress True | journal: CommandInProgressEntry", "commandInProgress False | journal: CommandInProgressEntry"], _events);
        Assert.Empty(OnDisk());
        Assert.False(_settings.CommandInProgress);
    }

    [Fact]
    public void A_state_that_cannot_be_set_back_leaves_its_entry_for_the_replay()
    {
        _settings.OpenDocument(Part, views: 2);
        var set = 0;
        _settings.Snapshot = () =>
        {
            if (++set == 1) // after the change is made: the set back is what fails
                _settings.ThrowNext = Marshal.GetExceptionForHR(unchecked((int)0x800706BA));
            return "";
        };

        Assert.Throws<COMException>(() => Run("setGraphics", new { path = Part, kind = "view", holdMs = 0 }));

        var entry = Assert.IsType<GraphicsEntry>(Assert.Single(OnDisk()));
        Assert.Equal(Part, entry.Doc);
        Assert.Equal(GraphicsTarget.View, entry.Target);
        Assert.Equal([true, true], entry.Old);
    }

    [Fact]
    public void A_preference_whose_set_back_does_not_read_back_keeps_its_entry()
    {
        var set = 0;
        _settings.Snapshot = () =>
        {
            if (++set == 1) // the change took; from now on the preference ignores sets, so the set back does not take
                _settings.Sticky.Add(123);
            return "";
        };

        var failure = Assert.Throws<InvalidOperationException>(() => Run("setPreference", new { kind = "toggle", id = 123, value = false, holdMs = 0 }));

        Assert.Contains("kept for the replay", failure.Message, StringComparison.Ordinal);
        var entry = Assert.IsType<PreferenceEntry>(Assert.Single(OnDisk()));
        Assert.Equal(123, entry.Preference);
        Assert.True(entry.Old.GetBoolean()); // the user's value, for the replay
        Assert.False(_settings.GetPreference(PreferenceType.Toggle, 123).GetBoolean());
    }

    [Fact]
    public void Set_graphics_turns_every_view_off_and_back()
    {
        _settings.OpenDocument(Part, views: 3);
        Run("setGraphics", new { path = Part, kind = "view", holdMs = 0 });
        Assert.Equal(["graphics part.SLDPRT View [False,False,False] | journal: GraphicsEntry", "graphics part.SLDPRT View [True,True,True] | journal: GraphicsEntry"], _events);
        Assert.Empty(OnDisk());

        _events.Clear();
        Run("setGraphics", new { path = Part, kind = "featureTreeWindow" });
        Assert.Equal(["graphics part.SLDPRT FeatureTreeWindow [False] | journal: GraphicsEntry", "graphics part.SLDPRT FeatureTreeWindow [True] | journal: GraphicsEntry"], _events);
    }

    [Fact]
    public void A_message_box_and_a_busy_call_run_their_one_call()
    {
        _settings.OpenDocument(Part);
        Assert.Equal(1, Run("messageBox", new { text = "hello" })["result"]!.GetValue<int>());
        Run("busyCall", new { path = Part });
        Assert.Equal(["message hello | journal: ", "rebuild part.SLDPRT | journal: "], _events);
        Assert.Empty(OnDisk());
    }

    [Theory]
    [InlineData("nope", "{}")]
    [InlineData("setPreference", """{"kind":"toggle","id":1,"value":3}""")]
    [InlineData("setPreference", """{"kind":"toggle","value":true}""")]
    [InlineData("setPreference", """{"id":1,"value":true}""")]
    [InlineData("setPreference", """{"kind":"toggle","id":1,"value":true,"extra":1}""")]
    [InlineData("setGraphics", """{"path":"C:\\Work\\closed.SLDPRT","kind":"view"}""")]
    [InlineData("setGraphics", """{"path":"C:\\Work\\part.SLDPRT","kind":"ceiling"}""")]
    [InlineData("busyCall", """{"path":"C:\\Work\\closed.SLDPRT"}""")]
    [InlineData("setCommandInProgress", """{"holdMs":-1}""")]
    public void Bad_arguments_are_refused_before_anything_changes(string what, string args)
    {
        _settings.OpenDocument(Part);
        using var document = JsonDocument.Parse($$"""{"what":"{{what}}","args":{{args}}}""");
        Assert.ThrowsAny<ArgumentException>(() => TestJobs.Run(document.RootElement, _settings, _journal, Ct));
        Assert.Empty(_events);
        Assert.Empty(OnDisk());
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private System.Text.Json.Nodes.JsonObject Run(string what, object args) => TestJobs.Run(Payload(what, args), _settings, _journal, Ct);

    private static JsonElement Payload(string what, object args) => JsonSerializer.SerializeToElement(new { what, args });

    private IReadOnlyList<JournalEntry> OnDisk() => Store.Load()?.EntriesFor(42, Start) ?? [];
}
