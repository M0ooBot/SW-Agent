using System.Runtime.InteropServices;

namespace SwAgent.Shim;

/// <summary>The Win32 and COM calls only the shim makes (SPEC/02 §10.3, §11.2). Source-generated (<c>LibraryImport</c>), blittable: Native AOT.</summary>
internal static partial class ShimNative
{
    public const uint CoinitMultithreaded = 0x0;
    public const uint ClsctxInprocServer = 0x1;
    public const uint RpcCAuthnLevelPktPrivacy = 6;
    public const uint RpcCImpLevelImpersonate = 3;
    public const uint EoacNone = 0;
    public const int RpcEChangedMode = unchecked((int)0x80010106);

    public const uint DetachedProcess = 0x00000008;
    public const uint CreateNoWindow = 0x08000000;
    public const uint CreateBreakawayFromJob = 0x01000000;
    public const int ErrorAccessDenied = 5;
    public const int ErrorFileNotFound = 2;
    public const int ErrorSemTimeout = 121;

    [StructLayout(LayoutKind.Sequential)]
    public struct StartupInfo
    {
        public int Cb;
        public nint Reserved;
        public nint Desktop;
        public nint Title;
        public int X;
        public int Y;
        public int XSize;
        public int YSize;
        public int XCountChars;
        public int YCountChars;
        public int FillAttribute;
        public uint Flags;
        public ushort ShowWindow;
        public ushort Reserved2Count;
        public nint Reserved2;
        public nint StdInput;
        public nint StdOutput;
        public nint StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ProcessInformation
    {
        public nint Process;
        public nint Thread;
        public int ProcessId;
        public int ThreadId;
    }

    [LibraryImport("ole32.dll")]
    public static partial int CoInitializeEx(nint reserved, uint coInit);

    [LibraryImport("ole32.dll")]
    public static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    public static partial int CoInitializeSecurity(
        nint securityDescriptor, int authServices, nint authServiceList, nint reserved1,
        uint authnLevel, uint impLevel, nint authList, uint capabilities, nint reserved3);

    [LibraryImport("ole32.dll")]
    public static partial int CoCreateInstance(in Guid clsid, nint outer, uint clsContext, in Guid iid, out nint ppv);

    /// <summary>The command line is a writable buffer CreateProcessW may modify, so it is passed as a pointer.</summary>
    [LibraryImport("kernel32.dll", EntryPoint = "CreateProcessW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CreateProcess(
        string? applicationName, nint commandLine, nint processAttributes, nint threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint creationFlags, nint environment, string? currentDirectory,
        in StartupInfo startupInfo, out ProcessInformation processInformation);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseHandle(nint handle);

    /// <summary>Waits for an instance of a named pipe; never connects to it (so the bridge never sees a session).</summary>
    [LibraryImport("kernel32.dll", EntryPoint = "WaitNamedPipeW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool WaitNamedPipe(string name, uint timeoutMilliseconds);

    public static string Hex(int hr) => $"0x{hr:X8}";
}
