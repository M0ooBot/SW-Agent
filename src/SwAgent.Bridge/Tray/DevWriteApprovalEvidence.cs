#if DEBUG
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SwAgent.Bridge.Jobs;

namespace SwAgent.Bridge.Tray;

internal static partial class DevWriteApprovalEvidence
{
    private sealed class ShowObservation
    {
        public bool? ForegroundPreserved { get; set; }
        public bool Activated { get; set; }
    }

    private static readonly ConditionalWeakTable<Window, ShowObservation> Observations = new();

    internal static bool Requested => Environment.GetEnvironmentVariable("SW_AGENT_TEST_WRITE_EVIDENCE") == "1";

    internal static void ObserveShow(Window window)
    {
        var observation = Observations.GetValue(window, _ => new ShowObservation());
        window.Activated += (_, _) => observation.Activated = true;
        var before = GetForegroundWindow();
        window.Show();
        var after = GetForegroundWindow();
        observation.ForegroundPreserved = before == 0 || after == 0 ? null : before == after;
    }

    internal static string? Capture(WriteApprovalWindow window, WriteApproval approval) => CaptureFields(window, new()
    {
        ["changeId"] = approval.ChangeId,
        ["planHash"] = approval.PlanSha256,
        ["action"] = approval.Action,
        ["destination"] = approval.Destination,
    });

    // SPEC/11 §8.1: the override review, identified by its id, what its answer binds to and its rules.
    internal static string? CaptureOverride(OverrideReviewWindow window) => CaptureFields(window, new()
    {
        ["id"] = window.Review.Id,
        ["kind"] = window.Review.Kind.ToString(),
        ["hash"] = window.Review.Hash,
        ["rules"] = window.Review.RuleList,
        ["heading"] = OverrideReviewWindow.HeadingText(window.Review),
    });

    // The review's own identifying fields, then the capture's.
    private static string? CaptureFields(Window window, Dictionary<string, object?> fields)
    {
        if (!Observations.TryGetValue(window, out var observation) ||
            window.Content is not FrameworkElement content || content.ActualWidth is <= 0 or > 1600 ||
            content.ActualHeight is <= 0 or > 1200)
            return null;
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == 0)
            return null;
        var foreground = GetForegroundWindow();
        var png96 = Render(content, 96);
        var png144 = Render(content, 144);
        if (png96 is null || png144 is null)
            return null;
        fields["hwnd"] = handle.ToInt64();
        fields["nativeDpi"] = VisualTreeHelper.GetDpi(content).PixelsPerInchX;
        fields["showActivated"] = window.ShowActivated;
        fields["topmost"] = window.Topmost;
        fields["foregroundPreservedAtShow"] = observation.ForegroundPreserved;
        fields["activatedBetweenShowAndCapture"] = observation.Activated;
        fields["foregroundAtCapture"] = foreground == 0 ? null : foreground == handle;
        fields["capture"] = "live WPF client content rendered at output DPI";
        fields["png96"] = png96;
        fields["png144"] = png144;
        return JsonSerializer.Serialize(fields);
    }

    internal static string? Render(FrameworkElement content, int dpi)
    {
        var width = content.ActualWidth;
        var height = content.ActualHeight;
        var drawing = new DrawingVisual();
        using (var context = drawing.RenderOpen())
            context.DrawRectangle(new VisualBrush(content), null, new Rect(0, 0, width, height));
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width * dpi / 96), (int)Math.Ceiling(height * dpi / 96),
            dpi, dpi, PixelFormats.Pbgra32);
        bitmap.Render(drawing);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        png.Save(stream);
        return stream.Length <= 4 * 1024 * 1024 ? Convert.ToBase64String(stream.GetBuffer(), 0, (int)stream.Length) : null;
    }

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();
}
#endif
