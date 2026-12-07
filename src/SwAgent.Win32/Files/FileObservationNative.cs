using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SwAgent.Win32.Files;

internal static partial class FileObservationNative
{
    internal const uint RequestOplock = 0x90240;
    internal const int IoPending = 997;
    internal const int Infinite = -1;
    private const uint FileOpen = 1;
    private const uint FileNonDirectoryFile = 0x40;
    private const uint FileOpenRequiringOplock = 0x00010000;
    private const uint ReadAttributesAndSynchronize = 0x00100080;
    private const uint ObjCaseInsensitive = 0x40;
    private const uint ObjDontReparse = 0x1000;
    internal const int FileIdInfo = 18;
    internal const int FileStatBasicByNameInfo = 3;
    internal const uint FileDeviceDisk = 7;
    internal const uint FileRemoteDevice = 0x10;
    internal const uint CacheRead = 1;
    internal const uint CacheReadAndHandle = 3;
    internal const uint OplockRequest = 1;

    [StructLayout(LayoutKind.Sequential)]
    internal struct OplockInput
    {
        internal ushort Version;
        internal ushort Length;
        internal uint Level;
        internal uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct OplockOutput
    {
        internal ushort Version;
        internal ushort Length;
        internal uint OriginalLevel;
        internal uint NewLevel;
        internal uint Flags;
        internal uint AccessMode;
        internal ushort ShareMode;
    }

    // FILE_ID_INFO, also the layout of the last three fields of FILE_STAT_BASIC_INFORMATION.
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct FileId(ulong Volume, ulong Low, ulong High);

    [StructLayout(LayoutKind.Sequential)]
    internal struct FileStat
    {
        internal long LegacyId;
        internal long Created;
        internal long Accessed;
        internal long Modified;
        internal long Changed;
        internal long AllocationSize;
        internal long Length;
        internal FileAttributes Attributes;
        internal uint ReparseTag;
        internal uint Links;
        internal uint DeviceType;
        internal uint DeviceCharacteristics;
        internal uint Reserved;
        internal FileId Identity;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    internal static unsafe partial uint QueryDosDevice(string drive, char* names, uint size);

    // FILE_OPEN_REQUIRING_OPLOCK covers the interval between opening the handle and issuing the
    // request. An ordinary open in that interval can make another process's replacement fail.
    internal static SafeFileHandle OpenForOplock(string path) => OpenOrdinaryFile(path, reserveOplock: true);

    internal static SafeFileHandle OpenOrdinaryFile(string path, bool reserveOplock) =>
        OpenOrdinaryPath(path, FileNonDirectoryFile | (reserveOplock ? FileOpenRequiringOplock : 0));

    internal static SafeFileHandle OpenOrdinaryDirectory(string path) => OpenOrdinaryPath(path, 0x00000001); // FILE_DIRECTORY_FILE

    private static unsafe SafeFileHandle OpenOrdinaryPath(string path, uint openOptions)
    {
        var ntPath = @"\??\" + path;
        fixed (char* buffer = ntPath)
        {
            var name = new UnicodeString
            {
                Length = checked((ushort)(ntPath.Length * sizeof(char))),
                MaximumLength = checked((ushort)((ntPath.Length + 1) * sizeof(char))),
                Buffer = buffer,
            };
            var attributes = new ObjectAttributes
            {
                Length = (uint)sizeof(ObjectAttributes),
                Name = &name,
                Attributes = ObjCaseInsensitive | ObjDontReparse,
            };
            var status = NtCreateFile(out var handle, ReadAttributesAndSynchronize, &attributes, out _,
                0, 0, FileShare.ReadWrite | FileShare.Delete, FileOpen,
                openOptions, 0, 0);
            if (status == 0 && !handle.IsInvalid)
                return handle;
            handle.Dispose();
            throw new Win32Exception((int)RtlNtStatusToDosError(status));
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct UnicodeString
    {
        internal ushort Length;
        internal ushort MaximumLength;
        internal char* Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ObjectAttributes
    {
        internal uint Length;
        internal nint RootDirectory;
        internal UnicodeString* Name;
        internal uint Attributes;
        internal nint SecurityDescriptor;
        internal nint SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        internal nint Status;
        internal nuint Information;
    }

    [LibraryImport("ntdll.dll")]
    private static unsafe partial int NtCreateFile(out SafeFileHandle handle, uint desiredAccess,
        ObjectAttributes* objectAttributes, out IoStatusBlock ioStatusBlock, nint allocationSize,
        uint fileAttributes, FileShare shareAccess, uint disposition, uint options, nint eaBuffer, uint eaLength);

    [LibraryImport("ntdll.dll")]
    private static partial uint RtlNtStatusToDosError(int status);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass,
        out FileId data, uint size);

    [LibraryImport("api-ms-win-core-file-l2-1-4.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static unsafe partial bool GetFileInformationByName(string path, int informationClass,
        FileStat* data, uint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial nint CreateIoCompletionPort(nint file, nint existingPort, nuint completionKey,
        uint concurrency);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetQueuedCompletionStatus(nint port, out uint bytes, out nuint key,
        out nint overlapped, int milliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool PostQueuedCompletionStatus(nint port, uint bytes, nuint key, nint overlapped);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool CloseHandle(nint handle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static unsafe partial bool DeviceIoControl(SafeFileHandle file, uint command, OplockInput* input,
        uint inputSize, OplockOutput* output, uint outputSize, nint bytes, NativeOverlapped* overlapped);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static unsafe partial bool CancelIoEx(SafeFileHandle file, NativeOverlapped* overlapped);
}
