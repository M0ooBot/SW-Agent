using System.Runtime.ExceptionServices;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Tray;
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
