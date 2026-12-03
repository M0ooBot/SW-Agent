using System.Diagnostics;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Bridge.Watchdog;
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
    /// Revalidates the fixture and posts OK to its native button, or to the task dialog's OK
    /// command when its controls are drawn by DirectUI. Waits for the window to go.
    /// </summary>
    /// <param name="swPid">The PID Smoke started.</param>
    /// <param name="dialog">The candidate fixture box.</param>
    /// <param name="text">The exact fixture message.</param>
    /// <param name="timeout">How long to wait for it to close.</param>
    /// <param name="requireOpen">Require the exact fixture to be open when posting OK.</param>
    /// <returns>Whether it closed.</returns>
    public static async Task<bool> PressOkAsync(int swPid, SolidWorksDialog dialog, string text, TimeSpan timeout, bool requireOpen = false)
    {
        var hwnd = dialog.Hwnd;
        if (await ReadFixtureAsync(swPid, hwnd, text).ConfigureAwait(false) != dialog)
            return !requireOpen && !IsWindow(hwnd);
        var buttons = VisibleNativeButtons(hwnd);
        var posted = buttons switch
        {
            [var button] => PostNativeOk(swPid, hwnd, button),
            [] when FindWindowEx(hwnd, 0, "DirectUIHWND", null) is var directUi && directUi != 0 && IsWindowVisible(directUi)
                => IsCandidate(swPid, hwnd) && PostMessage(hwnd, TdmClickButton, IdOk, 0),
            _ => false,
        };
        return posted && await WaitUntilClosedAsync(hwnd, timeout).ConfigureAwait(false);
    }

    public static async Task<SolidWorksDialog?> WaitForFixtureAsync(int swPid, string text, Task? call = null, TimeSpan? timeout = null)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < (timeout ?? TimeSpan.FromSeconds(30)))
        {
            // The production detector may report other windows that block recovery. Only a
            // dialog owned by this process with the complete fixture message can be answered.
            foreach (var window in Win32DialogDetector.Snapshot().Where(w => IsFixtureCandidate(w, swPid)))
            {
                if (await ReadFixtureAsync(swPid, window.Hwnd, text).ConfigureAwait(false) is { } dialog)
                    return dialog;
            }
            if (call?.IsCompleted == true)
                break;
            await Task.Delay(100).ConfigureAwait(false);
        }
        return null;
    }

    private static bool IsFixtureCandidate(TopWindow window, int swPid) =>
        window.Pid == swPid && window.Owner != 0 && window.Visible && window.ClassName == "#32770";

    private static bool IsCandidate(int swPid, nint hwnd) =>
        Win32DialogDetector.Snapshot().Any(w => w.Hwnd == hwnd && IsFixtureCandidate(w, swPid));

    private static async Task<SolidWorksDialog?> ReadFixtureAsync(int swPid, nint hwnd, string text)
    {
        if (!IsCandidate(swPid, hwnd) || Text(hwnd) is not { Length: > 0 } title)
            return null;

        // UI Automation uses a background MTA thread. An unresponsive provider leaves the
        // dialog unanswered.
        string? shown;
        try
        {
            shown = await Task.Run(() => new Win32DialogTextReader().Read(hwnd))
                .WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
        return string.Equals(shown, text, StringComparison.Ordinal) &&
            string.Equals(Text(hwnd), title, StringComparison.Ordinal) && IsCandidate(swPid, hwnd)
            ? new SolidWorksDialog(hwnd, "#32770", title) : null;
    }

    /// <summary>
    /// SolidWorks 2026's box at the start of a second session on the machine: "A journal file could not be created.
    /// Auto recover will not work. Another session of SOLIDWORKS may already be running on this machine." with OK only.
    /// It holds the start-up of a second instance (<c>StartupProcessCompleted</c> stays false) until answered.
    /// </summary>
    public const string SecondSessionJournalBox = "A journal file could not be created. Auto recover will not work. Another session of SOLIDWORKS may already be running on this machine.";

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
        return Win32DialogDetector.Snapshot()
            .FirstOrDefault(w => IsFixtureCandidate(w, swPid) && JournalOkButton(swPid, w.Hwnd) != 0).Hwnd;
    }

    public static async Task<bool> PressSecondSessionJournalOkAsync(int swPid, nint hwnd, TimeSpan timeout)
    {
        var button = JournalOkButton(swPid, hwnd);
        return button != 0 && PostNativeOk(swPid, hwnd, button) &&
            await WaitUntilClosedAsync(hwnd, timeout).ConfigureAwait(false);
    }

    private static nint JournalOkButton(int swPid, nint hwnd)
    {
        if (!IsCandidate(swPid, hwnd))
            return 0;
        var texts = string.Join(' ', Win32DialogTextReader.StaticTexts(hwnd));
        var message = string.Join(' ', texts.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return string.Equals(message, SecondSessionJournalBox, StringComparison.Ordinal) &&
            VisibleNativeButtons(hwnd) is [var button] && string.Equals(Text(button), "OK", StringComparison.Ordinal)
            ? button : 0;
    }

    private static List<nint> VisibleNativeButtons(nint hwnd)
    {
        var buttons = new List<nint>();
        for (var button = FindWindowEx(hwnd, 0, "Button", null); button != 0; button = FindWindowEx(hwnd, button, "Button", null))
        {
            if (IsWindowVisible(button))
                buttons.Add(button);
        }
        return buttons;
    }

    private static bool PostNativeOk(int swPid, nint hwnd, nint button)
    {
        var id = GetDlgCtrlID(button);
        return id > 0 && string.Equals(Text(button), "OK", StringComparison.Ordinal)
            && VisibleNativeButtons(hwnd) is [var current] && current == button && IsCandidate(swPid, hwnd)
            && PostMessage(hwnd, WmCommand, id, button); // BN_CLICKED is 0: the high word stays 0
    }

    private static async Task<bool> WaitUntilClosedAsync(nint hwnd, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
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

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowVisible(nint hwnd);
}
