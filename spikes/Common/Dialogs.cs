using SolidWorks.Interop.swconst;
using static SwAgent.Spikes.NativeMethods;

namespace SwAgent.Spikes;

/// <summary>
/// A dialog the harness raised, as found through Win32. <paramref name="TaskDialog"/>: a task dialog (its text is
/// drawn by a DirectUIHWND, not held by a control); <paramref name="MarkerIn"/>: where the marker was read ("title",
/// "control", or "ui-automation").
/// </summary>
public sealed record SpikeDialog(WindowInfo Window, IReadOnlyList<ControlInfo> Controls, bool OwnedByFrame, bool TaskDialog, string MarkerIn);

/// <summary>What <see cref="Dialogs.Dismiss"/> did.</summary>
public sealed record DismissResult(
    bool Found,
    bool Posted,
    bool Closed,
    long? Hwnd,
    int? ButtonId,
    string? ButtonChoice,
    bool? OwnedByFrame,
    double? ClosedAfterMs,
    ForegroundInfo ForegroundBefore,
    ForegroundInfo ForegroundAfter,
    IReadOnlyList<WindowInfo> WindowsOfProcess,
    string? Problem);

/// <summary>
/// Putting a call "behind a dialog" and taking the dialog away again (SPEC/00 "Harness").
/// <see cref="Raise"/> calls <c>ISldWorks.SendMsgToUser2</c>, which blocks the calling client until the box is
/// answered. <see cref="Dismiss"/> finds that box without COM (it works while SolidWorks' COM is blocked) and posts
/// it the message that presses its OK button: no keyboard, no mouse, no focus change. Only a box whose text carries
/// <see cref="Marker"/> is ever dismissed, and only in an instance the harness started: a dialog SolidWorks raised
/// itself is never answered (DESIGN.md §7.3).
/// <para>
/// SolidWorks 2026 shows that box as a task dialog (class <c>#32770</c> titled "SOLIDWORKS …", its text drawn by a
/// <c>DirectUIHWND</c>; first real run, 2026-11-18): no control holds the text, so it is read through UI Automation
/// (<see cref="UiaText"/>), and OK is pressed with <c>TDM_CLICK_BUTTON</c>. A classic message box is read from its
/// controls and pressed with <c>WM_COMMAND</c>, as before. A box can also be up but hidden (seen once, in an
/// instance that had stopped answering), so dialog-class windows are looked at whether visible or not.
/// </para>
/// </summary>
public static class Dialogs
{
    public const string Marker = "SW-Agent spike: do not answer";

    private const string DialogClass = "#32770";
    private const string DirectUiClass = "DirectUIHWND";
    private const uint TDM_CLICK_BUTTON = 0x0400 + 102; // WM_USER + 102, wParam = the button id

    /// <summary>
    /// Shows the box from <paramref name="session"/>'s instance and blocks until it is answered; returns the
    /// <c>swMessageBoxResult_e</c> value. Must run on the session's STA, inside the call being studied.
    /// </summary>
    public static int Raise(SwSession session, string text)
    {
        ArgumentNullException.ThrowIfNull(session);
        OwnedInstances.Require(session.Pid);
        string message = text.Contains(Marker, StringComparison.Ordinal) ? text : Marker + ". " + text;
        return session.App.SendMsgToUser2(message, (int)swMessageBoxIcon_e.swMbInformation, (int)swMessageBoxBtn_e.swMbOk);
    }

    /// <summary>
    /// The harness's own boxes currently up in <paramref name="pid"/>'s instance: its visible top-level windows and its
    /// dialog-class ones (visible or not) whose title, controls or, for a task dialog, UI Automation text carry the
    /// marker. No COM call into SolidWorks.
    /// </summary>
    public static IReadOnlyList<SpikeDialog> Find(int pid)
    {
        var owned = OwnedInstances.Require(pid);
        var found = new List<SpikeDialog>();
        foreach (var w in Win32Windows.TopLevelOf(pid, visibleOnly: false))
        {
            if (!w.Visible && w.ClassName != DialogClass) continue;
            var controls = Win32Windows.ControlsOf(new IntPtr(w.Hwnd));
            bool taskDialog = controls.Any(c => c.ClassName == DirectUiClass);
            string? markerIn =
                w.Title.Contains(Marker, StringComparison.Ordinal) ? "title"
                : controls.Any(c => c.Text.Contains(Marker, StringComparison.Ordinal)) ? "control"
                : taskDialog && UiaText.Carries(w.Hwnd, Marker) ? "ui-automation"
                : null;
            if (markerIn is null) continue;
            long root = GetAncestor(new IntPtr(w.Hwnd), GA_ROOTOWNER).ToInt64();
            found.Add(new SpikeDialog(w, controls, owned.FrameHwnd != 0 && (w.Owner == owned.FrameHwnd || root == owned.FrameHwnd), taskDialog, markerIn));
        }
        return found;
    }

    /// <summary>
    /// Presses OK on the harness's box in <paramref name="pid"/>'s instance by a posted message, then waits up to
    /// <paramref name="waitClosed"/> for it to go. A task dialog is posted <c>TDM_CLICK_BUTTON(IDOK)</c> (its one
    /// button, OK). A classic box is posted <c>WM_COMMAND(BN_CLICKED)</c> for the control with id <c>IDOK</c>, or, if
    /// there is none but exactly one button, for that button (a message box with only OK may give its button another
    /// id: needs verification, and the choice is logged).
    /// </summary>
    /// <summary>What every dialog-class window of the instance holds, when none carries the marker: what the run needs
    /// to see why (its controls, and what UI Automation reads in it).</summary>
    private static void LogCandidates(int pid, JsonLog log)
    {
        var candidates = Win32Windows.TopLevelOf(pid, visibleOnly: false)
            .Where(w => w.ClassName == DialogClass)
            .Select(w => new
            {
                window = w,
                controls = Win32Windows.ControlsOf(new IntPtr(w.Hwnd)).Select(c => $"{c.ClassName}#{c.Id}:{c.Text}"),
                uiaNames = UiaText.NamesUnder(w.Hwnd),
            })
            .ToList();
        log.Event("dialog.candidates", new { pid, candidates });
    }

    public static async Task<DismissResult> Dismiss(int pid, JsonLog log, TimeSpan waitClosed)
    {
        ArgumentNullException.ThrowIfNull(log);
        OwnedInstances.Require(pid);
        var foregroundBefore = Win32Windows.Foreground();
        var all = Win32Windows.TopLevelOf(pid, visibleOnly: true);
        var dialogs = Find(pid);
        if (dialogs.Count == 0) LogCandidates(pid, log);
        if (dialogs.Count != 1)
        {
            var none = new DismissResult(false, false, false, null, null, null, null, null, foregroundBefore,
                Win32Windows.Foreground(), all,
                dialogs.Count == 0 ? "no visible window of this process carries the marker text" : $"{dialogs.Count} marked dialogs; refusing to guess");
            log.Event("dialog.dismiss", none);
            return none;
        }

        var dialog = dialogs[0];
        var buttons = dialog.Controls.Where(c => c.ClassName.Equals("Button", StringComparison.OrdinalIgnoreCase)).ToList();
        int? id = null;
        string? choice = null;
        long buttonHwnd = 0;
        if (dialog.TaskDialog)
        {
            (id, choice) = (IDOK, "TDM_CLICK_BUTTON(IDOK) to the task dialog");
        }
        else if (buttons.FirstOrDefault(b => b.Id == IDOK) is { } ok)
        {
            (id, choice, buttonHwnd) = (IDOK, "IDOK", ok.Hwnd);
        }
        else if (buttons.Count == 1)
        {
            (id, choice, buttonHwnd) = (buttons[0].Id, $"the only button (id {buttons[0].Id}, \"{buttons[0].Text}\")", buttons[0].Hwnd);
        }

        if (id is null)
        {
            var noButton = new DismissResult(true, false, false, dialog.Window.Hwnd, null, null, dialog.OwnedByFrame, null,
                foregroundBefore, Win32Windows.Foreground(), all, "no IDOK button and not exactly one button");
            log.Event("dialog.dismiss", new { result = noButton, dialog.Controls });
            return noButton;
        }

        var hwnd = new IntPtr(dialog.Window.Hwnd);
        bool posted = dialog.TaskDialog
            ? PostMessage(hwnd, TDM_CLICK_BUTTON, new IntPtr(IDOK), IntPtr.Zero)
            : PostMessage(hwnd, WM_COMMAND, new IntPtr((BN_CLICKED << 16) | (id.Value & 0xFFFF)), new IntPtr(buttonHwnd));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        bool closed = false;
        while (posted && clock.Elapsed < waitClosed)
        {
            // Gone, or hidden after having been shown (a box found hidden is closed only once it is gone).
            if (!Win32Windows.Exists(dialog.Window.Hwnd) || (dialog.Window.Visible && !NativeMethods.IsWindowVisible(hwnd)))
            {
                closed = true;
                break;
            }
            await Task.Delay(50).ConfigureAwait(false);
        }

        var result = new DismissResult(true, posted, closed, dialog.Window.Hwnd, id, choice, dialog.OwnedByFrame,
            closed ? clock.Elapsed.TotalMilliseconds : null, foregroundBefore, Win32Windows.Foreground(), all,
            posted ? (closed ? null : "posted, but the box did not close") : "PostMessage failed");
        log.Event("dialog.dismiss", new { result, dialog.Controls });
        return result;
    }
}
