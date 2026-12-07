using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Safety;
using SwAgent.Bridge.Tray;
using SwAgent.Core.Safety;
using Xunit;
using static SwAgent.Bridge.Tests.Tray.WriteApprovalRenderTests;

namespace SwAgent.Bridge.Tests.Tray;

/// <summary>
/// SPEC/11 §8.1: the override review window has the write dialog's safety properties (DESIGN §12.4) and shows each waiver, the
/// targets, the recovery and verification, the code and an embedded write review. With SWAGENT_OVERRIDE_REVIEW_RENDERS set to a
/// folder, it saves WPF renders of each kind at 96 and 144 DPI (the native desktop captures are OverrideReviewDesktopTests').
/// </summary>
public sealed class OverrideReviewRenderTests
{
    private static readonly string Hash = new('a', 64);
    private static readonly int[] RenderDpis = [96, 144];

    internal static OverrideReview WriteReview() => new("c_01JD0000000000000000000000", OverrideReviewKind.Write, "Claude Code · session s-3f2a9c1b7e04",
        "WSL · Ubuntu", "Export every part of the open gearbox assembly to STEP for the supplier.",
        ["Source · C:\\Work\\Gearbox\\gear.SLDPRT", "Write destination · C:\\Work\\Out\\gear.step",
         "Source · C:\\Work\\Gearbox\\housing.SLDPRT", "Write destination · C:\\Work\\Out\\housing.step"],
        [OverrideWaiver.From(new SafetyWaiver(SafetyRules.ScopeStepEquations, ["C:\\Work\\Gearbox\\gear.SLDPRT"],
            "gear.SLDPRT has 3 equations; the STEP file holds the geometry as rebuilt when the part opens.")),
         OverrideWaiver.From(new SafetyWaiver(SafetyRules.ProofLiveTargetReferenced, ["C:\\Work\\Gearbox\\housing.SLDPRT"],
            "housing.SLDPRT is loaded by the open assembly gearbox.SLDASM, so SW-Agent cannot show it is independently owned."),
            carriedFrom: "c_01JC9999999999999999999999")],
        "New files only: nothing is undone automatically; the result lists each new file to remove by hand.",
        "Full: SW-Agent verifies the result against the approved plan.",
        "var targets = ctx.Params.GetFiles(\"targets\");\nfor (var i = 0; i < targets.Count; i++)\n    Kit.Docs.Export(targets[i], ctx.Params.GetFolder(\"output\"));",
        new WriteApproval("c_01JD0000000000000000000000", "Claude Code", "WSL · Ubuntu", "writes-new-files",
            "Export every part of the open gearbox assembly to STEP for the supplier.", "Export", "C:\\Work\\Out", null,
            [new("Source", "C:\\Work\\Gearbox\\gear.SLDPRT", Hash), new("Write destination", "C:\\Work\\Out\\gear.step", null)],
            "C:\\Work\\Out", "C:\\Users\\Designer\\AppData\\Local\\SwAgentData\\backups\\c_01JD0000000000000000000000", Hash, PartCount: 2)
        { LoadedParts = true },
        Hash);

    internal static OverrideReview WriteReviewWithMany()
    {
        var parts = new[] { "block", "pin", "gear-a", "gear-b", "gear-c", "gear-d", "derived", "twin" };
        var review = WriteReview();
        string[] rules = [SafetyRules.ProofExportOwnership, SafetyRules.ProofLiveTargetReferenced, SafetyRules.ScopeExportBatch,
            SafetyRules.ScopeLiveTargetHidden, SafetyRules.ScopeStepEquations, SafetyRules.ScopeStepExternalReferences];
        return review with
        {
            Write = review.Write! with { PartCount = parts.Length, PartsKind = "" },
            Targets = [.. parts.SelectMany(part => new[] { $"Source · C:\\Work\\Gearbox\\{part}.SLDPRT", $"Write destination · C:\\Work\\Out\\{part}.step" })],
            Waivers = [.. rules.Select(rule => OverrideWaiver.From(new SafetyWaiver(rule, ["C:\\Work\\Gearbox\\block.SLDPRT"],
                string.Concat(Enumerable.Repeat("'C:\\Work\\Gearbox\\block.SLDPRT' is loaded hidden by the open assembly gearbox.SLDASM. ", 6)))))],
        };
    }

    internal static OverrideReview UnrestrictedReview() => new("c_01JD0000000000000000000001", OverrideReviewKind.Unrestricted,
        "Codex · session s-91b0c2d4e6f8", "Windows", "Add the missing sketch dimension to the bracket the open assembly loads hidden (issue #12).",
        ["Target · C:\\Work\\Frame\\frame.SLDASM", "Output folder · C:\\Work\\Out"],
        [OverrideWaiver.From(new SafetyWaiver(SafetyRules.ModeUnrestricted, ["C:\\Work\\Frame\\frame.SLDASM"],
            "The code can open, change, save and close any document through the SolidWorks API. SW-Agent copies unsaved documents first, refuses saves of other unsaved documents, and reports every document the snippet saved, closed, opened or dirtied."))],
        "Best-effort copies: unsaved documents are copied and saved files backed up before it runs. Nothing is restored automatically.",
        "Reduced: SW-Agent reports what the snippet saved, closed, opened or dirtied, but cannot check what it changed inside a document.",
        "var part = (ModelDoc2)ctx.Sw.ActiveDoc;\npart.Extension.SelectByID2(\"Sketch1\", \"SKETCH\", 0, 0, 0, false, 0, null, 0);\npart.EditSketch();",
        null, Hash);

    internal static OverrideReview ReadReview() => new("r_01JD0000000000000000000002", OverrideReviewKind.ObservedRead,
        "Claude Code · session s-3f2a9c1b7e04", "Windows", "Audit every mate of the 80-part conveyor (issue #26).",
        ["Target · C:\\Work\\Conveyor\\conveyor.SLDASM"],
        [OverrideWaiver.From(new SafetyWaiver(SafetyRules.ModeObservedRead, ["C:\\Work\\Conveyor\\conveyor.SLDASM"],
            "SW-Agent records the open documents before and after the read and reports each difference as a finding; a change it cannot see in that record goes unreported."))],
        "Not needed: the read is read-only. SW-Agent puts back the hidden-document defaults and the working directory if the code changed them.",
        "Observed: SW-Agent compares the open documents before and after the read instead of verifying it, and reports any difference.",
        "var mates = new List<string>();\nforeach (Component2 c in (object[])((AssemblyDoc)ctx.Document).GetComponents(false))\n    mates.Add(c.Name2);\nctx.SetResult(mates);",
        null, OverrideReview.CodeHash("ctx.SetResult(1);"));

    [Fact]
    public void The_window_has_the_write_dialogs_safety_properties_and_arms_before_it_can_allow()
    {
        RunSta(() =>
        {
            var window = new OverrideReviewWindow(WriteReview());
            try
            {
                var allow = Assert.IsType<Button>(window.FindName("AllowButton"));
                Assert.False(window.ShowActivated);
                Assert.True(window.Topmost);
                Assert.True(window.ShowInTaskbar);
                Assert.Null(window.Owner);
                Assert.False(allow.IsDefault);
                Assert.False(allow.Focusable);
                Assert.False(allow.IsEnabled);
                Assert.False(window.TryAllow(false));
                allow.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(OverrideAnswer.Declined, window.Answer);
                Assert.Equal("Allow once", allow.Content);
                var forSession = Assert.IsType<CheckBox>(window.FindName("ForSession"));
                forSession.IsChecked = true;
                forSession.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                Assert.Equal("Allow for this session", allow.Content);

                Arm(window, allow);
                allow.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(OverrideAnswer.AllowForSession, window.Answer);
            }
            finally { window.Close(); }
        });
    }

    [Theory]
    [InlineData(640)] // 144 DPI on a 1920 x 1080 screen: 720 logical pixels, 92 percent of the work area
    [InlineData(900)] // 96 DPI on the same screen
    public void The_risk_targets_recovery_and_the_start_of_the_code_are_in_view_without_scrolling(int height)
    {
        RunSta(() =>
        {
            foreach (var review in new[] { WriteReview(), WriteReviewWithMany(), UnrestrictedReview(), ReadReview() })
            {
                var window = new OverrideReviewWindow(review);
                try
                {
                    var content = Assert.IsAssignableFrom<FrameworkElement>(window.Content);
                    content.Measure(new Size(880, height));
                    content.Arrange(new Rect(0, 0, 880, height));
                    content.UpdateLayout();
                    var details = Assert.IsType<ScrollViewer>(window.FindName("Details"));
                    var code = Assert.IsType<TextBox>(window.FindName("Code"));
                    var codeTop = code.TranslatePoint(new Point(0, 0), details).Y;
                    Assert.True(codeTop + 40 <= details.ViewportHeight,
                        $"{review.Kind} at {height}: the code starts at {codeTop:0} of a {details.ViewportHeight:0} viewport");
                    if (details.ScrollableHeight > 1)
                    {
                        // Something is below the fold: the verb waits until the review has been read to its end.
                        window.BeginArming();
                        Assert.Equal(Visibility.Visible, Assert.IsType<TextBlock>(window.FindName("ReadToEnd")).Visibility);
                    }
                }
                finally { window.Close(); }
            }
        });
    }

    [Fact]
    public void Ticking_the_session_box_for_unrestricted_snippets_arms_the_verb_again()
    {
        RunSta(() =>
        {
            var window = new OverrideReviewWindow(UnrestrictedReview());
            try
            {
                var allow = Assert.IsType<Button>(window.FindName("AllowButton"));
                Arm(window, allow);
                TickForSession(window);
                Assert.False(allow.IsEnabled);
                Arm(window, allow);
                Assert.True(window.TryAllow(true));
                Assert.Equal(OverrideAnswer.AllowForSession, window.Answer);
            }
            finally { window.Close(); }
        });
    }

    [Theory]
    [InlineData(Key.Enter)]
    [InlineData(Key.Space)]
    public void Enter_and_Space_never_answer_it(Key key)
    {
        RunSta(() =>
        {
            var window = new OverrideReviewWindow(WriteReview());
            try
            {
                var handle = new WindowInteropHelper(window).EnsureHandle();
                var source = Assert.IsType<HwndSource>(HwndSource.FromHwnd(handle));
                var allow = Assert.IsType<Button>(window.FindName("AllowButton"));
                allow.IsEnabled = true;
                var input = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                allow.RaiseEvent(input);
                Assert.True(input.Handled);
                Assert.Equal(OverrideAnswer.Declined, window.Answer);
                Assert.False(window.IsVisible);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Each_waiver_shows_its_summary_id_and_message_and_the_write_review_is_in_the_same_window()
    {
        RunSta(() =>
        {
            var review = WriteReview();
            var window = new OverrideReviewWindow(review);
            try
            {
                Assert.Equal("Export 2 loaded parts, skipping 2 safety checks?", Assert.IsType<TextBlock>(window.FindName("Heading")).Text);
                var texts = Texts(Assert.IsType<StackPanel>(window.FindName("Waivers")));
                foreach (var waiver in review.Waivers)
                {
                    Assert.Contains(waiver.Summary, texts);
                    Assert.Contains(waiver.Message, texts);
                    Assert.Contains(texts, text => text.StartsWith(waiver.RuleId, StringComparison.Ordinal));
                }
                Assert.Contains(texts, text => text.Contains("carried with priorChangeId", StringComparison.Ordinal));
                Assert.Equal(Visibility.Visible, Assert.IsType<StackPanel>(window.FindName("WritePanel")).Visibility);
                // The write review is plain lines (no inner scroll box), without repeating the targets listed above.
                var details = Assert.IsType<TextBlock>(window.FindName("WriteDetails")).Text;
                Assert.Contains("Plan SHA-256 · " + Hash, details, StringComparison.Ordinal);
                Assert.DoesNotContain("Write destination ·", details, StringComparison.Ordinal);
                Assert.Null(window.FindName("WriteScope"));
                // The write's purpose, with its risk and recovery summary, comes first; the skipped checks are named near the top.
                Assert.Equal(review.Write!.Purpose, Assert.IsType<TextBlock>(window.FindName("Purpose")).Text);
                Assert.Equal("Skips these checks (details below): scope.step-equations, proof.live-target-referenced",
                    Assert.IsType<TextBlock>(window.FindName("SkipsLine")).Text);
                Assert.Contains("Recovery · New files only", Assert.IsType<TextBlock>(window.FindName("Recovery")).Text, StringComparison.Ordinal);
                Assert.Equal(Visibility.Collapsed, Assert.IsType<Border>(window.FindName("UnrestrictedWarning")).Visibility);
                Assert.Equal("Requested by Claude Code · session s-3f2a9c1b7e04 (WSL · Ubuntu) · Change c_01JD0000000000000000000000",
                    Assert.IsType<TextBlock>(window.FindName("OwnerLine")).Text);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void A_batch_that_may_mix_loaded_and_closed_parts_is_headed_by_its_count_alone()
    {
        var batch = new WriteApproval("c_01JD0000000000000000000000", "Codex", "Windows", "writes-new-files", "Export.", "Export", "C:\\Work\\out", null,
            [], "C:\\Work\\out", "C:\\Backups", Hash, PartCount: 8) { PartsKind = "" };
        Assert.Equal("Export 8 parts", WriteApprovalWindow.Question(batch));
        Assert.Equal("Export 8 loaded parts", WriteApprovalWindow.Question(batch with { PartsKind = null, LoadedParts = true }));
    }

    [Fact]
    public void Allowing_unrestricted_snippets_for_the_session_carries_the_plain_words_warning()
    {
        RunSta(() =>
        {
            var unrestricted = new OverrideReviewWindow(UnrestrictedReview());
            var read = new OverrideReviewWindow(ReadReview());
            try
            {
                Assert.Equal("Run an unrestricted snippet with full SolidWorks access?", Assert.IsType<TextBlock>(unrestricted.FindName("Heading")).Text);
                Assert.Equal(Visibility.Visible, Assert.IsType<Border>(unrestricted.FindName("UnrestrictedWarning")).Visibility);
                Assert.Contains("without asking you, as in Auto mode", OverrideReviewWindow.UnrestrictedWarningText, StringComparison.Ordinal);
                Assert.Equal("Run a read without SW-Agent's verification?", Assert.IsType<TextBlock>(read.FindName("Heading")).Text);
                Assert.Equal(Visibility.Collapsed, Assert.IsType<Border>(read.FindName("UnrestrictedWarning")).Visibility);
                Assert.StartsWith("Requested by Claude Code", Assert.IsType<TextBlock>(read.FindName("OwnerLine")).Text, StringComparison.Ordinal);
                Assert.EndsWith("Read r_01JD0000000000000000000002", Assert.IsType<TextBlock>(read.FindName("OwnerLine")).Text, StringComparison.Ordinal);
            }
            finally
            {
                unrestricted.Close();
                read.Close();
            }
        });
    }

    [Fact]
    public void Renders_each_kind_at_96_and_144_dpi_when_requested()
    {
        var folder = Environment.GetEnvironmentVariable("SWAGENT_OVERRIDE_REVIEW_RENDERS");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(folder), "Set SWAGENT_OVERRIDE_REVIEW_RENDERS to a folder to save the renders.");
        Directory.CreateDirectory(folder!);
        RunSta(() =>
        {
            foreach (var (name, review) in new[] { ("write", WriteReview()), ("unrestricted", UnrestrictedReview()), ("observed-read", ReadReview()) })
            {
                var window = new OverrideReviewWindow(review);
                try
                {
                    // As the window opens: its top, before any scrolling.
                    // As the window sizes itself: its content's height at its width, up to its cap.
                    var content = Assert.IsAssignableFrom<FrameworkElement>(window.Content);
                    content.Measure(new Size(window.Width, double.PositiveInfinity));
                    var height = (int)Math.Ceiling(Math.Min(content.DesiredSize.Height, 760));
                    foreach (var dpi in RenderDpis)
                        SaveRender(window, (int)window.Width, height, dpi, Path.Combine(folder!, $"override-{name}-{dpi}.png"));
                }
                finally { window.Close(); }
            }
        });
    }

    /// <summary>Ticks "Allow these rules for this agent session" as a click does, in every build (the window's own hook is Debug-only).</summary>
    internal static void TickForSession(OverrideReviewWindow window)
    {
        var box = Assert.IsType<CheckBox>(window.FindName("ForSession"));
        box.IsChecked = true;
        box.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
    }

    private static void Arm(OverrideReviewWindow window, Button allow)
    {
        var elapsed = Stopwatch.StartNew();
        window.ScrollToEnd();
        window.BeginArming();
        var frame = new DispatcherFrame();
        var observer = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromMilliseconds(25) };
        observer.Tick += (_, _) => frame.Continue = !allow.IsEnabled && elapsed.Elapsed < TimeSpan.FromSeconds(6);
        observer.Start();
        Dispatcher.PushFrame(frame);
        observer.Stop();
        Assert.True(allow.IsEnabled);
        Assert.True(elapsed.Elapsed >= WriteApprovalWindow.ArmDelay - TimeSpan.FromMilliseconds(25));
    }

    private static List<string> Texts(DependencyObject root)
    {
        var texts = new List<string>();
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is TextBlock block)
                texts.Add(block.Text);
            texts.AddRange(Texts(child));
        }
        return texts;
    }

    private static void SaveRender(Window window, int width, int height, int dpi, string path)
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
}
