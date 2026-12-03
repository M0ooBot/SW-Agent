using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Tray;
using SwAgent.Core.Extensions;
using Xunit;

namespace SwAgent.Bridge.Tests.Tray;

public sealed class ExtensionReviewRenderTests
{
    [Theory]
    [InlineData("release")]
    [InlineData("file")]
    [InlineData("update")]
    public void ReviewShowsOriginAndArmsOnlyAfterDelay(string origin)
    {
        WriteApprovalRenderTests.RunSta(() => Inspect(origin));
    }

    private static void Inspect(string origin)
    {
        const string source = "https://github.com/test-owner/echo/releases/tag/v1.1.0";
        var fromRelease = origin != "file";
        var isUpdate = origin == "update";
        var actual = Fixture("1.1.0", fromRelease ? source : null, "Test Publisher");
        var prior = isUpdate ? Fixture("1.0.0", source.Replace("1.1.0", "1.0.0", StringComparison.Ordinal), "Prior Publisher") : null;
        var window = new ExtensionReviewWindow(new PendingExtension("unused", actual,
            [new("echo_added", "Check alignment", "read-only", 2, true, default)],
            prior, isUpdate ? [new("echo_removed", "Read revision", "read-only", 2, true, default)] : []));
        try
        {
            var details = Assert.IsType<TextBox>(window.FindName("Details"));
            Assert.Contains(fromRelease ? "Release owner test-owner · Publisher Test Publisher" :
                "publisher unknown (installed from a file)", details.Text, StringComparison.Ordinal);
            Assert.Equal(fromRelease, details.Text.Contains(source, StringComparison.Ordinal));
            Assert.Contains("Unsigned package", details.Text, StringComparison.Ordinal);
            Assert.Contains(actual.Digest, details.Text, StringComparison.Ordinal);
            Assert.Contains("echo_added · Check alignment", details.Text, StringComparison.Ordinal);
            Assert.Contains("extension_call", details.Text, StringComparison.Ordinal);
            if (isUpdate)
            {
                Assert.Contains("New effect", details.Text, StringComparison.Ordinal);
                Assert.Contains("Publisher or release owner changed", details.Text, StringComparison.Ordinal);
                Assert.Contains("Added tool · echo_added", details.Text, StringComparison.Ordinal);
                Assert.Contains("Removed tool · echo_removed", details.Text, StringComparison.Ordinal);
            }
            var warning = Assert.IsType<CheckBox>(window.FindName("PublisherWarning"));
            var confirm = Assert.IsType<Button>(window.FindName("Confirm"));
            Assert.False(window.ShowActivated);
            Assert.True(window.Topmost);
            Assert.False(confirm.IsDefault);
            Assert.False(confirm.Focusable);
            Assert.True(WriteApprovalWindow.BlocksApprovalKey(Key.Enter));
            Assert.True(WriteApprovalWindow.BlocksApprovalKey(Key.Space));
            Assert.False(confirm.IsEnabled);
            confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(window.Approved);
            Assert.Equal(isUpdate ? Visibility.Visible : Visibility.Collapsed, warning.Visibility);
            if (isUpdate)
                warning.IsChecked = true;

            var elapsed = Stopwatch.StartNew();
            window.BeginArming();
            var frame = new DispatcherFrame();
            var observer = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromMilliseconds(25) };
            observer.Tick += (_, _) => frame.Continue = !confirm.IsEnabled && elapsed.Elapsed < TimeSpan.FromSeconds(6);
            observer.Start();
            Dispatcher.PushFrame(frame);
            observer.Stop();
            Assert.True(confirm.IsEnabled);
            Assert.True(elapsed.Elapsed >= WriteApprovalWindow.ArmDelay - TimeSpan.FromMilliseconds(25));
            if (isUpdate)
            {
                warning.IsChecked = false;
                Assert.False(confirm.IsEnabled);
                warning.IsChecked = true;
                Assert.True(confirm.IsEnabled);
            }

            Render(window, origin);
            confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(window.Approved);
        }
        finally
        {
            if (!window.Approved)
                window.Close();
        }
    }

    private static InstalledExtension Fixture(string version, string? source, string publisher) =>
        new("echo", version, source, new string('a', 64), new(1, "echo", "Echo", version,
            new(publisher, "test-owner"), "Run extension fixtures.", new(1, "*", "*"), ["32.5.0", "34.1.1"], "echo_",
            new("worker/Echo.dll", [new("echo", "Echo.Run", ["read-only", "edits-open-document"], ["part", "assembly"])]),
            new(["frontend/echo.exe", "--stdio"], "echo", 5), "tools.json", null), [], true,
            DateTimeOffset.UtcNow, version == "1.0.0" ? ["read-only"] : ["read-only", "edits-open-document"]);

    private static void Render(Window window, string origin)
    {
        if (Environment.GetEnvironmentVariable("SWAGENT_EXTENSION_REVIEW_SCREENSHOTS") is not { Length: > 0 } folder)
            return;
        Directory.CreateDirectory(folder);
        const int width = 790;
        const int height = 640;
        var content = Assert.IsAssignableFrom<FrameworkElement>(window.Content);
        content.Measure(new Size(width, height));
        content.Arrange(new Rect(0, 0, width, height));
        content.UpdateLayout();
        int[] dpis = [96, 144];
        foreach (var dpi in dpis)
        {
            var bitmap = new RenderTargetBitmap(width * dpi / 96, height * dpi / 96, dpi, dpi, PixelFormats.Pbgra32);
            bitmap.Render(content);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(Path.Combine(folder, $"extension-review-{origin}-{dpi}.png"));
            png.Save(stream);
        }
    }
}
