using System.Globalization;
using static SwAgent.Win32.NativeMethods;

namespace SwAgent.Win32.Windows;

/// <summary>A window that holds replay, as Win32 sees it.</summary>
/// <param name="Hwnd">Its window handle.</param>
/// <param name="ClassName">Its window class (<c>#32770</c> for a dialog, a message box or a task dialog).</param>
/// <param name="Title">Its caption; empty when it has none.</param>
public sealed record SolidWorksDialog(nint Hwnd, string ClassName, string Title)
{
    /// <summary>What to call it: its caption, else its window class.</summary>
    public string Name => Title.Length > 0 ? Title : ClassName;
}

/// <summary>
/// Whether a dialog owned by a SolidWorks' windows is up (SPEC/01 §5.4, §6; DESIGN.md §7.4 step 3):
/// replay holds while one is, since it may be the dead call's box or a "save?" box replay must not
/// race. Win32 only, read-only, never COM, so it answers while SolidWorks' COM is blocked. Any thread.
/// </summary>
public interface IDialogDetector
{
    /// <summary>The window that holds replay in the SolidWorks with this process id, or null when nothing does.</summary>
    /// <param name="swPid">The SolidWorks process id.</param>
    /// <returns>The dialog, or null.</returns>
    SolidWorksDialog? FindModal(int swPid);

    /// <summary>SolidWorks' top-level windows and the windows they own, one line, for the log (what the rule saw).</summary>
    /// <param name="swPid">The SolidWorks process id.</param>
    /// <returns>The description.</returns>
    string Describe(int swPid);
}

/// <summary>A top-level window's place and state, read without sending it a message.</summary>
/// <param name="Hwnd">Its handle.</param>
/// <param name="Pid">The process that owns it.</param>
/// <param name="Owner">Its direct owner (<c>GW_OWNER</c>), or 0.</param>
/// <param name="RootOwner">The root of its owner chain (<c>GA_ROOTOWNER</c>); itself when it has no owner.</param>
/// <param name="Visible">It has the visible style.</param>
/// <param name="Enabled">It takes input.</param>
/// <param name="Iconic">It is minimized.</param>
/// <param name="ClassName">Its window class (read without a message).</param>
/// <param name="Style">Its window style (<c>GWL_STYLE</c>, read without a message); 0 when not read.</param>
public readonly record struct TopWindow(nint Hwnd, int Pid, nint Owner, nint RootOwner, bool Visible, bool Enabled, bool Iconic, string ClassName = "", long Style = 0)
{
    /// <summary>WS_CAPTION: a title bar (WS_BORDER | WS_DLGFRAME).</summary>
    public const long Caption = 0x00C00000;

    /// <summary>Whether it has a title bar: a frame or a dialog has one, SolidWorks' splash has none.</summary>
    public bool HasCaption => (Style & Caption) == Caption;
}

/// <summary>
/// The rule that decides whether replay holds, over a snapshot of every top-level window (so it is
/// unit-tested without windows). A SolidWorks window holds replay when either:
/// <list type="bullet">
/// <item>it is shown (it has the visible style; minimized counts) but disabled, and owns a window,
/// visible or not, directly or as the root of the owner chain, in any process: Windows disables the
/// owner of a modal dialog, message box or task dialog while it is up (the owner may be the frame or
/// one of its panes, and the box may come from another process: an add-in, a COM client passing the
/// frame as owner);</item>
/// <item>it is a frame (it has no owner) that is minimized while it, or a window it owns, is disabled:
/// a minimized frame may hide its box.</item>
/// </list>
/// A modeless window (the FeatureManager's floating panes, the welcome screen) leaves its owner
/// enabled and does not hold. Windows' input-method helpers (classes <c>IME</c> and <c>MSCTFIME UI</c>,
/// one pair per thread with windows, hidden and disabled, owned by the thread's windows) are never
/// dialogs: they are left out. Hidden windows that are disabled by nature (they own those helpers)
/// do not hold either, hence a holding owner must be shown (found by this rule's own tests, where
/// the input-method helpers of the test's thread held at once).
/// </summary>
public static class DialogRule
{
    /// <summary>The window to report as the one holding replay, or null.</summary>
    /// <param name="windows">Every top-level window, in Z order (topmost first).</param>
    /// <param name="swPid">The SolidWorks process id.</param>
    /// <returns>The holding window (preferring a visible owned one), or null.</returns>
    public static TopWindow? FindHold(IReadOnlyList<TopWindow> windows, int swPid)
    {
        ArgumentNullException.ThrowIfNull(windows);
        var real = windows.Where(w => !IsInputMethodHelper(w)).ToList();
        var solidWorks = real.Where(w => w.Pid == swPid).ToDictionary(w => w.Hwnd);
        bool DisabledSolidWorks(nint hwnd) => hwnd != 0 && solidWorks.TryGetValue(hwnd, out var w) && w.Visible && !w.Enabled;

        var owned = real.Where(w => w.Owner != 0 && w.Owner != w.Hwnd && (DisabledSolidWorks(w.Owner) || (w.RootOwner != w.Hwnd && DisabledSolidWorks(w.RootOwner)))).ToList();
        if (owned.FirstOrDefault(w => w.Visible) is { Hwnd: not 0 } shown)
            return shown;
        if (owned.Count > 0)
            return owned[0];

        foreach (var frame in solidWorks.Values.Where(w => w.Owner == 0 && w.Iconic))
        {
            if (!frame.Enabled || real.Any(w => w.Owner != 0 && (w.Owner == frame.Hwnd || w.RootOwner == frame.Hwnd) && !w.Enabled))
                return frame;
        }
        return null;
    }

    /// <summary>
    /// The dialog to report while a SolidWorks starts (SPEC/11 §14), before anything is attached to it. Only while the
    /// process shows no frame (a shown, unowned window with a title bar that is not a dialog): once its frame is shown,
    /// SolidWorks has started, and a box over it (Save As, Options) is the user's, never a startup dialog. Then the holding
    /// window of <see cref="FindHold"/> (a box owned by the splash, which has no title bar and is shown and disabled while
    /// the box is up: SolidWorks 2026's toolbar message), else the first shown top-level dialog (<c>#32770</c>) of the
    /// process with a caption, owned or not (the second-session journal box, whose owner, the frame being made, is not
    /// shown yet). An untitled <c>#32770</c> is left out: SolidWorks shows one briefly while it starts.
    /// </summary>
    /// <param name="windows">Every top-level window, in Z order (topmost first).</param>
    /// <param name="swPid">The SolidWorks process id.</param>
    /// <param name="caption">Reads a window's caption without a message.</param>
    /// <returns>The dialog, or null.</returns>
    public static TopWindow? FindStartupDialog(IReadOnlyList<TopWindow> windows, int swPid, Func<nint, string> caption)
    {
        ArgumentNullException.ThrowIfNull(windows);
        ArgumentNullException.ThrowIfNull(caption);
        if (windows.Any(w => w.Pid == swPid && w.Owner == 0 && w.Visible && w.HasCaption && w.ClassName != DialogClass))
            return null; // the frame is shown: started
        if (FindHold(windows, swPid) is { } hold)
            return hold;
        foreach (var window in windows)
        {
            if (window.Pid == swPid && window.Visible && window.ClassName == DialogClass && caption(window.Hwnd).Length > 0)
                return window;
        }
        return null;
    }

    /// <summary>The window class of a dialog, a message box and a task dialog.</summary>
    public const string DialogClass = "#32770";

    private static bool IsInputMethodHelper(TopWindow window) =>
        window.ClassName is "IME" or "MSCTFIME UI";
}

/// <summary>
/// The real <see cref="IDialogDetector"/>: a snapshot of every top-level window (its process, direct
/// and root owner, visible, enabled and minimized states, none of which sends the window a message)
/// judged by <see cref="DialogRule"/>; the holding window's caption is read without a message too
/// (<c>InternalGetWindowText</c>). Checked on SolidWorks 2026 (Smoke, 2026-11-18): the box
/// <c>SendMsgToUser2</c> raises, the kind a dead call leaves up (spike 1 step 5), is a <c>#32770</c>
/// task dialog owned by the frame, which is disabled while it is up. Not yet seen: SolidWorks' own
/// "save?" boxes. The worker logs the windows the rule saw when replay starts and when a hold starts.
/// </summary>
public sealed class Win32DialogDetector : IDialogDetector
{
    /// <inheritdoc/>
    public SolidWorksDialog? FindModal(int swPid) =>
        DialogRule.FindHold(Snapshot(), swPid) is { } hold ? new SolidWorksDialog(hold.Hwnd, hold.ClassName, Text(hold.Hwnd, InternalGetWindowText)) : null;

    /// <inheritdoc/>
    public string Describe(int swPid)
    {
        var windows = Snapshot();
        var solidWorks = windows.Where(w => w.Pid == swPid).Select(w => w.Hwnd).ToHashSet();
        var lines = windows
            .Where(w => w.ClassName is not ("IME" or "MSCTFIME UI") && (w.Pid == swPid ? w.Visible || w.Owner != 0 : solidWorks.Contains(w.Owner) || solidWorks.Contains(w.RootOwner)))
            .Select(w => string.Create(CultureInfo.InvariantCulture,
                $"0x{w.Hwnd:X} '{Text(w.Hwnd, InternalGetWindowText)}' ({w.ClassName}) pid={w.Pid} owner=0x{w.Owner:X} rootOwner=0x{w.RootOwner:X} visible={w.Visible} enabled={w.Enabled}{(w.Iconic ? " minimized" : "")}"))
            .ToList();
        return lines.Count == 0 ? "no windows" : string.Join("; ", lines);
    }

    /// <summary>Every top-level window, in Z order (topmost first).</summary>
    /// <returns>The windows.</returns>
    public static List<TopWindow> Snapshot() => WindowSnapshot.TopLevel();

    private static string Text(nint hwnd, Func<nint, char[], int, int> read) => WindowSnapshot.Text(hwnd, read);
}
