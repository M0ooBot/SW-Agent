using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace SwAgent.Core.Paths;

/// <summary>
/// <see cref="IPathSystem"/> over the Windows API: <c>QueryDosDevice</c> for <c>subst</c> drives,
/// <c>WNetGetConnection</c> for mapped drives, <c>GetFinalPathNameByHandle</c> for final paths.
/// Drive mappings are per logon session: an elevated process sees its own.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class WindowsPathSystem : IPathSystem
{
    private const uint FileShareAll = 0x1 | 0x2 | 0x4;        // FILE_SHARE_READ | WRITE | DELETE
    private const uint OpenExisting = 3;                      // OPEN_EXISTING
    private const uint FileFlagBackupSemantics = 0x02000000;  // opens folders too
    private const uint FileNameNormalizedVolumeDos = 0;       // FILE_NAME_NORMALIZED | VOLUME_NAME_DOS
    private const uint ErrorConnectionUnavail = 1201;         // remembered but not connected
    private const uint ErrorMoreData = 234;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;

    /// <inheritdoc/>
    public unsafe string? GetSubstTarget(char driveLetter)
    {
        Span<char> buffer = stackalloc char[1024];
        uint length;
        fixed (char* p = buffer)
            length = QueryDosDevice($"{driveLetter}:", p, (uint)buffer.Length);
        if (length == 0)
            return null;

        // A multi-string; the first entry is the current mapping. A subst drive is "\??\C:\dir"
        // or "\??\UNC\server\share\dir"; a disk is "\Device\HarddiskVolumeN".
        var target = buffer[..(int)length].ToString();
        var end = target.IndexOf('\0', StringComparison.Ordinal);
        if (end >= 0)
            target = target[..end];
        if (!target.StartsWith(@"\??\", StringComparison.Ordinal))
            return null;
        var rest = target[4..];
        if (rest.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase))
            return @"\\" + rest[4..];
        return rest.Length >= 3 && rest[1] == ':' ? rest : null;
    }

    /// <inheritdoc/>
    public unsafe string? GetNetworkDriveTarget(char driveLetter)
    {
        var length = 512u;
        while (true)
        {
            var buffer = new char[length];
            uint result;
            fixed (char* p = buffer)
                result = WNetGetConnection($"{driveLetter}:", p, ref length);
            if (result == ErrorMoreData)
                continue;
            if (result != 0 && result != ErrorConnectionUnavail)
                return null;
            var name = new string(buffer).TrimEnd('\0');
            var end = name.IndexOf('\0', StringComparison.Ordinal);
            if (end >= 0)
                name = name[..end];
            return name.StartsWith(@"\\", StringComparison.Ordinal) ? name : null;
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Missing is reported only for ERROR_FILE_NOT_FOUND and ERROR_PATH_NOT_FOUND: the file system
    /// answered that the name does not exist. Every other failure (access denied, a share that does
    /// not exist or refused the connection, a device not ready) is an Error with its code, because
    /// nothing is known about what the path names.
    /// </remarks>
    public unsafe FinalPathProbe ProbeFinalPath(string windowsPath)
    {
        ArgumentNullException.ThrowIfNull(windowsPath);

        // The extended-length form skips the MAX_PATH limit and Win32 normalisation; the input is
        // already normalised (and may already be in that form).
        var extended = windowsPath.StartsWith(@"\\?\", StringComparison.Ordinal) ? windowsPath
            : windowsPath.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + windowsPath[2..]
            : @"\\?\" + windowsPath;

        using var handle = CreateFile(extended, 0, FileShareAll, 0, OpenExisting, FileFlagBackupSemantics, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            return error is ErrorFileNotFound or ErrorPathNotFound ? FinalPathProbe.Missing : FinalPathProbe.Error(error);
        }

        var size = 512u;
        while (true)
        {
            var buffer = new char[size];
            uint length;
            fixed (char* p = buffer)
                length = GetFinalPathNameByHandle(handle, p, size, FileNameNormalizedVolumeDos);
            if (length == 0)
                return FinalPathProbe.Error(Marshal.GetLastPInvokeError());
            if (length < size)
                return FinalPathProbe.Found(new string(buffer, 0, (int)length));
            size = length + 1;
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial uint QueryDosDevice(string deviceName, char* targetPath, uint max);

    [LibraryImport("mpr.dll", EntryPoint = "WNetGetConnectionW", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial uint WNetGetConnection(string localName, char* remoteName, ref uint length);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(
        string fileName, uint desiredAccess, uint shareMode, nint securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, nint templateFile);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static unsafe partial uint GetFinalPathNameByHandle(SafeFileHandle file, char* filePath, uint size, uint flags);
}
