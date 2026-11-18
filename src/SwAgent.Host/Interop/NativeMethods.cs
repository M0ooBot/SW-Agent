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

    /// <summary>GW_OWNER: the window's owner.</summary>
    public const uint GwOwner = 4;

    /// <summary>GA_ROOTOWNER: the root of the parent and owner chain.</summary>
    public const uint GaRootOwner = 3;

    /// <summary>Calls <paramref name="callback"/> for every top-level window; returning 0 stops the walk.</summary>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool EnumWindows(delegate* unmanaged<nint, nint, int> callback, nint state);

    [LibraryImport("user32.dll")]
    public static partial uint GetWindowThreadProcessId(nint hwnd, out uint processId);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsWindowVisible(nint hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsWindowEnabled(nint hwnd);

    [LibraryImport("user32.dll")]
    public static partial nint GetWindow(nint hwnd, uint command);

    [LibraryImport("user32.dll")]
    public static partial nint GetAncestor(nint hwnd, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsIconic(nint hwnd);

    /// <summary>Reads the caption Windows keeps for any window, without sending it a message (so a hung window, or this process's own blocked STA thread, cannot hang the caller).</summary>
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int InternalGetWindowText(nint hwnd, [Out] char[] text, int maxCount);

    [LibraryImport("user32.dll", EntryPoint = "GetClassNameW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int GetClassName(nint hwnd, [Out] char[] className, int maxCount);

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
