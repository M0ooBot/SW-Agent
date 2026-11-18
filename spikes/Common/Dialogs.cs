using SolidWorks.Interop.swconst;
using static SwAgent.Spikes.NativeMethods;

namespace SwAgent.Spikes;

/// <summary>A dialog the harness raised, as found through Win32.</summary>
public sealed record SpikeDialog(WindowInfo Window, IReadOnlyList<ControlInfo> Controls, bool OwnedByFrame);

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
/// answered. <see cref="Dismiss"/> finds that box through Win32 alone (it works while SolidWorks' COM is blocked) and
/// posts it <c>WM_COMMAND</c> for its OK button: no keyboard, no mouse, no focus change. Only a box whose text
/// carries <see cref="Marker"/> is ever dismissed, and only in an instance the harness started: a dialog SolidWorks
/// raised itself is never answered (DESIGN.md §7.3).
/// </summary>
public static class Dialogs
{
    public const string Marker = "SW-Agent spike: do not answer";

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

    /// <summary>The harness's own boxes currently shown by <paramref name="pid"/> (Win32 only).</summary>
    public static IReadOnlyList<SpikeDialog> Find(int pid)
    {
        var owned = OwnedInstances.Require(pid);
        var found = new List<SpikeDialog>();
        foreach (var w in Win32Windows.TopLevelOf(pid, visibleOnly: true))
        {
            var controls = Win32Windows.ControlsOf(new IntPtr(w.Hwnd));
            bool ours = controls.Any(c => c.Text.Contains(Marker, StringComparison.Ordinal))
                        || w.Title.Contains(Marker, StringComparison.Ordinal);
            if (!ours) continue;
            long root = GetAncestor(new IntPtr(w.Hwnd), GA_ROOTOWNER).ToInt64();
            found.Add(new SpikeDialog(w, controls, owned.FrameHwnd != 0 && (w.Owner == owned.FrameHwnd || root == owned.FrameHwnd)));
        }
        return found;
    }

    /// <summary>
    /// Posts <c>WM_COMMAND(BN_CLICKED)</c> for the OK button to the harness's box in <paramref name="pid"/>'s instance,
    /// then waits up to <paramref name="waitClosed"/> for it to go. The button is the control with id <c>IDOK</c>; if
    /// there is none but exactly one button, that button's id is used (a message box with only OK may give its
    /// button another id: needs verification, and the choice is logged).
    /// </summary>
    public static async Task<DismissResult> Dismiss(int pid, JsonLog log, TimeSpan waitClosed)
    {
        ArgumentNullException.ThrowIfNull(log);
        OwnedInstances.Require(pid);
        var foregroundBefore = Win32Windows.Foreground();
        var all = Win32Windows.TopLevelOf(pid, visibleOnly: true);
        var dialogs = Find(pid);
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
        if (buttons.FirstOrDefault(b => b.Id == IDOK) is { } ok)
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

        var wParam = new IntPtr((BN_CLICKED << 16) | (id.Value & 0xFFFF));
        bool posted = PostMessage(new IntPtr(dialog.Window.Hwnd), WM_COMMAND, wParam, new IntPtr(buttonHwnd));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        bool closed = false;
        while (posted && clock.Elapsed < waitClosed)
        {
            if (!Win32Windows.Exists(dialog.Window.Hwnd) || !NativeMethods.IsWindowVisible(new IntPtr(dialog.Window.Hwnd)))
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
