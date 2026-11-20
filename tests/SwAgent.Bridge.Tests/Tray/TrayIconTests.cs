using System.Runtime.ExceptionServices;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Tray;
using SwAgent.Bridge.Worker;
using Xunit;

namespace SwAgent.Bridge.Tests.Tray;

/// <summary>
/// The real tray icon over a bridge of fake workers: shown with SW-Agent's icon, the test instance's name kept in its text
/// (SPEC/02 §14), and the log saying what Windows did with it (`tray.shown`). Opt-in (SWAGENT_TRAY_LIVE=1, set in CI and
/// by hand): the icon belongs to the test host, and Windows keeps a record of it per executable path for good (Settings
/// > Other system tray icons), one more for every build folder a check.cmd run would use.
/// </summary>
public sealed class TrayIconTests
{
    private static bool Live => Environment.GetEnvironmentVariable("SWAGENT_TRAY_LIVE") == "1";

    [Fact]
    public async Task The_icon_is_shown_with_its_name_and_icon_and_the_log_says_where_Windows_shows_it()
    {
        Assert.SkipUnless(Live, "Puts a real icon in the notification area: set SWAGENT_TRAY_LIVE=1 to run it (CI does).");
        await using var bridge = await BridgeUnderTest.StartAsync();
        OnSta(() =>
        {
            using (var tray = new TrayIcon(bridge.Host, "traytest", () => { }, bridge.Log))
            {
                var icon = tray.NotifyIcon;
                Assert.True(icon.Visible);
                Assert.StartsWith("SW-Agent (traytest): ", icon.Text, StringComparison.Ordinal);
                Assert.StartsWith("SW-Agent (traytest): ", icon.ContextMenuStrip!.Items[0].Text, StringComparison.Ordinal);
                using (var image = icon.Icon!.ToBitmap())
                    TrayIconImageTests.AssertNode(image.GetPixel(image.Width / 2, image.Height / 2)); // SW-Agent's icon, not the stock one
                // WinForms still keeps the icon's window and id where TrayPresence reads them.
                Assert.NotNull(TrayPresence.Identity(icon));
                if (BridgeNative.HasNotificationArea())
                {
                    Assert.Equal(TrayPlace.Present, TrayPresence.Find(icon).Place);
                    Assert.Contains(bridge.Log.Lines, l => l.StartsWith("tray.shown \"SW-Agent (traytest)\" ", StringComparison.Ordinal));
                    icon.Visible = false;
                    Assert.Equal(TrayPlace.Absent, TrayPresence.Find(icon).Place); // the check tells a missing icon apart
                }
                else
                {
                    // No taskbar (a service session): absent, and checked again later.
                    Assert.Contains(bridge.Log.Lines, l => l.StartsWith("tray.notShown \"SW-Agent (traytest)\": not in the notification area yet ", StringComparison.Ordinal));
                }
            }
        });
    }

    [Fact]
    public async Task The_named_windows_menu_stops_a_real_worker_and_recovers_without_solidworks()
    {
        var worker = Environment.GetEnvironmentVariable("SWAGENT_TEST_REAL_TRAY_WORKER");
        Assert.SkipUnless(Live && !string.IsNullOrWhiteSpace(worker),
            "Set SWAGENT_TRAY_LIVE=1 and SWAGENT_TEST_REAL_TRAY_WORKER to the checked Debug Host executable.");
        Assert.True(Path.IsPathFullyQualified(worker!));
        Assert.True(File.Exists(worker));
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InstallPackage = false,
            KillEnabled = true,
            AllowedOnly = [],
            Supervisor = options => options with { Launch = new WorkerLaunch(worker!, ["--test-sleep-job"]) },
        });
        await using var client = await bridge.ConnectAsync();
        var initial = bridge.Host.Supervisor.Snapshot().WorkerPid;
        Assert.NotNull(initial);
        var outstanding = client.CallAsync("test_sleep", new { seconds = 120 });
        await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot().RunningJob is not null,
            TimeSpan.FromSeconds(5), "the real worker's quiet job");

        OnSta(() =>
        {
            using var tray = new TrayIcon(bridge.Host, "real-tray-stop", () => { }, bridge.Log);
            var items = tray.NotifyIcon.ContextMenuStrip!.Items;
            Assert.StartsWith("SW-Agent (real-tray-stop): ", items[0].Text, StringComparison.Ordinal);
            var stop = items.Cast<System.Windows.Forms.ToolStripItem>().Single(item => item.Text == "Stop now");
            Assert.True(stop.Available);
            Assert.True(stop.Enabled);
            stop.PerformClick();
        });

        var (reply, error) = await outstanding.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        Assert.True(error, reply.ToJsonString());
        Assert.Equal("cancelled", reply["error"]!["code"]!.GetValue<string>());
        Assert.Contains("stopped from the tray", reply["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
        await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot() is { State: BridgeState.Ready, WorkerPid: { } current } &&
            current != initial, TimeSpan.FromSeconds(15), "the replacement real worker");
        Assert.Contains(bridge.Log.Lines, line => line.Contains("worker.stopNow", StringComparison.Ordinal));
    }

    [Fact]
    public void A_path_under_a_known_folder_is_read_back_as_Explorer_records_it()
    {
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        Assert.Equal(Path.Combine(system, "explorer.exe"), TrayPresence.ExpandKnownFolder(@"{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\explorer.exe"), ignoreCase: true);
        Assert.Equal(@"C:\Tools\SwAgent.Bridge.exe", TrayPresence.ExpandKnownFolder(@"C:\Tools\SwAgent.Bridge.exe"));
        Assert.Equal(@"{not a guid}\x.exe", TrayPresence.ExpandKnownFolder(@"{not a guid}\x.exe"));
    }

    private static void OnSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
#pragma warning disable CA1031 // rethrown on the test's thread
            catch (Exception ex)
#pragma warning restore CA1031
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }
}
