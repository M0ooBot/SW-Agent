using SwAgent.Win32.Windows;
using Xunit;

namespace SwAgent.Win32.Tests.Windows;

/// <summary>
/// When replay holds for a dialog (SPEC/01 §5.4, §6), judged on a snapshot of top-level windows: a
/// disabled SolidWorks window that owns a window (directly or as the root, visible or not, of any
/// process), or a minimized frame with something disabled; never for modeless windows.
/// </summary>
public sealed class DialogRuleTests
{
    private const int Sw = 100;
    private const int Other = 200;
    private const nint Frame = 0x10;
    private const nint Pane = 0x20;
    private const nint Box = 0x30;

    [Fact]
    public void Nothing_owned_by_a_disabled_window_holds_nothing()
    {
        Assert.Null(DialogRule.FindHold([], Sw));
        Assert.Null(DialogRule.FindHold([W(Frame, Sw)], Sw));
    }

    [Fact]
    public void A_modeless_window_over_an_enabled_frame_does_not_hold()
    {
        Assert.Null(DialogRule.FindHold([W(Pane, Sw, owner: Frame, root: Frame), W(Frame, Sw)], Sw));
    }

    [Fact]
    public void A_box_over_a_disabled_frame_holds()
    {
        Assert.Equal(Box, DialogRule.FindHold([W(Box, Sw, owner: Frame, root: Frame), W(Frame, Sw, enabled: false)], Sw)?.Hwnd);
    }

    [Fact]
    public void A_hidden_owned_window_of_a_disabled_frame_holds_and_a_visible_one_is_named_first()
    {
        TopWindow[] hiddenOnly = [W(Box, Sw, owner: Frame, root: Frame, visible: false), W(Frame, Sw, enabled: false)];
        Assert.Equal(Box, DialogRule.FindHold(hiddenOnly, Sw)?.Hwnd);

        TopWindow[] both = [W(0x40, Sw, owner: Frame, root: Frame, visible: false), W(Box, Sw, owner: Frame, root: Frame), W(Frame, Sw, enabled: false)];
        Assert.Equal(Box, DialogRule.FindHold(both, Sw)?.Hwnd);
    }

    [Fact]
    public void A_modal_box_owned_by_a_modeless_pane_holds_although_the_frame_takes_input()
    {
        // The box disables its direct owner, the pane; the frame, the root owner, stays enabled.
        TopWindow[] windows = [W(Box, Sw, owner: Pane, root: Frame), W(Pane, Sw, owner: Frame, root: Frame, enabled: false), W(Frame, Sw)];
        Assert.Equal(Box, DialogRule.FindHold(windows, Sw)?.Hwnd);
    }

    [Fact]
    public void A_box_of_another_process_owned_by_solidworks_holds()
    {
        TopWindow[] windows = [W(Box, Other, owner: Frame, root: Frame), W(Frame, Sw, enabled: false)];
        Assert.Equal(Box, DialogRule.FindHold(windows, Sw)?.Hwnd);
    }

    [Fact]
    public void A_box_another_application_shows_over_its_own_window_does_not_hold()
    {
        TopWindow[] windows = [W(Box, Other, owner: 0x50, root: 0x50), W(0x50, Other, enabled: false), W(Frame, Sw)];
        Assert.Null(DialogRule.FindHold(windows, Sw));
    }

    [Fact]
    public void A_minimized_frame_that_is_disabled_holds_even_when_its_box_cannot_be_seen()
    {
        Assert.Equal(Frame, DialogRule.FindHold([W(Frame, Sw, enabled: false, iconic: true)], Sw)?.Hwnd);
    }

    [Fact]
    public void A_minimized_frame_whose_owned_window_is_disabled_holds()
    {
        TopWindow[] windows = [W(Pane, Sw, owner: Frame, root: Frame, enabled: false), W(Frame, Sw, iconic: true)];
        Assert.Equal(Frame, DialogRule.FindHold(windows, Sw)?.Hwnd);
    }

    [Fact]
    public void A_minimized_frame_with_nothing_disabled_does_not_hold()
    {
        Assert.Null(DialogRule.FindHold([W(Pane, Sw, owner: Frame, root: Frame), W(Frame, Sw, iconic: true)], Sw));
    }

    [Fact]
    public void Input_method_helpers_and_hidden_owners_disabled_by_nature_do_not_hold()
    {
        // Every thread with windows has a hidden, disabled "Default IME" window owning "MSCTFIME UI".
        TopWindow[] windows = [W(0x60, Sw, owner: 0x61, root: Frame, visible: false, enabled: false, cls: "MSCTFIME UI"), W(0x61, Sw, owner: Frame, root: Frame, visible: false, enabled: false, cls: "IME"), W(Frame, Sw)];
        Assert.Null(DialogRule.FindHold(windows, Sw));
        TopWindow[] hiddenOwner = [W(Box, Sw, owner: 0x70, root: 0x70, visible: false), W(0x70, Sw, visible: false, enabled: false), W(Frame, Sw)];
        Assert.Null(DialogRule.FindHold(hiddenOwner, Sw));
        TopWindow[] minimized = [W(0x61, Sw, owner: Frame, root: Frame, visible: false, enabled: false, cls: "IME"), W(Frame, Sw, iconic: true)];
        Assert.Null(DialogRule.FindHold(minimized, Sw));
    }

    [Fact]
    public void A_starting_solidworks_box_owned_by_its_disabled_splash_is_its_startup_dialog()
    {
        // SolidWorks 2026's toolbar message (SPEC/11 §14): a #32770 owned by the splash, which is shown and disabled; no frame yet.
        const nint splash = 0x40;
        IReadOnlyList<TopWindow> windows = [W(Box, Sw, owner: splash, root: splash), W(splash, Sw, enabled: false, cls: "Afx:splash")];
        Assert.Equal(Box, DialogRule.FindStartupDialog(windows, Sw, _ => "SOLIDWORKS Design")?.Hwnd);
        Assert.Equal(Box, DialogRule.FindHold(windows, Sw)?.Hwnd); // the replay rule sees it too, once someone watches
    }

    [Fact]
    public void A_shown_top_level_box_with_a_caption_is_a_startup_dialog_though_its_owner_is_not_shown()
    {
        // The second-session journal box: owned by the frame being made, which is not shown yet.
        IReadOnlyList<TopWindow> windows = [W(Box, Sw, owner: Frame, root: Frame), W(Frame, Sw, visible: false, enabled: false, cls: "Afx:frame")];
        Assert.Null(DialogRule.FindHold(windows, Sw));
        Assert.Equal(Box, DialogRule.FindStartupDialog(windows, Sw, h => h == Box ? "SOLIDWORKS" : "")?.Hwnd);
        Assert.Equal(Box, DialogRule.FindStartupDialog([W(Box, Sw)], Sw, _ => "SOLIDWORKS")?.Hwnd); // unowned too
    }

    [Fact]
    public void Once_the_process_shows_its_frame_no_box_is_a_startup_dialog()
    {
        // The frame has a title bar; the splash has none. A box over a shown frame (Save As, Options) is the user's.
        IReadOnlyList<TopWindow> overFrame = [W(Box, Sw, owner: Frame, root: Frame), W(Frame, Sw, enabled: false, cls: "Afx:frame") with { Style = TopWindow.Caption }];
        Assert.Equal(Box, DialogRule.FindHold(overFrame, Sw)?.Hwnd);
        Assert.Null(DialogRule.FindStartupDialog(overFrame, Sw, _ => "Save As"));
        IReadOnlyList<TopWindow> topLevel = [W(Box, Sw), W(Frame, Sw, cls: "Afx:frame") with { Style = TopWindow.Caption | 0x10000000 }];
        Assert.Null(DialogRule.FindStartupDialog(topLevel, Sw, _ => "SOLIDWORKS"));
        IReadOnlyList<TopWindow> hiddenFrame = [W(Box, Sw), W(Frame, Sw, visible: false, cls: "Afx:frame") with { Style = TopWindow.Caption }];
        Assert.Equal(Box, DialogRule.FindStartupDialog(hiddenFrame, Sw, _ => "SOLIDWORKS")?.Hwnd); // the frame being made is not shown yet
    }

    [Fact]
    public void An_untitled_hidden_or_foreign_box_or_another_class_is_no_startup_dialog()
    {
        Assert.Null(DialogRule.FindStartupDialog([W(Box, Sw)], Sw, _ => "")); // the untitled shell SolidWorks shows briefly
        Assert.Null(DialogRule.FindStartupDialog([W(Box, Sw, visible: false)], Sw, _ => "SOLIDWORKS"));
        Assert.Null(DialogRule.FindStartupDialog([W(Box, Other)], Sw, _ => "SOLIDWORKS"));
        Assert.Null(DialogRule.FindStartupDialog([W(Box, Sw, cls: "Afx:splash")], Sw, _ => "splash"));
        Assert.Null(DialogRule.FindStartupDialog([], Sw, _ => "SOLIDWORKS"));
    }

    private static TopWindow W(nint hwnd, int pid, nint owner = 0, nint root = 0, bool visible = true, bool enabled = true, bool iconic = false, string cls = "#32770") =>
        new(hwnd, pid, owner, root == 0 ? hwnd : root, visible, enabled, iconic, cls);
}
