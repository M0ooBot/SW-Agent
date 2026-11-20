using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SwAgent.Win32.Files;

internal static partial class FileObservationNative
{
    private const uint ReadFileDataOrListDirectory = 1;
    private const uint DeleteAccess = 0x00010000;
    private const uint FileDirectoryFile = 1;
    private const uint FileSynchronousIoNonalert = 0x20;
    private const int FileRenameInformation = 10;
    private const int FileStandardInfo = 1;

    internal static unsafe void RequireDirectNtfs(string root)
    {
        Span<char> names = stackalloc char[1024];
        fixed (char* buffer = names)
        {
            var length = QueryDosDevice(root[..2], buffer, (uint)names.Length);
            if (length == 0 || !names[..(int)length].StartsWith(@"\Device\HarddiskVolume", StringComparison.OrdinalIgnoreCase))
                throw new IOException("The drive must map directly to a local disk volume.");
        }
        var drive = new DriveInfo(root);
        if (drive.DriveType != DriveType.Fixed || !drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
            throw new IOException("The drive must be a fixed, local NTFS volume.");
    }

    internal static SafeFileHandle PinOutputDirectory(string path) => OpenOutputPath(@"\??\" + path,
        root: 0, access: ReadAttributesAndSynchronize | ReadFileDataOrListDirectory,
        sharing: FileShare.ReadWrite, options: FileDirectoryFile);

    internal static SafeFileHandle OpenOutputRelative(SafeFileHandle directory, string leaf, bool pinFile)
    {
        var borrowed = false;
        try
        {
            directory.DangerousAddRef(ref borrowed);
            return OpenOutputPath(leaf, directory.DangerousGetHandle(),
                ReadAttributesAndSynchronize | (pinFile ? DeleteAccess | ReadFileDataOrListDirectory : 0),
                pinFile ? FileShare.Read : FileShare.ReadWrite | FileShare.Delete, FileNonDirectoryFile);
        }
        finally
        {
            if (borrowed)
                directory.DangerousRelease();
        }
    }

    private static unsafe SafeFileHandle OpenOutputPath(string path, nint root, uint access,
        FileShare sharing, uint options)
    {
        fixed (char* buffer = path)
        {
            var name = new UnicodeString
            {
                Length = checked((ushort)(path.Length * sizeof(char))),
                MaximumLength = checked((ushort)((path.Length + 1) * sizeof(char))),
                Buffer = buffer,
            };
            var attributes = new ObjectAttributes
            {
                Length = (uint)sizeof(ObjectAttributes),
                RootDirectory = root,
                Name = &name,
                Attributes = ObjCaseInsensitive | ObjDontReparse,
            };
            var status = NtCreateFile(out var handle, access, &attributes, out _, 0, 0,
                sharing, FileOpen, options | FileSynchronousIoNonalert, 0, 0);
            if (status == 0 && !handle.IsInvalid)
                return handle;
            handle.Dispose();
            throw new Win32Exception((int)RtlNtStatusToDosError(status));
        }
    }

    internal static unsafe FileObjectIdentity OutputIdentity(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandleEx(handle, FileIdInfo, out var id, (uint)sizeof(FileId)))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        if (id == default)
            throw new IOException("The pinned file identity is unavailable.");
        return new(id.Volume, id.Low, id.High);
    }

    internal static unsafe long OutputSize(SafeFileHandle handle)
    {
        if (!GetFileStandardInfo(handle, FileStandardInfo, out var info, (uint)sizeof(StandardInformation)))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        if (info.Directory != 0 || info.DeletePending != 0 || info.NumberOfLinks != 1)
            throw new IOException("Output publication requires one ordinary, singly linked file.");
        return info.EndOfFile;
    }

    internal static unsafe void RenameOutput(SafeFileHandle file, SafeFileHandle destination, string leaf)
    {
        var offset = Marshal.OffsetOf<RenameInformation>(nameof(RenameInformation.FirstCharacter)).ToInt32();
        var nameBytes = leaf.Length * sizeof(char);
        var size = sizeof(RenameInformation) + nameBytes;
        Span<byte> request = stackalloc byte[size];
        request.Clear(); // The first field is ReplaceIfExists. It must always be false.
        var borrowed = false;
        try
        {
            destination.DangerousAddRef(ref borrowed);
            fixed (byte* buffer = request)
            {
                var info = (RenameInformation*)buffer;
                info->RootDirectory = destination.DangerousGetHandle();
                info->FileNameLength = (uint)nameBytes;
                leaf.AsSpan().CopyTo(new Span<char>(buffer + offset, leaf.Length));
                var status = NtSetInformationFile(file, out _, buffer, (uint)size, FileRenameInformation);
                if (status != 0)
                    throw new Win32Exception((int)RtlNtStatusToDosError(status));
            }
        }
        finally
        {
            if (borrowed)
                destination.DangerousRelease();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StandardInformation
    {
        internal long AllocationSize;
        internal long EndOfFile;
        internal uint NumberOfLinks;
        internal byte DeletePending;
        internal byte Directory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RenameInformation
    {
        internal uint ReplaceIfExists;
        internal nint RootDirectory;
        internal uint FileNameLength;
        internal ushort FirstCharacter;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileStandardInfo(SafeFileHandle file, int informationClass,
        out StandardInformation info, uint size);

    [LibraryImport("ntdll.dll")]
    private static unsafe partial int NtSetInformationFile(SafeFileHandle file, out IoStatusBlock ioStatusBlock,
        void* info, uint size, int informationClass);
}
