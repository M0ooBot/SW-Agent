using System.Diagnostics;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;

namespace SwAgent.Spikes.Spike04;

/// <summary>One detection route's answer and what it cost.</summary>
internal sealed record RouteResult(string Route, double Ms, object? Value, string? Error);

/// <summary>What Win32 shows of the spike's SolidWorks, read without any call into it (works while COM is blocked).</summary>
internal sealed record WindowsView(double Ms, bool FrameEnabled, ForegroundInfo Foreground, IReadOnlyList<object> Windows, object? Gui);

/// <summary>
/// Every route the 2024 interop offers to tell that the user is busy (found by reflection over
/// SolidWorks.Interop.sldworks.dll, members whose names mention commands, sketches, PropertyManager pages, editing,
/// selection), each timed on its own. Runs on the session's STA; every pointer is released at the end of the poll.
/// </summary>
internal static class Probes
{
    /// <summary>One poll: every COM route, in a fixed order. A route that throws is recorded with its HRESULT.</summary>
    public static List<RouteResult> All(ISldWorks app)
    {
        using var com = new ComScope();
        var results = new List<RouteResult>
        {
            Time("ISldWorks.GetRunningCommandInfo", () =>
            {
                app.GetRunningCommandInfo(out int commandId, out string pmTitle, out bool isUiActive);
                return new { commandId, pmTitle, isUiActive };
            }),
            Time("ISldWorks.CommandInProgress", () => app.CommandInProgress),
        };
        ModelDoc2? doc = null;
        results.Add(Time("ISldWorks.ActiveDoc", () =>
        {
            doc = com.Add(app.ActiveDoc) as ModelDoc2;
            return doc?.GetTitle();
        }));
        if (doc is null) return results;

        results.Add(Time("ISketchManager.ActiveSketch", () => com.Add(com.Add(doc.SketchManager).ActiveSketch) is not null));
        results.Add(Time("IModelDoc2.GetActiveSketch2", () => com.Add(doc.GetActiveSketch2()) is not null));
        results.Add(Time("IModelDocExtension.GetActivePropertyManagerPage", () => com.Add(doc.Extension).GetActivePropertyManagerPage()));
        results.Add(Time("IModelDoc2.IsEditingSelf", () => doc.IsEditingSelf()));
        results.Add(Time("ISelectionMgr.GetSelectedObjectCount2", () => (com.Add(doc.SelectionManager) as SelectionMgr)?.GetSelectedObjectCount2(-1)));
        results.Add(Time("IModelViewManager tabs (PropertyManager showing?)", () =>
        {
            var views = com.Add(doc.ModelViewManager);
            int active = views.ActiveFeatureManagerTabIndex;
            int propertyManager = views.GetPropertyManagerTabIndex();
            return new { active, propertyManager, propertyManagerShowing = active == propertyManager };
        }));
        results.Add(Time("IModelDoc2.GetUpdateStamp + GetFeatureCount", () => new { stamp = doc.GetUpdateStamp(), features = doc.GetFeatureCount() }));
        // P4-7 (d): what only an assembly or a drawing can say. A part edited in context (Edit Component) is the
        // assembly's edit target; a drawing's active view is the one a sketch or a dimension goes into.
        if (doc is AssemblyDoc asm)
            results.Add(Time("IAssemblyDoc.GetEditTargetComponent", () => (com.Add(asm.GetEditTargetComponent()) as Component2)?.Name2));
        if (doc is DrawingDoc drawing)
            results.Add(Time("IDrawingDoc.ActiveDrawingView", () => (com.Add(drawing.ActiveDrawingView) as View)?.GetName2()));
        return results;
    }

    /// <summary>The Win32 view: is the frame enabled (a modal dialog disables it), which windows the process shows, who
    /// has the foreground. Read only; never changes anything.</summary>
    public static WindowsView Windows(int pid, long frameHwnd)
    {
        var clock = Stopwatch.StartNew();
        bool enabled = frameHwnd != 0 && Win32Windows.Describe(new IntPtr(frameHwnd)).Enabled;
        // Every visible top-level window of the process, owned ones included, with what P4-8 may narrow the owned-window
        // rule by: owner (the frame or not, and its class), style and extended style.
        var windows = Win32Windows.TopLevelOf(pid, visibleOnly: true)
            .Select(w => (object)new
            {
                w.Hwnd,
                w.Title,
                w.ClassName,
                w.Owner,
                OwnerIsFrame = w.Owner != 0 && w.Owner == frameHwnd,
                OwnerClass = w.Owner == 0 ? null : Win32Windows.ClassOf(new IntPtr(w.Owner)),
                w.Enabled,
                Style = Hex(NativeMethods.GetWindowLongPtr(new IntPtr(w.Hwnd), NativeMethods.GWL_STYLE)),
                ExStyle = Hex(NativeMethods.GetWindowLongPtr(new IntPtr(w.Hwnd), NativeMethods.GWL_EXSTYLE)),
                Size = $"{w.Width}x{w.Height}",
            })
            .ToList();
        var foreground = Win32Windows.Foreground();
        return new WindowsView(clock.Elapsed.TotalMilliseconds, enabled, foreground, windows, Gui(frameHwnd));
    }

    /// <summary>The frame's UI thread as Win32 sees it (no call into SolidWorks): in a menu (GUI_INMENUMODE 0x4,
    /// GUI_POPUPMENUMODE 0x10), moving or sizing (0x2), the window with the keyboard focus (an in-place edit box shows
    /// here), the mouse capture, the menu owner and the caret.</summary>
    private static object? Gui(long frameHwnd)
    {
        if (frameHwnd == 0) return null;
        uint thread = NativeMethods.GetWindowThreadProcessId(new IntPtr(frameHwnd), out _);
        var info = new NativeMethods.GUITHREADINFO { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.GUITHREADINFO>() };
        if (thread == 0 || !NativeMethods.GetGUIThreadInfo(thread, ref info)) return new { error = System.Runtime.InteropServices.Marshal.GetLastPInvokeError() };
        return new
        {
            Flags = $"0x{info.flags:X}",
            Active = Window(info.hwndActive),
            Focus = Window(info.hwndFocus),
            Capture = Window(info.hwndCapture),
            MenuOwner = Window(info.hwndMenuOwner),
            MoveSize = Window(info.hwndMoveSize),
            Caret = Window(info.hwndCaret),
        };
    }

    private static string? Window(IntPtr hwnd) =>
        hwnd == IntPtr.Zero ? null : $"{hwnd.ToInt64()} {Win32Windows.ClassOf(hwnd)} \"{Win32Windows.TitleOf(hwnd)}\"";

    private static string Hex(IntPtr value) => $"0x{value.ToInt64():X8}";

    private static RouteResult Time(string route, Func<object?> read)
    {
        var clock = Stopwatch.StartNew();
        try
        {
            object? value = read();
            return new RouteResult(route, Math.Round(clock.Elapsed.TotalMilliseconds, 3), value, null);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or InvalidComObjectException)
        {
            return new RouteResult(route, Math.Round(clock.Elapsed.TotalMilliseconds, 3), null, $"{ex.GetType().Name} 0x{ex.HResult:X8}: {ex.Message}");
        }
    }
}
