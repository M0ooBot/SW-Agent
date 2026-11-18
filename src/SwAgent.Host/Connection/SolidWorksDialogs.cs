using System.Globalization;
using System.Runtime.InteropServices;
using static SwAgent.Host.Interop.NativeMethods;

namespace SwAgent.Host.Connection;

/// <summary>A modal window up in SolidWorks, as Win32 sees it.</summary>
/// <param name="Hwnd">Its window handle.</param>
/// <param name="ClassName">Its window class (<c>#32770</c> for a dialog, a message box or a task dialog).</param>
/// <param name="Title">Its caption; empty when it has none.</param>
internal sealed record SolidWorksDialog(nint Hwnd, string ClassName, string Title)
{
    /// <summary>What to call it: its caption, else its window class.</summary>
    public string Name => Title.Length > 0 ? Title : ClassName;
}

/// <summary>
/// Whether a dialog owned by a SolidWorks' main frame is up (SPEC/01 §5.4, §6; DESIGN.md §7.4 step 3):
/// replay holds while one is, since it may be the dead call's box or a "save?" box replay must not
/// race. Win32 only, never COM, so it answers while SolidWorks' COM is blocked. Any thread.
/// </summary>
internal interface IDialogDetector
{
    /// <summary>The first modal window up in the SolidWorks with this process id, or null when there is none.</summary>
    /// <param name="swPid">The SolidWorks process id.</param>
    /// <returns>The dialog, or null.</returns>
    SolidWorksDialog? FindModal(int swPid);

    /// <summary>The process's visible top-level windows, one line, for the log (what the rule saw).</summary>
    /// <param name="swPid">The SolidWorks process id.</param>
    /// <returns>The description.</returns>
    string Describe(int swPid);
}

/// <summary>
/// The real <see cref="IDialogDetector"/>. A modal window is a visible top-level window of the
/// SolidWorks process that has an owner, whose root owner is another top-level window of that
/// process (its frame), and whose root owner is disabled: Windows disables the owner of a modal
/// dialog, message box or task dialog while it is up, and never that of a modeless one (the
/// FeatureManager's floating panes, the welcome screen), which must not hold replay for 30 minutes.
/// Checked on SolidWorks 2026 (Smoke, 2026-11-18): the box <c>SendMsgToUser2</c> raises, the kind a
/// dead call leaves up (spike 1 step 5), is a <c>#32770</c> task dialog owned by the frame, and the
/// frame is disabled while it is up; with no box up, the frame and SolidWorks' other top-level window
/// are enabled. Not yet seen: SolidWorks' own "save?" boxes. The worker logs every window the
/// process shows when replay starts and when a hold starts, so a run shows what the rule saw.
/// </summary>
internal sealed class Win32DialogDetector : IDialogDetector
{
    /// <inheritdoc/>
    public SolidWorksDialog? FindModal(int swPid)
    {
        var windows = WindowsOf(swPid);
        var ofProcess = windows.ToHashSet();
        foreach (var hwnd in windows)
        {
            if (!IsWindowVisible(hwnd) || GetWindow(hwnd, GwOwner) == 0)
                continue;
            var root = GetAncestor(hwnd, GaRootOwner);
            if (root == 0 || root == hwnd || !ofProcess.Contains(root) || IsWindowEnabled(root))
                continue;
            return new SolidWorksDialog(hwnd, Text(hwnd, GetClassName), Text(hwnd, GetWindowText));
        }
        return null;
    }

    /// <inheritdoc/>
    public string Describe(int swPid)
    {
        var lines = new List<string>();
        foreach (var hwnd in WindowsOf(swPid))
        {
            if (!IsWindowVisible(hwnd))
                continue;
            var owner = GetWindow(hwnd, GwOwner);
            lines.Add(string.Create(CultureInfo.InvariantCulture,
                $"0x{hwnd:X} '{Text(hwnd, GetWindowText)}' ({Text(hwnd, GetClassName)}) owner=0x{owner:X} rootOwner=0x{GetAncestor(hwnd, GaRootOwner):X} enabled={IsWindowEnabled(hwnd)}"));
        }
        return lines.Count == 0 ? "no visible windows" : string.Join("; ", lines);
    }

    /// <summary>The top-level windows of one process (visible or not), in Z order (topmost first).</summary>
    private static unsafe List<nint> WindowsOf(int pid)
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
        var mine = new List<nint>();
        foreach (var hwnd in all)
        {
            if (GetWindowThreadProcessId(hwnd, out var owner) != 0 && owner == (uint)pid)
                mine.Add(hwnd);
        }
        return mine;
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
