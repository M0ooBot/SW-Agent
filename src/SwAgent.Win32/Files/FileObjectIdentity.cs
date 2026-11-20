using System.ComponentModel;
using System.Runtime.InteropServices;
using static SwAgent.Win32.Files.FileObservationNative;

namespace SwAgent.Win32.Files;

/// <summary>The volume and file identifier of an existing ordinary path.</summary>
public readonly record struct FileObjectIdentity(ulong Volume, ulong Low, ulong High)
{
    /// <summary>Read the file identity without modifying the file or following a reparse point.</summary>
    public static unsafe FileObjectIdentity Read(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (!Path.IsPathFullyQualified(path) || !char.IsAsciiLetter(path[0]) || path[1] != ':')
            throw new IOException("A fully qualified local file path is required.");
        using var handle = OpenOrdinaryFile(path, reserveOplock: false);
        if (!GetFileInformationByHandleEx(handle, FileIdInfo, out var id, (uint)sizeof(FileId)))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        if (id == default)
            throw new IOException($"The file identity of '{path}' is unavailable.");
        return new(id.Volume, id.Low, id.High);
    }
}
