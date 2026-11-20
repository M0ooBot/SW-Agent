using System.ComponentModel;
using System.Runtime.InteropServices;
using static SwAgent.Win32.Files.FileObservationNative;

namespace SwAgent.Win32.Files;

/// <summary>The volume and file identifier of an existing ordinary path.</summary>
public readonly record struct FileObjectIdentity(ulong Volume, ulong Low, ulong High)
{
    /// <summary>Read the file identity without modifying the file or following a reparse point.</summary>
    public static FileObjectIdentity Read(string path) => Read(path, directory: false);

    /// <summary>Read an ordinary directory's identity without following a reparse point.</summary>
    public static FileObjectIdentity ReadDirectory(string path) => Read(path, directory: true);

    /// <summary>Reads the identity of a file held for a primary-data-only backup and rejects additional streams.</summary>
    public static FileObjectIdentity ReadSingleStream(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        RequireSingleDataStream(handle);
        return OutputIdentity(handle);
    }

    private static unsafe FileObjectIdentity Read(string path, bool directory)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (!Path.IsPathFullyQualified(path) || !char.IsAsciiLetter(path[0]) || path[1] != ':')
            throw new IOException("A fully qualified local file path is required.");
        using var handle = directory ? OpenOrdinaryDirectory(path) : OpenOrdinaryFile(path, reserveOplock: false);
        if (!GetFileInformationByHandleEx(handle, FileIdInfo, out var id, (uint)sizeof(FileId)))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        if (id == default)
            throw new IOException($"The file identity of '{path}' is unavailable.");
        return new(id.Volume, id.Low, id.High);
    }
}
