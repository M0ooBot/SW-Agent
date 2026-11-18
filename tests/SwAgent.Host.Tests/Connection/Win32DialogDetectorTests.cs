using System.Runtime.InteropServices;
using SwAgent.Host.Connection;
using Xunit;

namespace SwAgent.Host.Tests.Connection;

/// <summary>
/// The Win32 dialog check replay holds for (SPEC/01 §5.4, §6): a visible window owned by a frame of
/// the process, while that frame is disabled, is a modal dialog; a modeless one (the frame still
/// takes input) or a hidden one is not. Checked with this test process's own windows, created off
/// screen and never activated.
/// </summary>
public sealed class Win32DialogDetectorTests
{
    private const uint WsPopup = 0x80000000;
    private const uint WsVisible = 0x10000000;
    private const uint WsExToolWindow = 0x00000080;
    private const uint WsExNoActivate = 0x08000000;
    private const int SwHide = 0;

    [Fact]
    public void A_visible_window_owned_by_a_disabled_frame_is_a_modal_dialog_and_no_other_is()
    {
        var detector = new Win32DialogDetector();
        var pid = Environment.ProcessId;
        var frame = Create("SwAgent test frame", owner: 0);
        var dialog = Create("Save changes? (SwAgent test)", owner: frame);
        try
        {
            Assert.Null(detector.FindModal(pid)); // the frame still takes input: a modeless window

            EnableWindow(frame, false); // what a modal dialog, a message box or a task dialog does to its owner
            var found = detector.FindModal(pid);
            Assert.NotNull(found);
            Assert.Equal(dialog, found.Hwnd);
            Assert.Equal("Save changes? (SwAgent test)", found.Name);
            Assert.Contains("Save changes? (SwAgent test)", detector.Describe(pid), StringComparison.Ordinal);
            Assert.Null(detector.FindModal(pid + 1_000_000)); // another process's windows only

            ShowWindow(dialog, SwHide);
            Assert.Null(detector.FindModal(pid)); // a hidden window is not up
        }
        finally
        {
            DestroyWindow(dialog);
            DestroyWindow(frame);
        }
    }

    private static nint Create(string title, nint owner)
    {
        var hwnd = CreateWindowEx(WsExToolWindow | WsExNoActivate, "STATIC", title, WsPopup | WsVisible, -32000, -32000, 1, 1, owner, 0, 0, 0);
        Assert.True(hwnd != 0, $"CreateWindowEx failed ({Marshal.GetLastPInvokeError()})");
        return hwnd;
    }

#pragma warning disable SYSLIB1054 // A test helper: built-in marshalling is enough here.
    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint CreateWindowEx(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint hwnd);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnableWindow(nint hwnd, [MarshalAs(UnmanagedType.Bool)] bool enable);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint hwnd, int command);
#pragma warning restore SYSLIB1054
}
