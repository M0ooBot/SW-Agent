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

    private string RecordPath => new DataRoot(_temp.Path).SafetyModeRecordPath;

    private SafetyModeSetting Start() => new(new BridgeSettings(SettingsPath, _log), RecordPath, _log, _time);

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
        Assert.Equal(SafetyModePolicy.AutoPolicyVersion, file["safetyModeAutoConfirmedVersion"]!.GetValue<int>());
        Assert.True(file["developerExtensions"]!.GetValue<bool>());
        Assert.Equal(1, file["slots"]!["user"]!["other"]!.GetValue<int>());

        var restarted = Start();
        Assert.Equal(new StoredSafetyMode(SafetyMode.Auto, Now, SafetyModePolicy.AutoPolicyVersion), restarted.Stored);
        Assert.Equal(SafetyModeStartNotice.None, restarted.StartNotice);
        Assert.Equal(SafetyMode.Auto, ((ISafetyModeSource)restarted).Current);
    }

    [Fact]
    public void A_hand_edit_while_the_bridge_runs_has_no_effect_and_the_next_start_says_it_was_changed_outside_the_tray()
    {
        var setting = Start();
        Assert.Null(setting.Set(SafetyMode.Ask));
        File.WriteAllText(SettingsPath, """{"safetyMode": "ask", "safetyModeSince": "2020-01-01T00:00:00.0000000+00:00", "developerExtensions": true}""");
        Assert.Equal(SafetyMode.Ask, setting.Current);

        // The next start reads the edit, dated by the file's last write, not the time it claims, and flags it.
        var written = new DateTimeOffset(File.GetLastWriteTimeUtc(SettingsPath), TimeSpan.Zero);
        var restarted = Start();
        Assert.Equal(SafetyMode.Ask, restarted.Current);
        Assert.Equal(written, restarted.Stored.Since);
        Assert.Equal(SafetyModeStartNotice.ChangedOutsideTray, restarted.StartNotice);
        Assert.True(_log.Has("safetyMode.changedOutsideTray"));

        // Said once: the bridge saved the mode as found, so the start after agrees, and the other settings are kept.
        var again = Start();
        Assert.Equal(SafetyMode.Ask, again.Current);
        Assert.Equal(written, again.Stored.Since);
        Assert.Equal(SafetyModeStartNotice.None, again.StartNotice);
        Assert.Contains("\"developerExtensions\": true", File.ReadAllText(SettingsPath), StringComparison.Ordinal);
    }

    [Fact]
    public void A_hand_edit_to_auto_without_its_confirmation_starts_in_guarded()
    {
        File.WriteAllText(SettingsPath, """{"safetyMode": "auto", "safetyModeSince": "2026-12-05T12:00:00.0000000+00:00", "safetyModeAutoConfirmed": true}""");
        var setting = Start();
        Assert.Equal(SafetyMode.Guarded, setting.Current);
        Assert.Equal(SafetyModeStartNotice.AutoNotConfirmed, setting.StartNotice);
        Assert.True(_log.Has("safetyMode.autoNotConfirmed"));

        // An earlier version's confirmation does not cover what a later Auto does.
        File.WriteAllText(SettingsPath, $$"""{"safetyMode": "auto", "safetyModeAutoConfirmedVersion": {{SafetyModePolicy.AutoPolicyVersion - 1}}}""");
        Assert.Equal(SafetyMode.Guarded, Start().Current);
    }

    [Fact]
    public void Every_write_of_settings_json_puts_back_the_mode_the_bridge_holds()
    {
        var settings = new BridgeSettings(SettingsPath, _log);
        var setting = new SafetyModeSetting(settings, RecordPath, _log, _time);
        Assert.Null(setting.Set(SafetyMode.Ask));

        // An agent's edit, then a developer extensions toggle: the edit is not kept.
        File.WriteAllText(SettingsPath, """{"safetyMode": "auto", "safetyModeAutoConfirmedVersion": 99}""");
        Assert.True(settings.SetDeveloperExtensions(true));
        var file = JsonNode.Parse(File.ReadAllText(SettingsPath))!;
        Assert.Equal("ask", file["safetyMode"]!.GetValue<string>());
        Assert.Equal(0, file["safetyModeAutoConfirmedVersion"]!.GetValue<int>());
        Assert.True(file["developerExtensions"]!.GetValue<bool>());
        Assert.Equal(SafetyModeStartNotice.None, Start().StartNotice);

        // Never set: an edit's safety fields are removed.
        File.Delete(SettingsPath);
        File.Delete(RecordPath);
        var fresh = new BridgeSettings(SettingsPath, _log);
        _ = new SafetyModeSetting(fresh, RecordPath, _log, _time);
        File.WriteAllText(SettingsPath, """{"safetyMode": "auto"}""");
        Assert.True(fresh.SetDeveloperExtensions(false));
        Assert.Null(JsonNode.Parse(File.ReadAllText(SettingsPath))!["safetyMode"]);
    }

    [Fact]
    public void An_unreadable_settings_file_at_start_is_guarded_and_reported()
    {
        File.WriteAllText(SettingsPath, "{ not json");
        var setting = Start();
        Assert.Equal(SafetyMode.Guarded, setting.Current);
        Assert.Equal(SafetyModeStartNotice.SettingsUnreadable, setting.StartNotice);
    }

    [Fact]
    public async Task A_mode_change_waits_for_an_admission_under_way_and_later_admissions_see_it()
    {
        var setting = Start();
        Assert.Null(setting.Set(SafetyMode.Auto, confirmAuto: true));
        using var inside = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        SafetyMode? admittedUnder = null;
        var admission = Task.Run(() => setting.Admit(mode =>
        {
            admittedUnder = mode;
            inside.Set();
            release.Wait(TestContext.Current.CancellationToken);
        }), TestContext.Current.CancellationToken);
        Assert.True(inside.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        var change = Task.Run(() => setting.Set(SafetyMode.Guarded), TestContext.Current.CancellationToken);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.False(change.IsCompleted); // waits for the admission
        Assert.Equal(SafetyMode.Auto, setting.Current); // readers never wait
        release.Set();
        await Task.WhenAll(admission, change).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Null(await change);
        Assert.Equal(SafetyMode.Auto, admittedUnder);
        setting.Admit(mode => admittedUnder = mode);
        Assert.Equal(SafetyMode.Guarded, admittedUnder);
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
        Assert.Contains("cannot read settings.json", refused, StringComparison.Ordinal);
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

    // Stages S2, S3 and S4a: proof, scope and backup (waivable write rules), approval (the confirmation skip) and mode (the
    // unrestricted snippet), in class order. Ask (S5) relaxes the same through its review, except the confirmation it keeps.
    private static readonly string[] AutoRelaxes = ["proof", "scope", "backup", "approval", "mode"];
    private static readonly string[] AskRelaxes = ["proof", "scope", "backup", "mode"];
    private static readonly string[] AutoPaths =
        ["observed-read", "step-export-scope", "loaded-part-export", "step-export-batch", "disk-observation-by-hash", "reparse-file-identity",
         "loaded-part-edit", "weaker-backup", "cleanup-unproven", "cleanup-across-changes"];

    [Fact]
    public void Status_reports_the_mode_and_what_this_build_relaxes_in_it()
    {
        foreach (var mode in SafetyModeText.All)
        {
            var status = SafetyModePolicy.Status(new StoredSafetyMode(mode, Now, 0));
            var auto = mode == SafetyMode.Auto;
            Assert.Equal(SafetyModeText.ToWire(mode), status["mode"]!.GetValue<string>());
            Assert.Equal(Now.ToString("O", System.Globalization.CultureInfo.InvariantCulture), status["since"]!.GetValue<string>());
            // Stages S2, S3 and S4a: Auto skips confirmations, runs unrestricted snippets, waives proof, scope and backup write rules
            // with a relaxed path, and runs the observed read for the read path (reported as a relaxed path, not a relaxed class);
            // Ask (S5) asks about the same in its override review, and keeps the tray confirmations.
            var ask = mode == SafetyMode.Ask;
            Assert.Equal(auto ? AutoRelaxes : ask ? AskRelaxes : [], status["relaxes"]!.AsArray().Select(item => item!.GetValue<string>()));
            Assert.Equal(auto || ask ? AutoPaths : [], status["relaxedPaths"]!.AsArray().Select(name => name!.GetValue<string>()));
            Assert.Equal(auto ? "available" : ask ? "ask" : "unavailable", status["unrestrictedSnippets"]!.GetValue<string>());
            Assert.Equal(auto ? "available" : ask ? "ask" : "unavailable", status["observedReads"]!.GetValue<string>());
            Assert.Empty(status["allowances"]!.AsArray());
            Assert.Contains("floor.private-data-root", status["floor"]!.AsArray().Select(id => id!.GetValue<string>()));
            Assert.Equal(["floor-ask.discard-unsaved"], status["floorAsk"]!.AsArray().Select(id => id!.GetValue<string>()));
            Assert.Equal(auto ? "mode-skipped" : "tray-confirmation", SafetyModePolicy.ApprovalPolicy("tray-confirmation", mode));
            Assert.Equal(auto ? "mode-skipped" : "tray-confirmation-for-cleanup", SafetyModePolicy.ApprovalPolicy("tray-confirmation-for-cleanup", mode));
            Assert.Equal("risk-based", SafetyModePolicy.ApprovalPolicy("risk-based", mode));
            Assert.Equal("none", SafetyModePolicy.ApprovalPolicy("none", mode));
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