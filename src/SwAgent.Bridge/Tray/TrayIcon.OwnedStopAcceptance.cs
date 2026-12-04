#if DEBUG
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using SwAgent.Bridge.Mcp;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using Button = System.Windows.Controls.Button;
using Panel = System.Windows.Controls.Panel;
using TextBlock = System.Windows.Controls.TextBlock;

namespace SwAgent.Bridge.Tray;

internal sealed partial class TrayIcon
{
    // The Debug client exercises the actual WPF and WinForms controls even when its process
    // cannot see the private input desktop. Register before the host starts listening.
    private void RegisterOwnedStopAcceptance()
    {
        if (_host.TestCommands is not { } commands ||
            _instance is not { } name || !name.StartsWith("e3ownedstop", StringComparison.Ordinal) ||
            !Endpoints.TryParseInstance(Environment.GetEnvironmentVariable("SW_AGENT_TEST_OWNED_STOP"), out var pin))
            return;

        commands.Add("owned-stop-control", async (args, cancel) =>
        {
            if (args is not [var action, var change, var jobText] || !JobId.TryParse(jobText, out var job) ||
                change.Length != 28 || !change.StartsWith("c_", StringComparison.Ordinal) ||
                !change[2..].All(char.IsAsciiLetterOrDigit))
                return TestCommandOutcome.Fail("An action, exact change and exact job are required.");
            return await _dispatcher.InvokeAsync(() => RunControl(action, change, job), DispatcherPriority.Normal, cancel)
                .Task.ConfigureAwait(false);
        });

        TestCommandOutcome RunControl(string action, string change, JobId job)
        {
            if (!IsCurrent(change, job) ||
                !File.Exists(Path.Combine(_host.DataRootPath, "owned-stop-acceptance", change + ".entered")))
                return TestCommandOutcome.Fail("The exact isolated job is no longer at its armed control.");
            if (action == "ReleaseStatus")
                return _releaseNotification is null ? TestCommandOutcome.Ok() : TestCommandOutcome.Fail("The notification is still visible.");
            if (action == "ForceTray")
            {
                if (_icon.ContextMenuStrip is not { } menu)
                    return TestCommandOutcome.Fail("The actual tray menu is unavailable.");
                menu.Show(System.Drawing.Point.Empty);
                if (!_forceStop.Available || !_forceStop.Enabled || _jobMenu.ActionTarget?.JobId != job)
                {
                    menu.Close();
                    return TestCommandOutcome.Fail("Force stop is not available for the exact displayed tray job.");
                }
                _ = _dispatcher.InvokeAsync(() =>
                {
                    if (IsCurrent(change, job))
                        _forceStop.PerformClick();
                    menu.Close();
                });
                return Report(action, change, job, "actual tray Force stop menu item");
            }
            var window = action == "ConfirmForce" ? (Window?)_forceConfirmation : _releaseNotification;
            var caption = action switch
            {
                "Release" => "Release input",
                "Stop" => "Stop now",
                "ConfirmForce" or "ForceNotification" => "Force stop",
                _ => "",
            };
            if (window is not { IsVisible: true, Content: Panel panel } ||
                FindButton(panel, caption) is not { IsEnabled: true, IsVisible: true } button)
                return TestCommandOutcome.Fail("The actual requested control is unavailable.");
            var text = string.Join(" ", panel.Children.OfType<TextBlock>().Where(item => item.IsVisible)
                .Select(item => item.Text));
            if (action == "ConfirmForce" && (!string.Equals(text, ForceStopConfirmation.WarningText, StringComparison.Ordinal) ||
                FindButton(panel, "Cancel") is not { IsEnabled: true, IsVisible: true, IsDefault: true, IsCancel: true } ||
                button.IsDefault || button.IsCancel))
                return TestCommandOutcome.Fail("The actual confirmation did not show the force-stop warning with Cancel as its default.");
            if (action == "ForceNotification" && !text.Contains("Stopping", StringComparison.Ordinal))
                return TestCommandOutcome.Fail("The notification is not displaying its stopping state.");
            var report = Report(action, change, job, action == "ConfirmForce"
                ? "actual WPF force-stop confirmation" : "actual WPF hold notification", text);
            void Click() => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
            if (action == "ForceNotification")
                _ = _dispatcher.InvokeAsync(Click);
            else
                Click();
            return report;
        }
        bool IsCurrent(string change, JobId job)
        {
            var snapshot = _host.Supervisor.Snapshot();
            return snapshot.RunningJob == job && snapshot.Attached == new InstanceRef(pin.Pid, pin.Start) &&
                _host.Changes.SlotStatus?.ChangeId == change;
        }
    }

    private static Button? FindButton(Panel panel, string caption)
    {
        foreach (UIElement child in panel.Children)
        {
            if (child is Button button && Equals(button.Content, caption))
                return button;
            if (child is Panel nested && FindButton(nested, caption) is { } match)
                return match;
        }
        return null;
    }

    private static TestCommandOutcome Report(string action, string changeId, JobId job, string source, string? cost = null) =>
        TestCommandOutcome.Answer(JsonSerializer.Serialize(new
        {
            action, changeId, jobId = job.ToString(), source, cost,
            invokedAt = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture),
        }));
}
#endif
