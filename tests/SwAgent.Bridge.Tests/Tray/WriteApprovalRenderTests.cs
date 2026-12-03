using System.Diagnostics;
using System.Text.Json;
using SwAgent.Bridge.Mcp;
using SwAgent.Core.Extensions;
using SwAgent.Core.Paths;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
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

#if DEBUG
    [Theory]
    [InlineData(96, 120, 80)]
    [InlineData(144, 180, 120)]
    public void Evidence_renderer_preserves_the_viewport_and_visible_content(int dpi, int pixelWidth, int pixelHeight)
    {
        RunSta(() =>
        {
            var content = new Border
            {
                Background = Brushes.White,
                BorderBrush = Brushes.Black,
                BorderThickness = new Thickness(10),
            };
            content.Measure(new Size(120, 80));
            content.Arrange(new Rect(0, 0, 120, 80));
            var base64 = Assert.IsType<string>(DevWriteApprovalEvidence.Render(content, dpi));
            using var png = new System.IO.MemoryStream(Convert.FromBase64String(base64));
            var frame = BitmapDecoder.Create(png, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            Assert.Equal(pixelWidth, frame.PixelWidth);
            Assert.Equal(pixelHeight, frame.PixelHeight);
            var image = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            var pixel = new byte[4];
            image.CopyPixels(new Int32Rect(1, 1, 1, 1), pixel, 4, 0);
            Assert.Equal<byte>([0, 0, 0, 255], pixel);
            image.CopyPixels(new Int32Rect(pixelWidth / 2, pixelHeight / 2, 1, 1), pixel, 4, 0);
            Assert.Equal<byte>([255, 255, 255, 255], pixel);
        });
    }
#endif

    [Theory]
    [InlineData(Key.Enter)]
    [InlineData(Key.Space)]
    public void Preview_key_route_from_the_confirmation_button_consumes_approval_keys(Key key)
    {
        RunSta(() =>
        {
            var approval = new WriteApproval("c_01JD0000000000000000000000", "Codex", "Windows",
                "writes-new-files", "Save the fixture.", "Save", @"C:\Work\first.sldprt", null,
                [], @"C:\Work", @"C:\Backups", new string('a', 64));
            var window = new WriteApprovalWindow(approval);
            try
            {
                // Create the window's actual HwndSource without showing or focusing it.
                var handle = new WindowInteropHelper(window).EnsureHandle();
                Assert.NotEqual(IntPtr.Zero, handle);
                var source = Assert.IsType<HwndSource>(HwndSource.FromHwnd(handle));
                var confirm = Assert.IsType<Button>(window.FindName("ConfirmButton"));
                confirm.IsEnabled = true;
                var input = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key)
                {
                    RoutedEvent = Keyboard.PreviewKeyDownEvent,
                };
                confirm.RaiseEvent(input);
                Assert.True(input.Handled);
                Assert.False(window.Approved);
                Assert.False(window.IsActive);
                Assert.False(window.IsVisible);
            }
            finally { window.Close(); }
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

    [Fact]
    public void First_save_review_shows_all_native_paths_and_one_confirmation()
    {
        RunSta(() =>
        {
            const string part = @"C:\Work\gear.sldprt";
            const string assembly = @"C:\Work\gearbox.sldasm";
            var approval = new WriteApproval("c_01JD0000000000000000000000", "Codex", "Windows",
                "writes-new-files", "Save the study set.", "Save", part, null,
                [new("First save of Gear", part, null), new("First save of Gearbox", assembly, null)],
                @"C:\Work", @"C:\Backups", new string('a', 64)) { FirstSaveDocumentCount = 2 };
            var window = new WriteApprovalWindow(approval);
            try
            {
                Assert.Equal("First save of 2 documents?", Assert.IsType<TextBlock>(window.FindName("Heading")).Text);
                Assert.Equal("Save documents", Assert.IsType<Button>(window.FindName("ConfirmButton")).Content);
                var scope = Assert.IsType<TextBox>(window.FindName("Scope")).Text;
                Assert.Contains(part, scope, StringComparison.Ordinal);
                Assert.Contains(assembly, scope, StringComparison.Ordinal);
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

    [Theory]
    [InlineData("release")]
    [InlineData("development")]
    [InlineData("long-summary")]
    public void Extension_first_save_displays_the_accepted_source_and_exact_job(string example)
    {
        RunSta(() =>
        {
            const string destination = @"C:\Work\Output\Echo.SLDPRT";
            const string sessionId = "private-session-credential";
            var session = new AgentSession(sessionId, new CallerInfo(CallerPlatform.Wsl, "Ubuntu", "/mnt"), "1.0", "Claude Code");
            var hash = new string('a', 64);
            var development = example == "development";
            var summary = example == "long-summary" ? Enumerable.Range(1, 12).Select(i => $"Review item {i}. {new string('x', 215)}").ToArray() : ["Save the coordinate fixture after review."];
            var job = JsonSerializer.SerializeToElement(new { fileName = "Echo.SLDPRT" });
            var invocation = new ExtensionInvocation("echo", "Echo", "1.0.0", development ? null : hash, "echo-owner", "save", "Echo.SaveJob",
                @"C:\Extensions\echo\worker", "Echo.dll", [], job, ExtensionInvocation.HashJob(job), summary, development, ["32.5.0", "34.1.1"]);
            var approval = new WriteApproval("c_01JD0000000000000000000000", "Claude Code", "WSL · Ubuntu", "writes-new-files",
                "First save of the Echo fixture.", "Save", destination, null, [new("Write destination", destination, null)],
                @"C:\Work\Output", @"C:\Backups", hash).ForExtension(invocation, session);
            var window = new WriteApprovalWindow(approval);
            try
            {
                var scope = Assert.IsType<TextBox>(window.FindName("Scope"));
                Assert.Contains(AgentSession.SessionRef(sessionId), scope.Text, StringComparison.Ordinal);
                Assert.DoesNotContain(sessionId, scope.Text, StringComparison.Ordinal);
                Assert.Contains(development ? "development copy" : "published by echo-owner", scope.Text, StringComparison.Ordinal);
                var text = Assert.IsType<TextBox>(window.FindName("Code"));
                Assert.Contains("Entry · save", text.Text, StringComparison.Ordinal);
                Assert.Contains(summary[^1], text.Text, StringComparison.Ordinal);
                Assert.Contains(development ? "development copy" : hash[..12], text.Text, StringComparison.Ordinal);
                var folder = Environment.GetEnvironmentVariable("SWAGENT_WRITE_APPROVAL_SCREENSHOTS");
                if (!string.IsNullOrWhiteSpace(folder))
                {
                    Directory.CreateDirectory(folder);
                    foreach (var dpi in RenderDpis)
                        SaveRender(window, 880, 505, dpi, Path.Combine(folder, $"extension-save-{example}-{dpi}.png"));
                }
                var toggle = Assert.IsType<System.Windows.Controls.Primitives.ToggleButton>(window.FindName("ViewJobData"));
                toggle.IsChecked = true;
                toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(job.GetRawText(), text.Text);
                Assert.False(window.Approved);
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
                SaveRender(window, width, height, dpi, Path.Combine(folder, $"write-approval-{dpi}.png"));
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

    private static void SaveRender(WriteApprovalWindow window, int width, int height, int dpi, string path)
    {
        var content = Assert.IsAssignableFrom<FrameworkElement>(window.Content);
        content.Measure(new Size(width, height));
        content.Arrange(new Rect(0, 0, width, height));
        content.UpdateLayout();
        var bitmap = new RenderTargetBitmap(width * dpi / 96, height * dpi / 96, dpi, dpi, PixelFormats.Pbgra32);
        bitmap.Render(content);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        png.Save(stream);
    }

    internal static void RunSta(Action action, TimeSpan? timeout = null)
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
        Assert.True(thread.Join(timeout ?? TimeSpan.FromSeconds(20)), "The detached WPF test did not stop.");
        failure?.Throw();
    }

}
