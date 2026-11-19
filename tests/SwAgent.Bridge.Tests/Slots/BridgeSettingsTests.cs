using SwAgent.Bridge.Slots;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Bridge.Tests.Slots;

/// <summary>settings.json's pin (SPEC/02 §9.2) and recycle thresholds (§8).</summary>
public sealed class BridgeSettingsTests : IDisposable
{
    private static readonly DateTimeOffset Started = new(2026, 11, 18, 8, 0, 0, TimeSpan.Zero);
    private readonly TempFolder _temp = new();
    private readonly MemoryLog _log = new();

    private string SettingsPath => new DataRoot(_temp.Path).SettingsJsonPath;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void A_pin_is_written_read_and_removed_and_the_rest_of_the_file_stays()
    {
        File.WriteAllText(SettingsPath, """{"deadlines": {"query": 30}, "slots": {"user": {"other": true}}}""");
        var settings = new BridgeSettings(SettingsPath, _log);

        Assert.True(settings.SetPinned(SlotId.User, new InstanceRef(4242, Started)));
        Assert.Equal(new InstanceRef(4242, Started), new BridgeSettings(SettingsPath, _log).Pinned(SlotId.User));
        Assert.Contains("\"deadlines\"", File.ReadAllText(SettingsPath), StringComparison.Ordinal);
        Assert.Contains("\"other\"", File.ReadAllText(SettingsPath), StringComparison.Ordinal);

        Assert.True(settings.SetPinned(SlotId.User, null));
        Assert.Null(settings.Pinned(SlotId.User));
        Assert.Contains("\"other\"", File.ReadAllText(SettingsPath), StringComparison.Ordinal);
    }

    [Fact]
    public void The_recycle_thresholds_default_to_the_designs_and_the_file_sets_them()
    {
        Assert.Equal(RecycleThresholds.Default, new BridgeSettings(SettingsPath, _log).Recycle);
        Assert.Equal(1536L * 1024 * 1024, RecycleThresholds.Default.PrivateBytes);
        Assert.Equal(200, RecycleThresholds.Default.ScriptsLoaded);

        File.WriteAllText(SettingsPath, """{"worker": {"recycle": {"privateBytes": 1000}}}""");
        Assert.Equal(new RecycleThresholds(1000, 200), new BridgeSettings(SettingsPath, _log).Recycle);
        Assert.True(new RecycleThresholds(1000, 200).Due(1001, 0));
        Assert.True(new RecycleThresholds(1000, 200).Due(0, 200));
        Assert.False(new RecycleThresholds(1000, 200).Due(1000, 199));
    }

    [Fact]
    public void A_missing_file_is_created_with_the_pin()
    {
        Assert.False(File.Exists(SettingsPath));
        Assert.True(new BridgeSettings(SettingsPath, _log).SetPinned(SlotId.User, new InstanceRef(4242, Started)));
        Assert.Equal(new InstanceRef(4242, Started), new BridgeSettings(SettingsPath, _log).Pinned(SlotId.User));
    }

    [Fact]
    public void A_file_that_cannot_be_read_is_never_written_over()
    {
        const string Damaged = """{ "worker": {"recycle": {"privateBytes": 1000}}, oops""";
        File.WriteAllText(SettingsPath, Damaged);
        var settings = new BridgeSettings(SettingsPath, _log);

        Assert.False(settings.SetPinned(SlotId.User, new InstanceRef(4242, Started)));
        Assert.Equal(Damaged, File.ReadAllText(SettingsPath)); // what it holds is the user's to repair, not lost
        Assert.Contains(_log.Lines, l => l.StartsWith("settings.notWritten", StringComparison.Ordinal) && l.Contains("not written over", StringComparison.Ordinal));

        // Locked by another program: not read, so not written either.
        File.WriteAllText(SettingsPath, """{"worker": {"recycle": {"privateBytes": 1000}}}""");
        using (new FileStream(SettingsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.False(settings.SetPinned(SlotId.User, new InstanceRef(4242, Started)));
        Assert.Equal("""{"worker": {"recycle": {"privateBytes": 1000}}}""", File.ReadAllText(SettingsPath));
        Assert.True(settings.SetPinned(SlotId.User, new InstanceRef(4242, Started))); // readable again: written, the rest kept
        Assert.Contains("\"privateBytes\": 1000", File.ReadAllText(SettingsPath), StringComparison.Ordinal);
    }

    [Fact]
    public void A_file_that_is_not_json_is_taken_as_empty_and_logged()
    {
        File.WriteAllText(SettingsPath, "{ nope");
        var settings = new BridgeSettings(SettingsPath, _log);
        Assert.Null(settings.Pinned(SlotId.User));
        Assert.Equal(RecycleThresholds.Default, settings.Recycle);
        Assert.True(_log.Has("settings.unreadable"));
    }
}
