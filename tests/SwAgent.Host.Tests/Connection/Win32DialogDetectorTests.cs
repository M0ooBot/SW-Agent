using System.Runtime.InteropServices;
using SwAgent.Host.Connection;
using Xunit;

namespace SwAgent.Host.Tests.Connection;

/// <summary>
/// The Win32 dialog check replay holds for (SPEC/01 §5.4, §6) against real windows of this test
/// process (standing in for SolidWorks), created off screen and never activated: a box over a
/// disabled frame, a hidden one, a modal box over a modeless pane, a minimized disabled frame; and
/// no hold for modeless windows. Read-only: the check only reads window state.
/// </summary>
public sealed class Win32DialogDetectorTests : IDisposable
{
    private const uint WsPopup = 0x80000000;
    private const uint WsVisible = 0x10000000;
    private const uint WsExToolWindow = 0x00000080;
    private const uint WsExNoActivate = 0x08000000;
    private const int SwHide = 0;
    private const int SwShowMinNoActive = 7;
    private const int SwShowNoActivate = 4;
    private readonly List<nint> _windows = [];
    private readonly Win32DialogDetector _detector = new();
    private readonly int _pid = Environment.ProcessId;

    [Fact]
    public void A_box_over_a_disabled_frame_holds_visible_or_not_and_a_modeless_one_does_not()
    {
        var frame = Create("SwAgent test frame", owner: 0);
        var dialog = Create("Save changes? (SwAgent test)", owner: frame);
        Assert.Null(_detector.FindModal(_pid)); // the frame still takes input: a modeless window

        EnableWindow(frame, false); // what a modal dialog, a message box or a task dialog does to its owner
        var found = _detector.FindModal(_pid);
        Assert.NotNull(found);
        Assert.Equal(dialog, found.Hwnd);
        Assert.Equal("Save changes? (SwAgent test)", found.Name);
        Assert.Contains("Save changes? (SwAgent test)", _detector.Describe(_pid), StringComparison.Ordinal);
        Assert.Null(_detector.FindModal(_pid + 1_000_000)); // another process's windows hold nothing

        ShowWindow(dialog, SwHide);
        Assert.Equal(dialog, _detector.FindModal(_pid)?.Hwnd); // hidden, but its owner is still disabled
    }

    [Fact]
    public void A_modal_box_over_a_modeless_pane_holds()
    {
        var frame = Create("SwAgent test frame", owner: 0);
        var pane = Create("SwAgent test pane", owner: frame);
        var dialog = Create("SwAgent test box over the pane", owner: pane);
        Assert.Null(_detector.FindModal(_pid));

        EnableWindow(pane, false); // the box disables its direct owner; the frame stays enabled
        Assert.Equal(dialog, _detector.FindModal(_pid)?.Hwnd);
    }

    [Fact]
    public void A_minimized_disabled_frame_holds()
    {
        var frame = Create("SwAgent test frame", owner: 0);
        ShowWindow(frame, SwShowMinNoActive);
        Assert.Null(_detector.FindModal(_pid));

        EnableWindow(frame, false);
        Assert.Equal(frame, _detector.FindModal(_pid)?.Hwnd);
        ShowWindow(frame, SwShowNoActivate);
    }

    public void Dispose()
    {
        foreach (var hwnd in Enumerable.Reverse(_windows))
            DestroyWindow(hwnd);
    }

    private nint Create(string title, nint owner)
    {
        var hwnd = CreateWindowEx(WsExToolWindow | WsExNoActivate, "STATIC", title, WsPopup | WsVisible, -32000, -32000, 1, 1, owner, 0, 0, 0);
        Assert.True(hwnd != 0, $"CreateWindowEx failed ({Marshal.GetLastPInvokeError()})");
        _windows.Add(hwnd);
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
