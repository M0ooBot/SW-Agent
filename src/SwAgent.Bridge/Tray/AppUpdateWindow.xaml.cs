using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using SwAgent.Bridge.Updates;

namespace SwAgent.Bridge.Tray;

internal partial class AppUpdateWindow : Window
{
    private readonly AppRelease _release;
    private readonly IBridgeLog _log;

    public AppUpdateWindow(AppRelease release, IBridgeLog log)
    {
        InitializeComponent();
        _release = release;
        _log = log;
        VersionText.Text = $"SW-Agent {release.Version} is available";
    }

    private void Approve(object sender, RoutedEventArgs args) => DialogResult = true;

    private void OpenReleaseNotes(object sender, RoutedEventArgs args)
    {
        if (!OpenNotes(_release, _log))
            System.Windows.MessageBox.Show(this, "Windows could not open the release notes.",
                Title, MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    internal static bool OpenNotes(AppRelease release, IBridgeLog log)
    {
        try
        {
            using var browser = Process.Start(new ProcessStartInfo(release.Notes.AbsoluteUri) { UseShellExecute = true });
            return true;
        }
        catch (Win32Exception ex)
        {
            log.Event("appUpdate.releaseNotesFailed", ex.Message);
            return false;
        }
    }
}
