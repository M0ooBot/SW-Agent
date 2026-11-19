using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace SwAgent.Host.Interop;

/// <summary>The Win32 and OLE entry points the worker uses. Nothing here touches SolidWorks by itself.</summary>
internal static partial class NativeMethods
{
    public const uint Infinite = 0xFFFFFFFF;
    public const uint WaitObject0 = 0;
    public const uint WaitFailed = 0xFFFFFFFF;

    /// <summary>QS_ALLINPUT: any message in the queue wakes the wait.</summary>
    public const uint QsAllInput = 0x04FF;

    /// <summary>MWMO_INPUTAVAILABLE: also wake for input already in the queue that an earlier peek saw but left.</summary>
    public const uint MwmoInputAvailable = 0x0004;

    public const uint PmRemove = 0x0001;
    public const uint WmQuit = 0x0012;

    [StructLayout(LayoutKind.Sequential)]
    public struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Msg
    {
        public nint Hwnd;
        public uint Message;
        public nint WParam;
        public nint LParam;
        public uint Time;
        public Point Pt;
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    public static unsafe partial uint MsgWaitForMultipleObjectsEx(uint count, nint* handles, uint milliseconds, uint wakeMask, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "PeekMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool PeekMessage(out Msg msg, nint hwnd, uint filterMin, uint filterMax, uint removeFlags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool TranslateMessage(in Msg msg);

    [LibraryImport("user32.dll", EntryPoint = "DispatchMessageW")]
    public static partial nint DispatchMessage(in Msg msg);

    /// <summary>WM_APP: the first message number free for an application's own use.</summary>
    public const uint WmApp = 0x8000;

    /// <summary>HWND_MESSAGE: the parent of a message-only window.</summary>
    public static readonly nint HwndMessage = -3;

    /// <summary>WNDCLASSEXW, with the class name as a pointer the caller keeps alive.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct WndClassEx
    {
        public uint Size;
        public uint Style;
        public nint WndProc;
        public int ClassExtra;
        public int WindowExtra;
        public nint Instance;
        public nint Icon;
        public nint Cursor;
        public nint Background;
        public nint MenuName;
        public nint ClassName;
        public nint SmallIcon;
    }

    [LibraryImport("user32.dll", EntryPoint = "RegisterClassExW", SetLastError = true)]
    public static partial ushort RegisterClassEx(in WndClassEx windowClass);

    [LibraryImport("user32.dll", EntryPoint = "UnregisterClassW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool UnregisterClass(nint className, nint instance);

    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", SetLastError = true)]
    public static partial nint CreateWindowEx(uint exStyle, nint className, nint windowName, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DestroyWindow(nint hwnd);

    [LibraryImport("user32.dll", EntryPoint = "DefWindowProcW")]
    public static partial nint DefWindowProc(nint hwnd, uint message, nint wParam, nint lParam);

    [LibraryImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool PostMessage(nint hwnd, uint message, nint wParam, nint lParam);

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW")]
    public static partial nint GetModuleHandle(nint moduleName);

    // The three below pass COM interfaces, which LibraryImport cannot marshal; they use the
    // built-in COM interop that the SolidWorks interop itself relies on.
#pragma warning disable SYSLIB1054 // Use LibraryImport: not possible for [ComImport] interface parameters.

    /// <summary>Registers <paramref name="filter"/> as the calling STA thread's OLE message filter; null unregisters.</summary>
    [DllImport("ole32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static extern int CoRegisterMessageFilter(IOleMessageFilter? filter, out IOleMessageFilter? previous);

    [DllImport("ole32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static extern int GetRunningObjectTable(uint reserved, out IRunningObjectTable table);

    [DllImport("ole32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static extern int CreateBindCtx(uint reserved, out IBindCtx context);
#pragma warning restore SYSLIB1054
}

/// <summary>
/// The classic OLE message filter (<c>IMessageFilter</c>, ole32). COM calls it on the STA thread
/// that registered it: <c>RetryRejectedCall</c> when the server rejects an outgoing call,
/// <c>MessagePending</c> when a window message arrives while an outgoing call waits. Named
/// <c>IOleMessageFilter</c> to keep it apart from WinForms' type of the same name.
/// </summary>
[ComImport]
[Guid("00000016-0000-0000-C000-000000000046")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IOleMessageFilter
{
    [PreserveSig]
    int HandleInComingCall(int callType, nint taskCaller, int tickCount, nint interfaceInfo);

    [PreserveSig]
    int RetryRejectedCall(nint taskCallee, int tickCount, int rejectType);

    [PreserveSig]
    int MessagePending(nint taskCallee, int tickCount, int pendingType);
}
