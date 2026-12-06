using System.Text.Json.Nodes;
using SwAgent.Bridge.Safety;
using SwAgent.Bridge.Slots;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Core;
using SwAgent.Core.Safety;
using Xunit;

namespace SwAgent.Bridge.Tests.Safety;

/// <summary>The user's safety mode in settings.json and in the bridge (SPEC/11 §5.1 items 1 and 2, §5.2 item 5).</summary>
public sealed class SafetyModeSettingTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    private readonly TempFolder _temp = new();
    private readonly MemoryLog _log = new();
    private readonly FixedTime _time = new(Now);

    private string SettingsPath => new DataRoot(_temp.Path).SettingsJsonPath;

    public void Dispose() => _temp.Dispose();

    private SafetyModeSetting Start() => new(new BridgeSettings(SettingsPath, _log), _log, _time);

    [Theory]
    [InlineData(null)]
    [InlineData("""{"safetyMode": "unrestricted"}""")]
    [InlineData("""{"safetyMode": "Auto"}""")]
    [InlineData("""{"safetyMode": true}""")]
    [InlineData("""{"safetyMode": "auto", oops""")]
    public void A_missing_unknown_or_unreadable_mode_is_guarded(string? content)
    {
        if (content is not null)
            File.WriteAllText(SettingsPath, content);
        var setting = Start();
        Assert.Equal(SafetyMode.Guarded, setting.Current);
        Assert.Null(setting.Stored.Since);
        Assert.False(setting.Stored.AutoConfirmed);
    }

    [Fact]
    public void A_mode_is_saved_with_its_time_and_read_by_the_next_start_and_the_rest_of_the_file_stays()
    {
        File.WriteAllText(SettingsPath, """{"developerExtensions": true, "slots": {"user": {"other": 1}}}""");
        var setting = Start();
        Assert.Null(setting.Set(SafetyMode.Auto, confirmAuto: true));
        Assert.Equal(SafetyMode.Auto, setting.Current);

        var file = JsonNode.Parse(File.ReadAllText(SettingsPath))!;
        Assert.Equal("auto", file["safetyMode"]!.GetValue<string>());
        Assert.Equal(Now, DateTimeOffset.Parse(file["safetyModeSince"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture));
        Assert.True(file["safetyModeAutoConfirmed"]!.GetValue<bool>());
        Assert.True(file["developerExtensions"]!.GetValue<bool>());
        Assert.Equal(1, file["slots"]!["user"]!["other"]!.GetValue<int>());

        var restarted = Start();
        Assert.Equal(new StoredSafetyMode(SafetyMode.Auto, Now, AutoConfirmed: true), restarted.Stored);
        Assert.Equal(SafetyMode.Auto, ((ISafetyModeSource)restarted).Current);
    }

    [Fact]
    public void A_hand_edit_while_the_bridge_runs_has_no_effect_until_the_next_start()
    {
        var setting = Start();
        Assert.Null(setting.Set(SafetyMode.Ask));
        File.WriteAllText(SettingsPath, """{"safetyMode": "auto"}""");
        Assert.Equal(SafetyMode.Ask, setting.Current);

        // The next start reads the edit, dated by the file's last write since it carries no time of its own.
        var written = new DateTimeOffset(File.GetLastWriteTimeUtc(SettingsPath), TimeSpan.Zero);
        var restarted = Start();
        Assert.Equal(SafetyMode.Auto, restarted.Current);
        Assert.Equal(written, restarted.Stored.Since);
        Assert.False(restarted.Stored.AutoConfirmed);
    }

    [Fact]
    public void A_change_over_an_unreadable_file_is_refused_and_the_mode_stays()
    {
        var setting = Start();
        Assert.Null(setting.Set(SafetyMode.Ask));
        const string Damaged = """{"safetyMode": "ask", oops""";
        File.WriteAllText(SettingsPath, Damaged);
        var changes = 0;
        setting.Changed += _ => changes++;

        var refused = setting.Set(SafetyMode.Auto);
        Assert.NotNull(refused);
        Assert.Contains("cannot be read", refused, StringComparison.Ordinal);
        Assert.Equal(SafetyMode.Ask, setting.Current);
        Assert.Equal(0, changes);
        Assert.Equal(Damaged, File.ReadAllText(SettingsPath)); // the user's to repair, never written over
        Assert.True(_log.Has("safetyMode.notChanged"));

        // Locked by another program: refused too.
        File.WriteAllText(SettingsPath, "{}");
        using (new FileStream(SettingsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.NotNull(setting.Set(SafetyMode.Auto));
        Assert.Equal(SafetyMode.Ask, setting.Current);
    }

    [Fact]
    public void Moving_to_a_stricter_mode_raises_tightened_before_changed()
    {
        var setting = Start();
        List<string> events = [];
        setting.Tightened += change => events.Add($"tightened {change.Previous}->{change.Current}");
        setting.Changed += change => events.Add($"changed {change.Previous}->{change.Current}");

        Assert.Null(setting.Set(SafetyMode.Auto));
        Assert.Null(setting.Set(SafetyMode.Ask));
        Assert.Null(setting.Set(SafetyMode.Ask)); // no change, no event
        Assert.Null(setting.Set(SafetyMode.Guarded));
        Assert.Null(setting.Set(SafetyMode.Ask));

        Assert.Equal(
        [
            "changed Guarded->Auto",
            "tightened Auto->Ask", "changed Auto->Ask",
            "tightened Ask->Guarded", "changed Ask->Guarded",
            "changed Guarded->Ask",
        ], events);
    }

    [Theory]
    [InlineData(SafetyMode.Guarded, SafetyMode.Ask, false)]
    [InlineData(SafetyMode.Ask, SafetyMode.Auto, false)]
    [InlineData(SafetyMode.Guarded, SafetyMode.Auto, false)]
    [InlineData(SafetyMode.Auto, SafetyMode.Ask, true)]
    [InlineData(SafetyMode.Auto, SafetyMode.Guarded, true)]
    [InlineData(SafetyMode.Ask, SafetyMode.Guarded, true)]
    [InlineData(SafetyMode.Ask, SafetyMode.Ask, false)]
    public void Stricter_is_toward_guarded(SafetyMode from, SafetyMode to, bool stricter) =>
        Assert.Equal(stricter, SafetyModeText.IsStricter(from, to));

    [Fact]
    public void Auto_confirmation_is_kept_once_given_and_survives_other_modes()
    {
        var setting = Start();
        Assert.Null(setting.Set(SafetyMode.Auto));
        Assert.False(setting.Stored.AutoConfirmed); // the Debug command sets Auto without the tray's window
        Assert.Null(setting.Set(SafetyMode.Auto, confirmAuto: true));
        Assert.True(setting.Stored.AutoConfirmed);
        Assert.Equal(Now, setting.Stored.Since);
        Assert.Null(setting.Set(SafetyMode.Guarded));
        Assert.True(Start().Stored.AutoConfirmed);
    }

    [Theory]
    [InlineData(SafetyMode.Guarded, "guarded", "Guarded")]
    [InlineData(SafetyMode.Ask, "ask", "Ask")]
    [InlineData(SafetyMode.Auto, "auto", "Auto")]
    public void Wire_names_round_trip(SafetyMode mode, string wire, string name)
    {
        Assert.Equal(wire, SafetyModeText.ToWire(mode));
        Assert.Equal(mode, SafetyModeText.Parse(wire));
        Assert.Equal(name, SafetyModeText.Name(mode));
        Assert.NotEmpty(SafetyModeText.Description(mode));
        Assert.Null(SafetyModeText.Parse(name.ToUpperInvariant()));
    }

    [Fact]
    public void Status_reports_the_mode_and_relaxes_nothing_before_later_stages()
    {
        foreach (var mode in SafetyModeText.All)
        {
            var status = SafetyModePolicy.Status(new StoredSafetyMode(mode, Now, false));
            Assert.Equal(SafetyModeText.ToWire(mode), status["mode"]!.GetValue<string>());
            Assert.Equal(Now.ToString("O", System.Globalization.CultureInfo.InvariantCulture), status["since"]!.GetValue<string>());
            Assert.Empty(status["relaxes"]!.AsArray());
            Assert.Equal("unavailable", status["unrestrictedSnippets"]!.GetValue<string>());
            Assert.Equal("unavailable", status["observedReads"]!.GetValue<string>());
            Assert.Empty(status["allowances"]!.AsArray());
            Assert.Contains("floor.private-data-root", status["floor"]!.AsArray().Select(id => id!.GetValue<string>()));
            Assert.Equal(["floor-ask.discard-unsaved"], status["floorAsk"]!.AsArray().Select(id => id!.GetValue<string>()));
            Assert.Equal("tray-confirmation", SafetyModePolicy.ApprovalPolicy("tray-confirmation", mode));
        }
        Assert.Null(SafetyModePolicy.Status(StoredSafetyMode.Default)["since"]);
    }

    [Theory]
    [InlineData(SafetyMode.Auto, false, SafetyMode.Auto)]
    [InlineData(SafetyMode.Auto, true, SafetyMode.Guarded)]
    [InlineData(SafetyMode.Ask, true, SafetyMode.Guarded)]
    [InlineData(SafetyMode.Guarded, false, SafetyMode.Guarded)]
    public void Extensions_and_service_clients_run_guarded(SafetyMode mode, bool serviceOrExtension, SafetyMode effective) =>
        Assert.Equal(effective, SafetyModePolicy.Effective(mode, serviceOrExtension));

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
