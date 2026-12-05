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
    private (JobId JobId, string Generation)? _forceConfirmationJob;

    // The Debug client exercises the actual WPF and WinForms controls even when its process
    // cannot see the private input desktop. Register before the host starts listening.
    private void RegisterOwnedStopAcceptance()
    {
        RegisterSaveSetStopAcceptance();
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
            return await _dispatcher.InvokeAsync(() => RunControlAsync(action, change, job, cancel), DispatcherPriority.Normal, cancel)
                .Task.Unwrap().ConfigureAwait(false);
        });

        async Task<TestCommandOutcome> RunControlAsync(string action, string change, JobId job, CancellationToken cancel)
        {
            var folder = Path.Combine(_host.DataRootPath, "owned-stop-acceptance");
            if (!IsCurrent(change, job) ||
                !(File.Exists(Path.Combine(folder, change + ".entered")) || File.Exists(Path.Combine(folder, job.Value + ".entered"))))
                return TestCommandOutcome.Fail("The exact isolated job is no longer at its armed control.");
            if (action == "ReleaseStatus")
                return _releaseNotification is null ? TestCommandOutcome.Ok() : TestCommandOutcome.Fail("The notification is still visible.");
            if (action is "StopTray" or "ForceTray")
            {
                var stop = action == "StopTray";
                var item = stop ? _stopNow : _forceStop;
                var label = stop ? "Stop now" : "Force stop";
                if (_icon.ContextMenuStrip is not { } menu)
                    return TestCommandOutcome.Fail("The actual tray menu is unavailable.");
                menu.Show(System.Drawing.Point.Empty);
                if (!item.Available || !item.Enabled || _jobMenu.ActionTarget?.JobId != job)
                {
                    menu.Close();
                    return TestCommandOutcome.Fail($"{label} is not available for the exact displayed tray job.");
                }
                var completion = new TaskCompletionSource<TestCommandOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
                _ = _dispatcher.InvokeAsync(() =>
                {
                    try
                    {
                        if (cancel.IsCancellationRequested || !IsCurrent(change, job) ||
                            !item.Available || !item.Enabled || _jobMenu.ActionTarget?.JobId != job)
                        {
                            completion.SetResult(TestCommandOutcome.Fail($"The exact tray job changed before invoking {label}."));
                            return;
                        }
                        completion.SetResult(Report(action, change, job, $"actual tray {label} menu item"));
                        item.PerformClick();
                    }
                    finally { menu.Close(); }
                });
                return await completion.Task.WaitAsync(cancel).ConfigureAwait(true);
            }
            bool IsCurrentControl() => IsCurrent(change, job) && (action != "ConfirmForce" ||
                _forceConfirmationJob == (job, _host.Supervisor.Snapshot().WorkerGeneration));
            return await InvokeStopControlAsync(action, change, job, IsCurrentControl, cancel).ConfigureAwait(true);
        }
        bool IsCurrent(string change, JobId job)
        {
            var snapshot = _host.Supervisor.Snapshot();
            return snapshot.RunningJob == job && snapshot.Attached == new InstanceRef(pin.Pid, pin.Start) &&
                _host.Changes.SlotStatus?.ChangeId == change;
        }
    }

    private async Task<TestCommandOutcome> InvokeStopControlAsync(string action, string change, JobId job, Func<bool> isCurrent,
        CancellationToken cancel, SaveSetWorker? worker = null)
    {
        if (action == "ConfirmForce" && worker is not null && _forceConfirmationJob != _notificationJob)
            return TestCommandOutcome.Fail("The actual force-stop confirmation belongs to a different job.");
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
        var source = action == "ConfirmForce" ? "actual WPF force-stop confirmation" : "actual WPF hold notification";
        var stale = TestCommandOutcome.Fail("The exact job, worker or displayed control changed before invocation.");
        bool CanClick() => !cancel.IsCancellationRequested && isCurrent() &&
            ReferenceEquals(window, action == "ConfirmForce" ? (Window?)_forceConfirmation : _releaseNotification) &&
            window.IsVisible && button.IsEnabled && button.IsVisible;
        void Click() => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
        if (action != "ForceNotification")
        {
            if (!CanClick())
                return stale;
            var invoked = Report(action, change, job, source, text, worker);
            Click();
            return invoked;
        }
        // The Click enters ShowDialog. Send the invocation only from the dispatcher after the
        // final check, so the caller can separately observe and confirm the actual modal.
        var completion = new TaskCompletionSource<TestCommandOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = _dispatcher.InvokeAsync(() =>
        {
            if (!CanClick())
            {
                completion.SetResult(stale);
                return;
            }
            completion.SetResult(Report(action, change, job, source, text, worker));
            Click();
        });
        return await completion.Task.WaitAsync(cancel).ConfigureAwait(true);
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

    private static TestCommandOutcome Report(string action, string changeId, JobId job, string source, string? cost = null,
        SaveSetWorker? worker = null)
    {
        var report = JsonSerializer.SerializeToNode(new
        {
            action, changeId, jobId = job.ToString(), source, cost,
            invokedAt = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture),
        })!.AsObject();
        if (worker is not null)
        {
            report["worker"] = JsonSerializer.SerializeToNode(worker, JsonSerializerOptions.Web);
            report["bridgePid"] = Environment.ProcessId;
        }
        return TestCommandOutcome.Answer(report.ToJsonString());
    }
}
#endif
