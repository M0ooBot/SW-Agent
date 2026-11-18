using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Connection;

namespace SwAgent.Smoke;

/// <summary>
/// A box Smoke raises in its own SolidWorks and answers itself (spike 1 step 5's harness, as Smoke
/// needs it): <c>SendMsgToUser2</c> blocks the calling client until the box is answered, so it is
/// called on a thread of Smoke's own, through its own binding; the box is answered with a posted
/// OK (no keyboard, no mouse, no focus change). Only ever a box Smoke raised in the SolidWorks it
/// started: a box SolidWorks raises itself is never answered (DESIGN.md §7.3).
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

    [LibraryImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessage(nint hwnd, uint message, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindow(nint hwnd);
}
