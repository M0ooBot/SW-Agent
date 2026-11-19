using System.Runtime.ExceptionServices;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Tray;
using Xunit;

namespace SwAgent.Bridge.Tests.Tray;

/// <summary>
/// The real tray icon over a bridge of fake workers: created with an icon and shown, and the log saying what Windows did
/// with it (`tray.shown`). On a desktop with a notification area (a developer's session) the shell must have it; where
/// there is none (a CI service session) the log must say so instead (`tray.notShown`).
/// </summary>
public sealed class TrayIconTests
{
    [Fact]
    public async Task The_icon_is_created_visible_with_an_icon_and_the_log_says_where_Windows_shows_it()
    {
        await using var bridge = await BridgeUnderTest.StartAsync();
        OnSta(() =>
        {
            using (var tray = new TrayIcon(bridge.Host, "traytest", () => { }, bridge.Log))
            {
                var icon = tray.NotifyIcon;
                Assert.True(icon.Visible);
                Assert.NotNull(icon.Icon);
                Assert.StartsWith("SW-Agent: ", icon.Text, StringComparison.Ordinal);
                // WinForms still keeps the icon's window and id where TrayPresence reads them.
                Assert.NotNull(TrayPresence.Identity(icon));
                if (HasNotificationArea())
                {
                    Assert.Equal(TrayPlace.Present, TrayPresence.Find(icon));
                    Assert.Contains(bridge.Log.Lines, l => l.StartsWith("tray.shown \"SW-Agent (traytest)\" ", StringComparison.Ordinal));
                    icon.Visible = false;
                    Assert.Equal(TrayPlace.Absent, TrayPresence.Find(icon)); // the check tells a missing icon apart
                }
                else
                {
                    Assert.True(bridge.Log.Has("tray.notShown"));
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

    private static bool HasNotificationArea() =>
        System.Diagnostics.Process.GetProcessesByName("explorer").Any(p => p.SessionId == System.Diagnostics.Process.GetCurrentProcess().SessionId)
        && Environment.UserInteractive;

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
