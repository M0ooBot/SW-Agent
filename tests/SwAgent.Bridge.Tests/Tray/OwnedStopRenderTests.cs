using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SwAgent.Bridge.Tray;
using Xunit;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace SwAgent.Bridge.Tests.Tray;

public sealed class OwnedStopRenderTests
{
    private static readonly int[] Dpis = [96, 144];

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
                notice.UpdateClock(deadline, pausedRemaining: null);
                var panel = Assert.IsType<StackPanel>(notice.Content);
                var buttons = panel.Children.OfType<StackPanel>().Single().Children.OfType<Button>();
                var release = buttons.Single(button => (string)button.Content == "Release input");
                var stop = buttons.Single(button => (string)button.Content == "Stop now");
                var force = buttons.Single(button => (string)button.Content == "Force stop");
                Assert.Equal(Visibility.Visible, release.Visibility);
                Assert.Equal(Visibility.Visible, stop.Visibility);
                Assert.Equal(Visibility.Collapsed, force.Visibility);
                Render(notice, "owned-act-hold");

                stop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(1, stops);
                notice.UpdateStopping(stopping: true, canForceStop: true);
                Assert.Equal("Stopping…", panel.Children.OfType<TextBlock>().First().Text);
                Assert.Equal(Visibility.Collapsed, release.Visibility);
                Assert.Equal(Visibility.Collapsed, stop.Visibility);
                Assert.Equal(Visibility.Visible, force.Visibility);
                Assert.True(force.IsEnabled);
                Render(notice, "owned-act-stopping");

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
                Render(confirmation, "owned-act-force-confirmation");
            }
            finally
            {
                confirmation.Close();
            }
        });
    }

    [Fact]
    public void Capture_offscreen_winforms_job_menu_commands()
    {
        if (Environment.GetEnvironmentVariable("SWAGENT_OWNED_STOP_SCREENSHOTS") is not { Length: > 0 } folder)
            return;
        WriteApprovalRenderTests.RunSta(() =>
        {
            // Render the job-command group with the standard WinForms renderer and production item labels.
            using var menu = new Forms.ContextMenuStrip();
            menu.Items.Add(new Forms.ToolStripMenuItem("SW-Agent: Attached to SolidWorks") { Enabled = false });
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add(TrayJobMenu.StopLabel);
            menu.Items.Add(TrayJobMenu.ReleaseLabel);
            var force = menu.Items.Add(TrayJobMenu.ForceLabel);
            menu.CreateControl();
            menu.PerformLayout();
            menu.Size = menu.GetPreferredSize(Drawing.Size.Empty);
            Assert.False(menu.Visible);
            Assert.True(force.Available);
            Assert.True(force.Height > 0);
            Assert.True(menu.ClientRectangle.Contains(force.Bounds));

            Directory.CreateDirectory(folder);
            using var native = new Drawing.Bitmap(menu.Width, menu.Height, Drawing.Imaging.PixelFormat.Format24bppRgb);
            using (var background = Drawing.Graphics.FromImage(native))
                background.Clear(Drawing.SystemColors.Menu);
            menu.DrawToBitmap(native, menu.ClientRectangle);

            // DrawToBitmap uses the current WinForms DPI. Encode the off-screen group at 96 and 144
            // using that DPI as its baseline. The PNGs do not claim to be native per-monitor captures.
            foreach (var dpi in Dpis)
            {
                var width = ScaledPixels(native.Width * 96.0 / menu.DeviceDpi, dpi);
                var height = ScaledPixels(native.Height * 96.0 / menu.DeviceDpi, dpi);
                using var bitmap = new Drawing.Bitmap(width, height, Drawing.Imaging.PixelFormat.Format24bppRgb);
                bitmap.SetResolution(dpi, dpi);
                using (var graphics = Drawing.Graphics.FromImage(bitmap))
                {
                    graphics.InterpolationMode = Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    graphics.DrawImage(native, new Drawing.Rectangle(0, 0, width, height),
                        0, 0, native.Width, native.Height, Drawing.GraphicsUnit.Pixel);
                }
                bitmap.Save(Path.Combine(folder, $"owned-act-menu-offscreen-{dpi}.png"), Drawing.Imaging.ImageFormat.Png);
            }
            Assert.False(menu.Visible);
        });
    }

    private static int ScaledPixels(double dips, int dpi) => (int)Math.Ceiling(dips * dpi / 96);

    // Render the WPF client surface off-screen at the requested DPI, including the Window background.
    private static void Render(Window window, string state)
    {
        if (Environment.GetEnvironmentVariable("SWAGENT_OWNED_STOP_SCREENSHOTS") is not { Length: > 0 } folder)
            return;
        Directory.CreateDirectory(folder);
        var content = Assert.IsAssignableFrom<Panel>(window.Content);
        var width = (int)window.Width;
        content.Measure(new Size(width, double.PositiveInfinity));
        var height = (int)Math.Ceiling(content.DesiredSize.Height);
        var bounds = new Rect(0, 0, width, height);
        content.Arrange(bounds);
        content.UpdateLayout();
        foreach (var dpi in Dpis)
        {
            var bitmap = new RenderTargetBitmap(ScaledPixels(width, dpi), ScaledPixels(height, dpi),
                dpi, dpi, PixelFormats.Pbgra32);
            var background = new DrawingVisual();
            using (var drawing = background.RenderOpen())
                drawing.DrawRectangle(window.Background, null, new Rect(0, 0,
                    bitmap.PixelWidth * 96.0 / dpi, bitmap.PixelHeight * 96.0 / dpi));
            bitmap.Render(background);
            bitmap.Render(content);
            // WPF can round composited alpha down even over an opaque background.
            // Save the fully composited surface in a pixel format without transparency.
            var opaque = new FormatConvertedBitmap(bitmap, PixelFormats.Bgr32, null, 0);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(opaque));
            using var stream = new MemoryStream();
            png.Save(stream);
            stream.Position = 0;
            var frame = BitmapFrame.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            Assert.Equal(bitmap.PixelWidth, frame.PixelWidth);
            Assert.Equal(bitmap.PixelHeight, frame.PixelHeight);
            Assert.True(frame.Format == PixelFormats.Bgr24 || frame.Format == PixelFormats.Rgb24 ||
                frame.Format == PixelFormats.Bgr32, $"Expected an opaque PNG, got {frame.Format}.");
            File.WriteAllBytes(Path.Combine(folder, $"{state}-{dpi}.png"), stream.ToArray());
        }
    }
}
