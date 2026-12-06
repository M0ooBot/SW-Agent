using System.Windows;
using System.Windows.Controls;
using SwAgent.Bridge.Tray;
using Xunit;

namespace SwAgent.Bridge.Tests.Tray;

public sealed class OwnedStopRenderTests
{
    [Fact]
    public void Pending_stop_replaces_hold_controls_and_can_offer_force_stop()
    {
        WriteApprovalRenderTests.RunSta(() =>
        {
            var releases = 0;
            var stops = 0;
            var forceRequests = 0;
            var deadline = DateTimeOffset.UtcNow.AddSeconds(45);
            var notice = new ReleaseInputNotification("SW-Agent", deadline, () =>
            {
                releases++;
                return Task.FromResult(true);
            }, () =>
            {
                stops++;
                return Task.FromResult<string?>(null);
            }, () =>
            {
                forceRequests++;
                return Task.FromResult<string?>(null);
            });
            try
            {
                notice.UpdateClock(deadline, pausedRemaining: null, stage: "SavingSet");
                var panel = Assert.IsType<StackPanel>(notice.Content);
                var buttons = panel.Children.OfType<StackPanel>().Single().Children.OfType<Button>();
                var release = buttons.Single(button => (string)button.Content == "Release input");
                var stop = buttons.Single(button => (string)button.Content == "Stop now");
                var force = buttons.Single(button => (string)button.Content == "Force stop");
                Assert.Equal(Visibility.Visible, release.Visibility);
                Assert.Equal(Visibility.Visible, stop.Visibility);
                Assert.Equal(Visibility.Collapsed, force.Visibility);
                var countdown = panel.Children.OfType<TextBlock>().ElementAt(1);
                Assert.Contains("saving set", countdown.Text, StringComparison.Ordinal);
                Assert.Contains("SW-Agent stops its worker at zero.", countdown.Text, StringComparison.Ordinal);

                stop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(1, stops);
                notice.UpdateStopping(stopping: true, canForceStop: true);
                var instructions = panel.Children.OfType<TextBlock>().First();
                Assert.Contains("Waiting for the operation to cancel.", instructions.Text, StringComparison.Ordinal);
                Assert.Contains("SW-Agent will stop its worker automatically if the operation is still running after the stop wait.", instructions.Text, StringComparison.Ordinal);
                notice.UpdateStopping(stopping: true, canForceStop: true, waitingForDialog: true);
                Assert.Contains("Waiting for the SolidWorks dialog to close.", instructions.Text, StringComparison.Ordinal);
                Assert.Equal(Visibility.Collapsed, release.Visibility);
                Assert.Equal(Visibility.Collapsed, stop.Visibility);
                Assert.Equal(Visibility.Visible, force.Visibility);
                Assert.True(force.IsEnabled);

                notice.Close();
                release.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                stop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(0, releases);
                Assert.Equal(1, stops);
                force.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(1, forceRequests);
                notice.UpdateStopping(stopping: true, canForceStop: false);
                force.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(1, forceRequests);
            }
            finally
            {
                notice.Dismiss();
            }
        });
    }

    [Fact]
    public void Force_confirmation_names_the_parts_and_defaults_to_cancel()
    {
        WriteApprovalRenderTests.RunSta(() =>
        {
            var confirmation = new ForceStopConfirmation("SW-Agent");
            try
            {
                var panel = Assert.IsType<StackPanel>(confirmation.Content);
                var text = panel.Children.OfType<TextBlock>().Single().Text;
                Assert.Equal(ForceStopConfirmation.WarningText, text);
                Assert.Contains("ends the worker", text, StringComparison.Ordinal);
                Assert.Contains("loses its ownership records", text, StringComparison.Ordinal);
                Assert.Contains("check SolidWorks", text, StringComparison.Ordinal);
                Assert.Contains("close any unsaved parts and assemblies SW-Agent left open", text, StringComparison.Ordinal);
                var buttons = panel.Children.OfType<StackPanel>().Single().Children.OfType<Button>();
                var force = buttons.Single(button => (string)button.Content == "Force stop");
                var cancel = buttons.Single(button => (string)button.Content == "Cancel");
                Assert.True(cancel.IsDefault && cancel.IsCancel);
                Assert.True(force.Focusable);
                Assert.False(force.IsDefault);
                Assert.False(force.IsCancel);
            }
            finally
            {
                confirmation.Close();
            }
        });
    }
}
