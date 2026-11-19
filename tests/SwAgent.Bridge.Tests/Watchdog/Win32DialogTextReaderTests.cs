using System.Runtime.InteropServices;
using SwAgent.Bridge.Watchdog;
using Xunit;

namespace SwAgent.Bridge.Tests.Watchdog;

/// <summary>
/// The dialog reader's static-control path against real windows of this test process (standing in for a SolidWorks
/// box), created off screen and never activated; read on the thread that owns them, so <c>WM_GETTEXT</c> is answered.
/// </summary>
public sealed class Win32DialogTextReaderTests : IDisposable
{
    private const uint WsPopup = 0x80000000;
    private const uint WsChild = 0x40000000;
    private const uint WsVisible = 0x10000000;
    private const uint WsExToolWindow = 0x00000080;
    private const uint WsExNoActivate = 0x08000000;
    private readonly List<nint> _windows = [];

    [Fact]
    public void The_text_of_a_boxs_static_controls_is_read_in_order()
    {
        var box = Create("STATIC", "SOLIDWORKS (SwAgent test)", WsPopup | WsVisible, 0);
        Create("STATIC", "Rebuild errors occurred.", WsChild | WsVisible, box);
        Create("STATIC", "", WsChild | WsVisible, box); // an icon: no text
        Create("STATIC", "Continue?", WsChild | WsVisible, box);
        Create("STATIC", "A spare label", WsChild, box); // hidden: the user does not see it, so it is left out
        Create("BUTTON", "OK", WsChild | WsVisible, box); // not a static: left out

        Assert.Equal(["Rebuild errors occurred.", "Continue?"], Win32DialogTextReader.StaticTexts(box));
        Assert.Equal("Rebuild errors occurred.\nContinue?", new Win32DialogTextReader().Read(box));
    }

    [Fact]
    public void Ui_automation_names_are_trimmed_before_repeats_are_dropped()
    {
        Assert.Equal(["Rebuild errors occurred.", "Continue?"],
            Win32DialogTextReader.DistinctNames(["  Rebuild errors occurred.", "Rebuild errors occurred.  ", null, "   ", "Continue?", "\tContinue?\n"]));
    }

    [Fact]
    public void A_window_that_is_gone_has_no_static_text()
    {
        var box = Create("STATIC", "SwAgent test", WsPopup | WsVisible, 0);
        DestroyWindow(box);
        _windows.Remove(box);
        Assert.Empty(Win32DialogTextReader.StaticTexts(box));
    }

    public void Dispose()
    {
        foreach (var hwnd in Enumerable.Reverse(_windows))
            DestroyWindow(hwnd);
    }

    private nint Create(string className, string text, uint style, nint parent)
    {
        var hwnd = CreateWindowEx(parent == 0 ? WsExToolWindow | WsExNoActivate : 0, className, text, style, parent == 0 ? -32000 : 0, parent == 0 ? -32000 : 0, 10, 10, parent, 0, 0, 0);
        Assert.True(hwnd != 0, $"CreateWindowEx failed ({Marshal.GetLastPInvokeError()})");
        if (parent == 0)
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
#pragma warning restore SYSLIB1054
}
