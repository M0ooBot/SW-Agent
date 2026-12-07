using System.Runtime.InteropServices;

namespace SwAgent.Win32.Files;

/// <summary>
/// Reads a path's reparse tag from its directory entry (FindFirstFileW), without opening the file, so a cloud placeholder is not
/// downloaded by asking (SPEC/11 §6.7).
/// </summary>
public static partial class ReparseTags
{
    // winnt.h: IO_REPARSE_TAG_CLOUD is 0x9000001A, and IO_REPARSE_TAG_CLOUD_1 to _F set bits 12-15 (0x9000101A to 0x9000F01A).
    private const uint CloudTag = 0x9000001A;
    private const uint CloudMask = 0xFFFF0FFF;
    private const uint ReparsePointAttribute = 0x400;

    /// <summary>Whether a reparse tag is a cloud files tag (OneDrive and other cloud sync providers).</summary>
    /// <param name="tag">The tag.</param>
    /// <returns>True for IO_REPARSE_TAG_CLOUD and its sixteen variants.</returns>
    /// <remarks>A cloud files reparse point never redirects a name: the file is where its path says. Only its content may be remote.</remarks>
    public static bool IsCloud(uint tag) => (tag & CloudMask) == CloudTag;

    /// <summary>The reparse tag of a path's directory entry, or null when it is not a reparse point or cannot be read.</summary>
    /// <param name="path">A fully qualified path.</param>
    /// <returns>The tag.</returns>
    public static unsafe uint? Read(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        FindData data;
        var handle = FindFirstFileExW(path, 1 /* FindExInfoBasic */, &data, 0 /* FindExSearchNameMatch */, 0, 0);
        if (handle == -1)
            return null;
        FindClose(handle);
        return (data.Attributes & ReparsePointAttribute) != 0 ? data.Reserved0 : null;
    }

    // WIN32_FIND_DATAW, blittable.
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct FindData
    {
        public uint Attributes;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public uint SizeHigh;
        public uint SizeLow;
        public uint Reserved0;
        public uint Reserved1;
        public fixed char FileName[260];
        public fixed char AlternateFileName[14];
    }

    [LibraryImport("kernel32.dll", EntryPoint = "FindFirstFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial nint FindFirstFileExW(string fileName, int infoLevel, FindData* data, int searchOp, nint filter, int flags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FindClose(nint handle);
}
