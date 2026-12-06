using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace SwAgent.Core;

/// <summary>
/// A whole file written as a temp file beside it and a move over the old one, so a reader sees the old file or the
/// new one, never half of one (<c>tools.json</c>, the start markers). The temp file never outlives a failed write.
/// </summary>
public static partial class AtomicFile
{
    private const uint DeleteAccess = 0x00010000;
    private const uint OpenExisting = 3;
    private const int FileRenameInfoEx = 22;
    private const uint ReplaceIfExists = 0x1;
    private const uint PosixSemantics = 0x2;
    private const int ErrorAccessDenied = 5;

    /// <summary>Writes the file atomically, creating its folder.</summary>
    public static void Write(string path, ReadOnlySpan<byte> bytes) => Write(path, bytes, flushToDisk: false);

    /// <summary>Writes or replaces the file atomically, creating its folder.</summary>
    public static void Write(string path, ReadOnlySpan<byte> bytes, bool flushToDisk) =>
        Write(path, bytes, flushToDisk, overwrite: true);

    /// <summary>Writes the file atomically, creating its folder.</summary>
    /// <param name="path">The file.</param>
    /// <param name="bytes">Its whole content.</param>
    /// <param name="flushToDisk">Flush the temporary file before replacing the original.</param>
    /// <param name="overwrite">Whether an already-existing destination can be replaced.</param>
    /// <exception cref="IOException">It could not be written.</exception>
    /// <exception cref="UnauthorizedAccessException">It could not be written.</exception>
    public static void Write(string path, ReadOnlySpan<byte> bytes, bool flushToDisk, bool overwrite) =>
        Write(path, bytes, flushToDisk, overwrite, allowSharedReplacement: false);

    /// <summary>Writes atomically even when a Windows reader holds the destination open with delete sharing.</summary>
    internal static void WriteAllowingSharedReplacement(string path, ReadOnlySpan<byte> bytes, bool flushToDisk = false) =>
        Write(path, bytes, flushToDisk, overwrite: true, allowSharedReplacement: true);

    private static void Write(string path, ReadOnlySpan<byte> bytes, bool flushToDisk, bool overwrite, bool allowSharedReplacement)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        if (Path.GetDirectoryName(full) is { Length: > 0 } directory)
            Directory.CreateDirectory(directory);
        var temp = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                if (flushToDisk)
                    stream.Flush(flushToDisk: true);
            }
            try
            {
                File.Move(temp, full, overwrite);
            }
            catch (UnauthorizedAccessException) when (allowSharedReplacement && OperatingSystem.IsWindows() && File.Exists(full))
            {
                // Windows may deny the overwrite move while a compatible reader has the destination open.
                RenameOverOpenFile(temp, full);
            }
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }

    [SupportedOSPlatform("windows")]
    private static unsafe void RenameOverOpenFile(string source, string destination)
    {
        using var handle = CreateFile(ExtendedPath(source), DeleteAccess, FileShare.ReadWrite | FileShare.Delete, 0, OpenExisting, 0, 0);
        if (handle.IsInvalid)
            throw RenameError(destination, Marshal.GetLastPInvokeError());

        // FILE_RENAME_INFO has an inline UTF-16 name starting before the structure's trailing padding.
        var name = ExtendedPath(destination);
        var nameOffset = Marshal.OffsetOf<RenameInfo>(nameof(RenameInfo.FileName)).ToInt32();
        var nameSize = checked(name.Length * sizeof(char));
        var buffer = new byte[checked(nameOffset + nameSize + sizeof(char))];
        var info = new RenameInfo
        {
            Flags = ReplaceIfExists | PosixSemantics,
            RootDirectory = 0,
            FileNameLength = (uint)nameSize,
            FileName = 0,
        };
        MemoryMarshal.Write(buffer, in info);
        name.AsSpan().CopyTo(MemoryMarshal.Cast<byte, char>(buffer.AsSpan(nameOffset)));
        fixed (byte* data = buffer)
        {
            if (!SetFileInformationByHandle(handle, FileRenameInfoEx, data, (uint)buffer.Length))
                throw RenameError(destination, Marshal.GetLastPInvokeError());
        }
    }

    private static string ExtendedPath(string path) => path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path
        : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..]
        : @"\\?\" + path;

    private static Exception RenameError(string destination, int code)
    {
        var error = new Win32Exception(code);
        var message = $"Could not replace '{destination}': {error.Message}";
        return code == ErrorAccessDenied ? new UnauthorizedAccessException(message, error) : new IOException(message, error);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RenameInfo
    {
        internal uint Flags;
        internal nint RootDirectory;
        internal uint FileNameLength;
        internal ushort FileName;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string fileName, uint desiredAccess, FileShare shareMode,
        nint securityAttributes, uint creationDisposition, uint flagsAndAttributes, nint templateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, byte* data, uint size);
}
