using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SwAgent.Bridge.Tray;
using SwAgent.Core.Safety;
using Xunit;
using Drawing = System.Drawing;

namespace SwAgent.Bridge.Tests.Tray;

/// <summary>
/// The safety mode in the tray (SPEC/11 §5.1 items 3, 5 and 6): the badge and tooltip, the submenu's items, Auto's
/// first-time window and the setup window's Safety mode group. With SWAGENT_SAFETY_MODE_RENDERS set to a folder, the
/// windows are rendered there at 96 and 144 DPI and the badges at every tray size.
/// </summary>
public sealed class SafetyModeTrayTests
{
    private static readonly int[] Dpis = [96, 144];
    private static readonly int[] TraySizes = [16, 20, 24, 32];
    private static readonly string[] RenderedPlatforms = ["Windows", "WSL · Ubuntu"];

    private static string? RenderFolder => Environment.GetEnvironmentVariable("SWAGENT_SAFETY_MODE_RENDERS") is { Length: > 0 } folder
        ? Directory.CreateDirectory(folder).FullName : null;

    [Fact]
    public void The_tooltip_names_the_mode_within_the_notification_areas_limit()
    {
        Assert.Equal("SW-Agent · Guarded mode: Ready; no SolidWorks running",
            TrayIcon.TooltipText("SW-Agent", SafetyMode.Guarded, "Ready; no SolidWorks running"));
        Assert.Equal("SW-Agent (s11b) · Auto mode: Attached", TrayIcon.TooltipText("SW-Agent (s11b)", SafetyMode.Auto, "Attached"));
        var longLine = TrayIcon.TooltipText("SW-Agent", SafetyMode.Ask, new string('x', 300));
        Assert.Equal(127, longLine.Length);
        Assert.StartsWith("SW-Agent · Ask mode: ", longLine, StringComparison.Ordinal);
        Assert.EndsWith("…", longLine, StringComparison.Ordinal);
    }

    [Fact]
    public void Each_menu_item_names_its_mode_with_a_one_line_description()
    {
        Assert.Equal("Guarded · Every safety rule applies, as before.", TrayIcon.SafetyModeItemText(SafetyMode.Guarded));
        // Stage S5: Ask asks in the override review; Auto says exactly what it skips.
        Assert.Equal("Ask · Asks you in the tray before a check is skipped.", TrayIcon.SafetyModeItemText(SafetyMode.Ask));
        Assert.Equal("Auto · Skips confirmations and uncertainty-only checks, allows unrestricted snippets; records each one.", TrayIcon.SafetyModeItemText(SafetyMode.Auto));
        Assert.Equal("Agent changes run without tray confirmations, agents can run unrestricted snippets, and agents can skip checks that only guard against uncertainty, such as STEP export scope, editing a part an open assembly uses, or a read SW-Agent cannot verify. Each one is recorded.",
            SwAgent.Bridge.Safety.SafetyModePolicy.NoticeBody(SafetyMode.Auto));
        Assert.Equal("SW-Agent asks you here before an agent skips a safety check or runs an unrestricted snippet, and records each answer.",
            SwAgent.Bridge.Safety.SafetyModePolicy.NoticeBody(SafetyMode.Ask));
    }

    [Theory]
    [InlineData(16)]
    [InlineData(20)]
    [InlineData(24)]
    [InlineData(32)]
    public void Ask_and_Auto_badge_the_corner_in_different_shapes_and_keep_the_node(int size)
    {
        using var plain = TrayIconImage.Load(new Drawing.Size(size, size), SafetyMode.Guarded);
        using var ask = TrayIconImage.Load(new Drawing.Size(size, size), SafetyMode.Ask);
        using var auto = TrayIconImage.Load(new Drawing.Size(size, size), SafetyMode.Auto);
        using var plainImage = plain.ToBitmap();
        using var askImage = ask.ToBitmap();
        using var autoImage = auto.ToBitmap();
        Assert.Equal(size, askImage.Width);
        Assert.Equal(size, autoImage.Width);
        foreach (var image in new[] { plainImage, askImage, autoImage })
        {
            // The amber node and the rounded top-left corner are untouched.
            TrayIconImageTests.AssertNode(image.GetPixel((size / 2) - 1, (size / 2) - 1));
            Assert.Equal(0, image.GetPixel(0, 0).A);
        }

        // Ask: a blue disc (7 px at 16 px) whose box corner stays clear; Auto: a yellow triangle whose top-right corner stays clear.
        var disc = (int)Math.Round(size * 7 / 16.0, MidpointRounding.AwayFromZero);
        if (size == 16)
            Assert.Equal(7, disc);
        AssertColour(TrayIconImage.AskBadge, askImage.GetPixel(size - (disc / 2) - 1, size - (disc / 2) - 1));
        Assert.Equal(plainImage.GetPixel(size - 1, size - disc), askImage.GetPixel(size - 1, size - disc));
        var box = (size / 2) | 1;
        AssertColour(TrayIconImage.AutoBadge, autoImage.GetPixel(size - (box / 2) + 1, size - 3));
        Assert.Equal(plainImage.GetPixel(size - 1, size - box), autoImage.GetPixel(size - 1, size - box));
        AssertColour(TrayIconImage.Ink, autoImage.GetPixel(size - box + ((box - (size >= 32 ? 3 : 1)) / 2), size - (size >= 32 ? 2 : 1) - (size >= 32 ? 3 : 1) - 1));
        Assert.NotEqual(askImage.GetPixel(size - 2, size - 2), autoImage.GetPixel(size - 2, size - 2));

        if (RenderFolder is { } folder)
        {
            foreach (var (mode, image) in new[] { ("guarded", plainImage), ("ask", askImage), ("auto", autoImage) })
                SaveMagnified(image, Path.Combine(folder, $"badge-{mode}-{size}px.png"));
        }
    }

    [Fact]
    public void Auto_window_lists_what_auto_skips_and_the_floor_and_arms_before_it_can_confirm()
    {
        WriteApprovalRenderTests.RunSta(() =>
        {
            var window = new AutoModeWindow();
            try
            {
                var confirm = (Button)window.FindName("ConfirmButton");
                var cancel = (Button)window.FindName("CancelButton");
                Assert.False(confirm.IsEnabled);
                Assert.False(confirm.IsDefault);
                Assert.False(confirm.Focusable);
                Assert.True(cancel.IsCancel);
                Assert.Equal("Turn on Auto", confirm.Content);
                Assert.Equal(AutoModeWindow.SkipsText, ((ItemsControl)window.FindName("Skips")).ItemsSource);
                Assert.Equal(AutoModeWindow.FloorText, ((ItemsControl)window.FindName("Floor")).ItemsSource);
                // Stages S2 and S3: the window lists confirmations, unrestricted snippets and observed reads, then what later updates add.
                Assert.Equal(SwAgent.Bridge.Safety.SafetyModePolicy.AutoSkips, AutoModeWindow.SkipsText);
                Assert.Equal("What Auto skips", ((TextBlock)window.FindName("SkipsHeading")).Text);
                // Stage S4a adds the STEP export scope and the disk observation and reparse paths.
                Assert.Contains(AutoModeWindow.SkipsText, text => text.Contains("STEP exports", StringComparison.Ordinal));
                Assert.Contains(AutoModeWindow.SkipsText, text => text.Contains("file ID", StringComparison.Ordinal));
                Assert.DoesNotContain("skips no checks yet", ((TextBlock)window.FindName("Introduction")).Text, StringComparison.Ordinal);
                Assert.Contains(AutoModeWindow.SkipsText, text => text.Contains("confirmations", StringComparison.Ordinal));
                Assert.Contains(AutoModeWindow.SkipsText, text => text.Contains("unrestricted snippets", StringComparison.Ordinal));
                Assert.Contains(AutoModeWindow.SkipsText, text => text.Contains("observed reads", StringComparison.Ordinal));
                Assert.Equal(AutoModeWindow.LaterText, ((ItemsControl)window.FindName("Later")).ItemsSource);
                Assert.Equal(Visibility.Visible, ((TextBlock)window.FindName("LaterHeading")).Visibility);
                Assert.DoesNotContain(AutoModeWindow.LaterText, text => text.Contains("confirmations", StringComparison.Ordinal) ||
                    text.Contains("observed", StringComparison.Ordinal) || text.Contains("unrestricted", StringComparison.Ordinal));
                Assert.DoesNotContain(AutoModeWindow.FloorText, text => text.Contains("never saved or closed", StringComparison.Ordinal));
                Assert.DoesNotContain(AutoModeWindow.SkipsText, text => text.Contains("route was not tested", StringComparison.Ordinal));
                Assert.Contains(AutoModeWindow.FloorText, text => text.Contains("unsaved changes always asks", StringComparison.Ordinal));
                Assert.False(window.TryConfirm());
                Assert.False(window.Confirmed);
                Assert.True(WriteApprovalWindow.BlocksApprovalKey(Key.Enter));
                if (RenderFolder is { } folder)
                    Render(window, Path.Combine(folder, "auto-window"));

                window.BeginArming();
                var armed = DateTime.UtcNow + WriteApprovalWindow.ArmDelay + TimeSpan.FromSeconds(5);
                while (!confirm.IsEnabled && DateTime.UtcNow < armed)
                    Pump(TimeSpan.FromMilliseconds(50));
                Assert.True(confirm.IsEnabled);
                Assert.True(window.TryConfirm());
                Assert.True(window.Confirmed);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void Setup_window_shows_the_mode_selected_and_a_refused_choice_leaves_it()
    {
        WriteApprovalRenderTests.RunSta(() =>
        {
            List<SafetyMode> asked = [];
            var allow = false;
            var window = new AgentSetupWindow(null, firstRun: true, remove: false, SafetyMode.Guarded, mode =>
            {
                asked.Add(mode);
                return allow;
            });
            try
            {
                var group = (GroupBox)window.FindName("SafetyGroup");
                var radios = ((StackPanel)window.FindName("SafetyModes")).Children.OfType<RadioButton>().ToList();
                Assert.Equal(Visibility.Visible, group.Visibility);
                Assert.Equal([SafetyMode.Guarded, SafetyMode.Ask, SafetyMode.Auto], radios.Select(radio => (SafetyMode)radio.Tag));
                Assert.Equal([true, false, false], radios.Select(radio => radio.IsChecked == true));
                if (RenderFolder is { } folder)
                {
                    Render(window, Path.Combine(folder, "setup-window"));
                    // As discovery fills it on a machine with clients: the targets take their room, the results box the rest.
                    var platforms = (StackPanel)window.FindName("Platforms");
                    foreach (var platform in RenderedPlatforms)
                    {
                        var clients = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 5, 4, 5) };
                        clients.Children.Add(new CheckBox { Content = "Claude Code", Margin = new Thickness(4, 0, 18, 0), IsChecked = true });
                        clients.Children.Add(new CheckBox { Content = "Codex", Margin = new Thickness(4, 0, 18, 0) });
                        platforms.Children.Add(new GroupBox { Header = platform, Content = clients, Margin = new Thickness(0, 0, 0, 8) });
                    }
                    Render(window, Path.Combine(folder, "setup-window-targets"));
                    platforms.Children.Clear();
                }

                radios[2].IsChecked = true; // the user picks Auto, then cancels its window
                Assert.Equal([SafetyMode.Auto], asked);
                Assert.Equal([true, false, false], radios.Select(radio => radio.IsChecked == true));

                allow = true;
                radios[1].IsChecked = true;
                Assert.Equal([SafetyMode.Auto, SafetyMode.Ask], asked);
                Assert.Equal([false, true, false], radios.Select(radio => radio.IsChecked == true));

                window.ShowSafetyMode(SafetyMode.Guarded); // the tray changed it: no choice is reported back
                Assert.Equal([true, false, false], radios.Select(radio => radio.IsChecked == true));
                Assert.Equal(2, asked.Count);

                window.SetRemovalMode(true);
                Assert.Equal(Visibility.Collapsed, group.Visibility);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static void AssertColour(Drawing.Color expected, Drawing.Color pixel) =>
        Assert.True(pixel.A == 255 && Math.Abs(pixel.R - expected.R) <= 12 && Math.Abs(pixel.G - expected.G) <= 12 && Math.Abs(pixel.B - expected.B) <= 12,
            $"expected {expected}, got {pixel}");

    private static void Pump(TimeSpan time)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(time, DispatcherPriority.Background, (_, _) => frame.Continue = false, Dispatcher.CurrentDispatcher);
        Dispatcher.PushFrame(frame);
        timer.Stop();
    }

    // Each icon pixel as an 8 × 8 block, so the badge can be checked by eye.
    private static void SaveMagnified(Drawing.Bitmap image, string path)
    {
        const int Scale = 8;
        using var large = new Drawing.Bitmap(image.Width * Scale, image.Height * Scale);
        using (var graphics = Drawing.Graphics.FromImage(large))
        {
            graphics.Clear(Drawing.Color.FromArgb(0x20, 0x20, 0x20));
            graphics.InterpolationMode = Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
            graphics.PixelOffsetMode = Drawing.Drawing2D.PixelOffsetMode.Half;
            graphics.DrawImage(image, 0, 0, large.Width, large.Height);
        }
        large.Save(path, Drawing.Imaging.ImageFormat.Png);
    }

    // The window's client area rendered off-screen at each DPI over its background, as a PNG per DPI.
    private static void Render(Window window, string pathWithoutDpi)
    {
        var content = Assert.IsAssignableFrom<FrameworkElement>(window.Content);
        var width = window.Width;
        content.Measure(new Size(width, double.IsNaN(window.Height) ? double.PositiveInfinity : window.Height));
        var height = double.IsNaN(window.Height) ? Math.Ceiling(content.DesiredSize.Height) : window.Height;
        content.Arrange(new Rect(0, 0, width, height));
        content.UpdateLayout();
        var background = window.Background ?? SystemColors.WindowBrush;
        foreach (var dpi in Dpis)
        {
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width * dpi / 96), (int)Math.Ceiling(height * dpi / 96), dpi, dpi, PixelFormats.Pbgra32);
            var fill = new DrawingVisual();
            using (var drawing = fill.RenderOpen())
                drawing.DrawRectangle(background, null, new Rect(0, 0, width, height));
            bitmap.Render(fill);
            bitmap.Render(content);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(bitmap, PixelFormats.Bgr32, null, 0)));
            using var stream = File.Create($"{pathWithoutDpi}-{dpi}.png");
            png.Save(stream);
        }
    }
}