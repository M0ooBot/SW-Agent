using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tray;
using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Bridge.Tests.Tray;

public sealed class WriteApprovalRenderTests
{
    private static readonly int[] RenderDpis = [96, 144];

    [Fact]
    public void Detached_view_holds_approval_and_renders_at_both_dpis_when_requested()
    {
        var folder = Environment.GetEnvironmentVariable("SWAGENT_WRITE_APPROVAL_SCREENSHOTS");
        RunSta(() =>
        {
            if (!string.IsNullOrWhiteSpace(folder))
                Directory.CreateDirectory(folder);
            foreach (var dpi in RenderDpis)
                InspectDetachedView(folder, dpi);
        });
    }

    [Theory]
    [InlineData(false, "Restore 2 closed parts?")]
    [InlineData(true, "Restore 2 loaded parts?")]
    public void Headline_identifies_the_reviewed_batch_state(bool loaded, string expected)
    {
        RunSta(() =>
        {
            var approval = new WriteApproval("c_01JD0000000000000000000000", "Codex", "Windows",
                "restore from backup", "Restore the approved pair.", "Restore", @"C:\Work\first.sldprt", null,
                [], @"C:\Work", @"C:\Backups", new string('a', 64), PartCount: 2) { LoadedParts = loaded };
            var window = new WriteApprovalWindow(approval);
            try
            {
                Assert.Equal(expected, Assert.IsType<TextBlock>(window.FindName("Heading")).Text);
                Assert.Equal("Restore parts", Assert.IsType<Button>(window.FindName("ConfirmButton")).Content);
            }
            finally { window.Close(); }
        });
    }

    [Theory]
    [InlineData("Recover first open part")]
    [InlineData("Restore first open part")]
    public void First_member_confirmation_keeps_its_open_part_heading_and_button(string action)
    {
        RunSta(() =>
        {
            var approval = new WriteApproval("c_01JD0000000000000000000000", "Codex", "Windows",
                "backup restore", "Restore the first open part and retain the second.", action, @"C:\Work\first.sldprt", null,
                [], @"C:\Work", @"C:\Backups", new string('a', 64), PartCount: 2);
            var window = new WriteApprovalWindow(approval);
            try
            {
                Assert.Equal($"{action}?", Assert.IsType<TextBlock>(window.FindName("Heading")).Text);
                Assert.Equal(action, Assert.IsType<Button>(window.FindName("ConfirmButton")).Content);
            }
            finally { window.Close(); }
        });
    }

    [Theory]
    [InlineData("Close", "assembly")]
    [InlineData("Recover", "assembly")]
    [InlineData("Close", "drawing")]
    [InlineData("Recover", "drawing")]
    [InlineData("Close", "part")]
    [InlineData("Recover", "part")]
    public void Untitled_confirmation_button_names_the_exact_document_kind(string action, string kind)
    {
        RunSta(() =>
        {
            const string title = "Owned untitled fixture";
            var approval = new WriteApproval("c_01JD0000000000000000000000", "Codex", "Windows",
                "restore from backup", "Restore the approved untitled document.", action, title, null,
                [], @"C:\Work", @"C:\Backups", new string('a', 64), PartCount: 1) { UntitledDocumentKind = kind };
            var window = new WriteApprovalWindow(approval);
            try
            {
                Assert.Equal($"{action} {title}?", Assert.IsType<TextBlock>(window.FindName("Heading")).Text);
                Assert.Equal($"{action} {kind}", Assert.IsType<Button>(window.FindName("ConfirmButton")).Content);
            }
            finally { window.Close(); }
        });
    }

    private static void InspectDetachedView(string? folder, int dpi)
    {
        const int width = 880;
        const int height = 505;
        var hash = new string('a', 64);
        var otherHash = new string('b', 64);
        const string source = @"C:\Work\Fixtures\Milling fixture.SLDPRT";
        const string destination = @"C:\Work\Exports\Milling fixture.step";
        var approval = new WriteApproval("c_01JD0000000000000000000000", "Codex", "Windows", "writes-new-files",
            "Create the STEP handoff for the milling fixture review.", "Replace", destination, ClosedStepPlan.SupportedCode,
            [new("Closed source", source, hash), new("Independent source role", source, hash),
             new("Other source evidence", source, otherHash), new("Replace STEP", destination, hash)],
            @"C:\Work\Exports", @"C:\Users\Designer\AppData\Local\SwAgent\backups\c_01JD0000000000000000000000", hash);
        var window = new WriteApprovalWindow(approval);
        try
        {
            var confirm = Assert.IsType<Button>(window.FindName("ConfirmButton"));
            var heading = Assert.IsType<TextBlock>(window.FindName("Heading"));
            var scope = Assert.IsType<TextBox>(window.FindName("Scope")).Text.Split('\n', StringSplitOptions.TrimEntries);
            Assert.Equal("Replace Milling fixture.step?", heading.Text);
            Assert.Contains($"Closed source · {source}", scope);
            Assert.Contains($"Independent source role · {source}", scope);
            Assert.Contains($"Other source evidence · {source}", scope);
            Assert.Single(scope, row => row == $"{source} SHA-256 · {hash}");
            Assert.Contains($"{source} SHA-256 · {otherHash}", scope);
            Assert.Contains($"{destination} SHA-256 · {hash}", scope);
            Assert.False(window.ShowActivated);
            Assert.True(window.Topmost);
            Assert.True(window.ShowInTaskbar);
            Assert.Null(window.Owner);
            Assert.False(confirm.IsDefault);
            Assert.False(confirm.Focusable);
            Assert.True(WriteApprovalWindow.BlocksApprovalKey(Key.Enter));
            Assert.True(WriteApprovalWindow.BlocksApprovalKey(Key.Space));
            Assert.False(WriteApprovalWindow.BlocksApprovalKey(Key.Tab));
            Assert.False(confirm.IsEnabled);
            Assert.False(window.TryApprove());
            confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(window.Approved);

            // Drive the WPF timer on its dispatcher with no Window.Show and no desktop activation.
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

            if (!string.IsNullOrWhiteSpace(folder))
            {
                var content = Assert.IsAssignableFrom<FrameworkElement>(window.Content);
                content.Measure(new Size(width, height));
                content.Arrange(new Rect(0, 0, width, height));
                content.UpdateLayout();
                var bitmap = new RenderTargetBitmap(width * dpi / 96, height * dpi / 96, dpi, dpi, PixelFormats.Pbgra32);
                bitmap.Render(content);
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(bitmap));
                using var stream = File.Create(Path.Combine(folder, $"write-approval-{dpi}.png"));
                png.Save(stream);
            }
            confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(window.Approved);
        }
        finally
        {
            if (!window.Approved)
                window.Close();
        }
    }

    private static void RunSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
#pragma warning disable CA1031 // Propagate an assertion or WPF failure to the test thread.
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
#pragma warning restore CA1031
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)), "The detached WPF test did not stop.");
        failure?.Throw();
    }

}
