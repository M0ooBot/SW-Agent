using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SwAgent.Bridge.Knowledge;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Tray;
using SwAgent.Tests.Shared;
using Xunit;

namespace SwAgent.Bridge.Tests.Tray;

public sealed class KnowledgeReviewRenderTests
{
    [Fact]
    public async Task Capture_review_and_tray_layouts_when_requested()
    {
        var folder = Environment.GetEnvironmentVariable("SWAGENT_REVIEW_SCREENSHOTS");
        Assert.SkipUnless(!string.IsNullOrWhiteSpace(folder), "Set SWAGENT_REVIEW_SCREENSHOTS to a local directory to render review evidence.");
        await using var feed = FakeKnowledgeFeed.Start();
        var pinned = TestPackageBuilder.Standard("2.0.0").ZipBytes();
        var pin = KnowledgePin.Parse($"v2.0.0 sha256:{TestPackageBuilder.Sha256(pinned)}");
        feed.AddDownload(pin.Tag, new FeedAsset(pin.AssetName, pinned));
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InstallPackage = false,
            KnowledgeUpdates = new KnowledgeUpdaterOptions(pin, SemanticVersion.Parse("0.1.0"), "0.1.0")
            {
                Source = KnowledgeSource.Feed(feed.Url, pin),
            },
        });
        await FakeWorkers.Until(() => bridge.Knowledge.PackageVersion == "2.0.0", TimeSpan.FromSeconds(25), "the pinned package");
        var next = TestPackageBuilder.Standard("2.1.0");
        next.Scripts[0] = next.Scripts[0] with { Code = "// Converts STEP files using the supplied options.\nreturn 1;\n" };
        next.Scripts[1] = next.Scripts[1] with { Code = next.Scripts[1].Code + "// Write a detailed result.\n" };
        feed.Latest = FeedRelease.Of(next, "## Conversion and file upgrade\n\n- Use the requested options for STEP imports.\n- Write a detailed result after upgrading files.");
        Assert.Equal(KnowledgeOutcomeKind.Pending, (await bridge.Host.Knowledge.CheckAsync(fromTray: true, TestContext.Current.CancellationToken)).Kind);
        var (review, error) = await bridge.Host.Knowledge.ReadReviewAsync();
        Assert.Null(error);
        Assert.NotNull(review);
        Directory.CreateDirectory(folder!);
        RunSta(() => Render(bridge, review, folder!));
    }

    [Fact]
    public void Diff_keeps_context_and_separates_distant_changes()
    {
        var before = string.Join('\n', Enumerable.Range(1, 20));
        var after = before.Replace("\n2\n", "\nnew A\n", StringComparison.Ordinal)
            .Replace("\n17\n", "\nnew B\n", StringComparison.Ordinal);
        var lines = ReviewDiff.Lines(before, after, "script.csx").ToArray();

        Assert.Equal(2, lines.Count(line => line.Text.StartsWith("@@", StringComparison.Ordinal)));
        Assert.Contains(new DiffLine('-', "2"), lines);
        Assert.Contains(new DiffLine('+', "new B"), lines);
        Assert.DoesNotContain(new DiffLine(' ', "10"), lines);
    }

    private static void Render(BridgeUnderTest bridge, KnowledgeReview review, string folder)
    {
        var window = new KnowledgeReviewWindow(bridge.Host.Knowledge, activate: false);
        try
        {
            window.Render(review, null);
            var content = (FrameworkElement)window.Content;
            var tabs = (TabControl)window.FindName("SourceTabs");
            tabs.SelectedIndex = 2;
            foreach (var dpi in new[] { 96, 144 })
            {
                const int width = 920;
                const int height = 650;
                content.Measure(new Size(width, height));
                content.Arrange(new Rect(0, 0, width, height));
                content.UpdateLayout();
                content.Dispatcher.Invoke(static () => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                var bitmap = new RenderTargetBitmap(width * dpi / 96, height * dpi / 96, dpi, dpi, PixelFormats.Pbgra32);
                var visual = new DrawingVisual();
                using (var drawing = visual.RenderOpen())
                {
                    drawing.DrawRectangle(SystemColors.WindowBrush, null, new Rect(0, 0, width, height));
                    drawing.DrawRectangle(new VisualBrush(content) { AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top },
                        null, new Rect(0, 0, width, height));
                }
                bitmap.Render(visual);
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(bitmap));
                using var stream = File.Create(Path.Combine(folder, $"knowledge-review-{dpi}.png"));
                png.Save(stream);
            }
        }
        finally
        {
            window.Close();
        }

        using var tray = new TrayIcon(bridge.Host, "review-render", () => { }, bridge.Log);
        tray.NotifyIcon.Visible = false;
        var menu = tray.NotifyIcon.ContextMenuStrip!;
        Assert.Contains(menu.Items.Cast<System.Windows.Forms.ToolStripItem>(), item => item.Available && item.Text?.Contains("update 2.1.0 waiting for review", StringComparison.Ordinal) == true);
        Assert.Contains(menu.Items.Cast<System.Windows.Forms.ToolStripItem>(), item => item.Available && item.Text == "Review knowledge update 2.1.0…");
        using var scaledFont = new System.Drawing.Font(menu.Font.FontFamily, menu.Font.SizeInPoints * 1.5f);
        menu.Font = scaledFont;
        menu.PerformLayout();
        menu.Size = menu.GetPreferredSize(System.Drawing.Size.Empty);
        using var trayBitmap = new System.Drawing.Bitmap(menu.Width, menu.Height);
        menu.DrawToBitmap(trayBitmap, new System.Drawing.Rectangle(0, 0, menu.Width, menu.Height));
        trayBitmap.Save(Path.Combine(folder, "knowledge-tray-150.png"), System.Drawing.Imaging.ImageFormat.Png);
    }

    private static void RunSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
#pragma warning disable CA1031 // Rethrow on the test's thread.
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
