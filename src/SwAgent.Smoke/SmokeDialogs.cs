using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Connection;
using SwAgent.Win32.Windows;

namespace SwAgent.Smoke;

/// <summary>
/// A box Smoke raises in its own SolidWorks and answers itself (spike 1 step 5's harness, as Smoke
/// needs it): <c>SendMsgToUser2</c> blocks the calling client until the box is answered, so it is
/// called on a thread of Smoke's own, through its own binding; the box is answered with a posted
/// OK (no keyboard, no mouse, no focus change). Only ever a box Smoke raised in the SolidWorks it
/// started: a box SolidWorks raises itself is never answered (DESIGN.md §7.3), with one exception, in an instance
/// Smoke started and only while it starts: the second-session journal box (<see cref="SecondSessionJournalBox"/>),
/// which a second SolidWorks 2026 on the machine shows before its start-up completes; the pin and two-slots cases
/// need two (SPEC/02 §16).
/// </summary>
internal static partial class SmokeDialogs
{
    private const uint WmCommand = 0x0111;
    private const uint TdmClickButton = 0x0400 + 102; // WM_USER + 102: a task dialog's button
    private const int IdOk = 1;

    /// <summary>Shows an information box with OK in that SolidWorks and waits until it is answered. Call on an STA thread of its own.</summary>
    /// <param name="swPid">Smoke's own SolidWorks.</param>
    /// <param name="text">The box's text.</param>
    /// <returns>SolidWorks' answer (<c>swMessageBoxResult_e</c>).</returns>
    public static int Raise(int swPid, string text)
    {
        var app = RunningObjectTable.TryBind(swPid) as ISldWorks ?? throw new InvalidOperationException($"SolidWorks PID {swPid} is not in the Running Object Table.");
        try
        {
            return app.SendMsgToUser2(text, (int)swMessageBoxIcon_e.swMbInformation, (int)swMessageBoxBtn_e.swMbOk);
        }
        finally
        {
            Marshal.FinalReleaseComObject(app);
        }
    }

    /// <summary>
    /// Answers OK to the box: a task dialog (SolidWorks 2026's boxes, spike 1) is posted
    /// <c>TDM_CLICK_BUTTON(IDOK)</c>, and, if it is still there a moment later, a classic one
    /// <c>WM_COMMAND(IDOK)</c>. Waits for the window to go.
    /// </summary>
    /// <param name="hwnd">The box.</param>
    /// <param name="timeout">How long to wait for it to close.</param>
    /// <returns>Whether it closed.</returns>
    public static async Task<bool> PressOkAsync(nint hwnd, TimeSpan timeout)
    {
        PostMessage(hwnd, TdmClickButton, IdOk, 0);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var fallback = false;
        while (IsWindow(hwnd))
        {
            if (clock.Elapsed > timeout)
                return false;
            if (!fallback && clock.Elapsed > TimeSpan.FromSeconds(2))
            {
                PostMessage(hwnd, WmCommand, IdOk, 0);
                fallback = true;
            }
            await Task.Delay(50).ConfigureAwait(false);
        }
        return true;
    }

    /// <summary>
    /// SolidWorks 2026's box at the start of a second session on the machine: "A journal file could not be created.
    /// Auto recover will not work. Another session of SOLIDWORKS may already be running on this machine." with OK only.
    /// It holds the start-up of a second instance (<c>StartupProcessCompleted</c> stays false) until answered.
    /// </summary>
    public const string SecondSessionJournalBox = "A journal file could not be created.";

    /// <summary>
    /// The second-session journal box (<see cref="SecondSessionJournalBox"/>) when it is up in this SolidWorks, or null.
    /// Read with Win32 only: a shown top-level <c>#32770</c> of the process (its owner, the frame being made, is not shown
    /// yet, so the replay rule does not see it), its static text read with <c>WM_GETTEXT</c> under
    /// <c>SMTO_ABORTIFHUNG</c>, 100 ms.
    /// </summary>
    /// <param name="swPid">A SolidWorks Smoke started.</param>
    /// <returns>The box's handle, or 0.</returns>
    public static nint FindSecondSessionJournalBox(int swPid)
    {
        foreach (var box in Win32DialogDetector.Snapshot().Where(w => w.Pid == swPid && w.Visible && w.ClassName == "#32770"))
        {
            for (var child = FindWindowEx(box.Hwnd, 0, "Static", null); child != 0; child = FindWindowEx(box.Hwnd, child, "Static", null))
            {
                if (Text(child).StartsWith(SecondSessionJournalBox, StringComparison.Ordinal))
                    return box.Hwnd;
            }
        }
        return 0;
    }

    /// <summary>
    /// Presses a dialog's button by its caption: the dialog is posted <c>WM_COMMAND(BN_CLICKED)</c> from the button, with
    /// the button's own control id (the second-session journal box's OK is id 2, so <c>WM_COMMAND(IDOK)</c> does not
    /// close it). No keyboard, no mouse, no activation. Waits for the dialog to go.
    /// </summary>
    /// <param name="hwnd">The dialog.</param>
    /// <param name="caption">The button's caption, such as "OK".</param>
    /// <param name="timeout">How long to wait for it to close.</param>
    /// <returns>Whether it closed.</returns>
    public static async Task<bool> PressButtonAsync(nint hwnd, string caption, TimeSpan timeout)
    {
        var button = FindWindowEx(hwnd, 0, "Button", caption);
        if (button == 0)
            return false;
        PostMessage(hwnd, WmCommand, GetDlgCtrlID(button), button); // BN_CLICKED is 0: the high word stays 0
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (IsWindow(hwnd))
        {
            if (clock.Elapsed > timeout)
                return false;
            await Task.Delay(50).ConfigureAwait(false);
        }
        return true;
    }

    private static unsafe string Text(nint hwnd)
    {
        const int size = 1024;
        var buffer = stackalloc char[size];
        if (SendMessageTimeout(hwnd, WmGetText, size, (nint)buffer, SmtoAbortIfHung, 100, out var length) == 0)
            return "";
        return new string(buffer, 0, (int)Math.Clamp(length, 0, size - 1));
    }

    private const uint WmGetText = 0x000D;
    private const uint SmtoAbortIfHung = 0x0002;

    [LibraryImport("user32.dll", EntryPoint = "FindWindowExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindowEx(nint parent, nint childAfter, string? className, string? windowName);

    [LibraryImport("user32.dll")]
    private static partial int GetDlgCtrlID(nint hwnd);

    [LibraryImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    private static partial nint SendMessageTimeout(nint hwnd, uint message, nint wParam, nint lParam, uint flags, uint timeoutMs, out nint result);

    [LibraryImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessage(nint hwnd, uint message, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindow(nint hwnd);
}
