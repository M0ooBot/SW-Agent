using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Tests.Support;
#if DEBUG
using SwAgent.Core;
using SwAgent.Core.Safety;
#endif
using Xunit;

namespace SwAgent.Bridge.Tests.Safety;

/// <summary>
/// The safety mode through a running bridge (SPEC/11 §5.1, §12 S1): <c>sw_status.safetyMode</c>, <c>status.json</c>, the
/// Debug <c>safety-mode</c> command, a restart, and a hand edit of settings.json while the bridge runs.
/// </summary>
public sealed class SafetyModeBridgeTests
{
    [Fact]
    public async Task A_new_install_is_guarded_in_sw_status_and_status_json()
    {
        await using var bridge = await BridgeUnderTest.StartAsync();
        await using var client = await bridge.ConnectAsync();
        var status = await StatusAsync(client);
        Assert.Equal("guarded", status["safetyMode"]!["mode"]!.GetValue<string>());
        Assert.Null(status["safetyMode"]!["since"]);
        Assert.Equal("guarded", status["writeCapabilities"]!["safetyMode"]!.GetValue<string>());
        Assert.DoesNotContain("safety mode", status["summary"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("guarded", (await StatusFileAsync(bridge, "guarded"))["mode"]!.GetValue<string>());
    }

#if DEBUG
    [Fact]
    public async Task The_mode_set_as_the_tray_does_survives_a_restart_and_a_hand_edit_waits_for_the_next_start()
    {
        using var folder = new TempFolder();
        var setup = new BridgeSetup { ExistingDataRoot = new DataRoot(Path.Combine(folder.Path, "data")), TestCommands = true, Instance = FakeWorkers.NewInstance() };
        await using (var first = await BridgeUnderTest.StartAsync(setup))
        {
            Assert.Equal("guarded", (await SessionsAndCommandsTests.CommandAsync(first, "safety-mode")).GetProperty("message").GetString());
            Assert.True((await SessionsAndCommandsTests.CommandAsync(first, "safety-mode auto")).GetProperty("ok").GetBoolean());
            Assert.Equal(SafetyMode.Auto, first.Host.SafetyMode.Current);
            await using var client = await first.ConnectAsync();
            var status = await StatusAsync(client);
            Assert.Equal("auto", status["safetyMode"]!["mode"]!.GetValue<string>());
            Assert.NotNull(status["safetyMode"]!["since"]);
            Assert.Contains("safety mode to Auto", status["summary"]!.GetValue<string>(), StringComparison.Ordinal);
            await StatusFileAsync(first, "auto");

            // A hand edit while the bridge runs is ignored: only the tray changes the mode.
            File.WriteAllText(first.DataRoot.SettingsJsonPath, """{"safetyMode": "ask"}""");
            Assert.Equal("auto", (await StatusAsync(client))["safetyMode"]!["mode"]!.GetValue<string>());
            Assert.Equal("auto", (await SessionsAndCommandsTests.CommandAsync(first, "safety-mode")).GetProperty("message").GetString());
        }
        await using (var second = await BridgeUnderTest.StartAsync(setup))
        {
            // The next start reads the edit, dated by the file's last write, as changed outside the tray.
            await using var client = await second.ConnectAsync();
            var status = await StatusAsync(client);
            Assert.Equal("ask", status["safetyMode"]!["mode"]!.GetValue<string>());
            Assert.NotNull(status["safetyMode"]!["since"]);
            Assert.Equal(SwAgent.Bridge.Safety.SafetyModeStartNotice.ChangedOutsideTray, second.Host.SafetyMode.StartNotice);

            Assert.True((await SessionsAndCommandsTests.CommandAsync(second, "safety-mode guarded")).GetProperty("ok").GetBoolean());
            Assert.True((await SessionsAndCommandsTests.CommandAsync(second, "safety-mode ask")).GetProperty("ok").GetBoolean());
        }
        await using (var third = await BridgeUnderTest.StartAsync(setup))
        {
            Assert.Equal(SafetyMode.Ask, third.Host.SafetyMode.Current);
            Assert.Equal(SwAgent.Bridge.Safety.SafetyModeStartNotice.None, third.Host.SafetyMode.StartNotice);
            await StatusFileAsync(third, "ask");
        }
    }

    [Fact]
    public async Task The_safety_mode_command_needs_a_test_instance()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup { TestCommands = true });
        var answer = await SessionsAndCommandsTests.CommandAsync(bridge, "safety-mode auto");
        Assert.False(answer.GetProperty("ok").GetBoolean());
        Assert.Contains("unknown command 'safety-mode'", answer.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Equal(SafetyMode.Guarded, bridge.Host.SafetyMode.Current);
    }

    [Theory]
    [InlineData("safety-mode Auto")]
    [InlineData("safety-mode unrestricted")]
    [InlineData("safety-mode ask auto")]
    public async Task A_bad_mode_is_refused_and_changes_nothing(string command)
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup { TestCommands = true, Instance = FakeWorkers.NewInstance() });
        var answer = await SessionsAndCommandsTests.CommandAsync(bridge, command);
        Assert.False(answer.GetProperty("ok").GetBoolean());
        Assert.Contains("guarded, ask or auto", answer.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Equal(SafetyMode.Guarded, bridge.Host.SafetyMode.Current);
        Assert.False(File.Exists(bridge.DataRoot.SettingsJsonPath));
    }

    [Fact]
    public async Task A_change_over_an_unreadable_settings_file_is_refused_with_the_reason()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            TestCommands = true, Instance = FakeWorkers.NewInstance(),
            BeforeStart = root => File.WriteAllText(root.SettingsJsonPath, "{ not json"),
        });
        Assert.Equal(SwAgent.Bridge.Safety.SafetyModeStartNotice.SettingsUnreadable, bridge.Host.SafetyMode.StartNotice);
        var answer = await SessionsAndCommandsTests.CommandAsync(bridge, "safety-mode auto");
        Assert.False(answer.GetProperty("ok").GetBoolean());
        Assert.Contains("cannot read settings.json", answer.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Equal(SafetyMode.Guarded, bridge.Host.SafetyMode.Current);
        Assert.Equal("{ not json", File.ReadAllText(bridge.DataRoot.SettingsJsonPath));
    }
#endif

    private static async Task<JsonObject> StatusAsync(BridgeUnderTest.Client client)
    {
        var (status, error) = await client.CallAsync("sw_status");
        Assert.False(error, status.ToJsonString());
        return status;
    }

    // status.json is rewritten within its interval after a change; wait for the mode to show.
    private static async Task<JsonObject> StatusFileAsync(BridgeUnderTest bridge, string mode)
    {
        JsonObject? safety = null;
        await FakeWorkers.Until(() =>
        {
            try
            {
                safety = JsonNode.Parse(File.ReadAllText(bridge.DataRoot.StatusJsonPath))?["safetyMode"] as JsonObject;
            }
            catch (Exception error) when (error is IOException or JsonException)
            {
                return false;
            }
            return safety?["mode"]?.GetValue<string>() == mode;
        }, TimeSpan.FromSeconds(10), "status.json's safetyMode " + mode);
        return safety!;
    }
}
