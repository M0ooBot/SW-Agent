using System.Globalization;
using System.Runtime.InteropServices;
using static SwAgent.Host.Interop.NativeMethods;

namespace SwAgent.Host.Connection;

/// <summary>A window that holds replay, as Win32 sees it.</summary>
/// <param name="Hwnd">Its window handle.</param>
/// <param name="ClassName">Its window class (<c>#32770</c> for a dialog, a message box or a task dialog).</param>
/// <param name="Title">Its caption; empty when it has none.</param>
internal sealed record SolidWorksDialog(nint Hwnd, string ClassName, string Title)
{
    /// <summary>What to call it: its caption, else its window class.</summary>
    public string Name => Title.Length > 0 ? Title : ClassName;
}

/// <summary>
/// Whether a dialog owned by a SolidWorks' windows is up (SPEC/01 §5.4, §6; DESIGN.md §7.4 step 3):
/// replay holds while one is, since it may be the dead call's box or a "save?" box replay must not
/// race. Win32 only, read-only, never COM, so it answers while SolidWorks' COM is blocked. Any thread.
/// </summary>
internal interface IDialogDetector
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
internal readonly record struct TopWindow(nint Hwnd, int Pid, nint Owner, nint RootOwner, bool Visible, bool Enabled, bool Iconic, string ClassName = "");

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
internal static class DialogRule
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
internal sealed class Win32DialogDetector : IDialogDetector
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
    internal static unsafe List<TopWindow> Snapshot()
    {
        var all = new List<nint>();
        var handle = GCHandle.Alloc(all);
        try
        {
            EnumWindows(&Collect, GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }
        var windows = new List<TopWindow>(all.Count);
        foreach (var hwnd in all)
        {
            if (GetWindowThreadProcessId(hwnd, out var pid) == 0)
                continue; // gone meanwhile
            windows.Add(new TopWindow(hwnd, (int)pid, GetWindow(hwnd, GwOwner), GetAncestor(hwnd, GaRootOwner), IsWindowVisible(hwnd), IsWindowEnabled(hwnd), IsIconic(hwnd), Text(hwnd, GetClassName)));
        }
        return windows;
    }

    [UnmanagedCallersOnly]
    private static int Collect(nint hwnd, nint state)
    {
        ((List<nint>)GCHandle.FromIntPtr(state).Target!).Add(hwnd);
        return 1;
    }

    private static string Text(nint hwnd, Func<nint, char[], int, int> read)
    {
        var buffer = new char[256];
        var length = read(hwnd, buffer, buffer.Length);
        return length > 0 ? new string(buffer, 0, Math.Min(length, buffer.Length)) : string.Empty;
    }
}
