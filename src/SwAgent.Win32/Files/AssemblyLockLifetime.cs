using System.ComponentModel;
using Microsoft.Win32.SafeHandles;
using static SwAgent.Win32.Files.FileObservationNative;

namespace SwAgent.Win32.Files;

/// <summary>Holds the identity of the native SolidWorks assembly lock without denying writes or deletion.</summary>
public sealed class AssemblyLockLifetime : IDisposable
{
    private readonly string _path;
    private readonly SafeFileHandle _handle;

    private AssemblyLockLifetime(string path, SafeFileHandle handle, FileObjectIdentity identity)
    {
        _path = path;
        _handle = handle;
        Identity = identity;
    }

    /// <summary>The identity of the lock file at capture.</summary>
    public FileObjectIdentity Identity { get; }

    /// <summary>Captures an ordinary singly linked lock on fixed local NTFS.</summary>
    public static AssemblyLockLifetime Pin(string documentPath)
    {
        if (!Path.IsPathFullyQualified(documentPath) || !Path.GetExtension(documentPath).Equals(".SLDASM", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Assembly lock capture requires a saved native assembly.");
        var normalized = Path.GetFullPath(documentPath);
        RequireDirectNtfs(Path.GetPathRoot(normalized)!);
        var path = Path.Combine(Path.GetDirectoryName(normalized)!, "~$" + Path.GetFileName(normalized));
        var handle = OpenOrdinaryFile(path, reserveOplock: false);
        try
        {
            _ = OutputSize(handle);
            return new(path, handle, OutputIdentity(handle));
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>Checks the same native object remains present by its original name.</summary>
    public bool IsCurrent()
    {
        if (_handle.IsClosed) return false;
        try
        {
            using var current = OpenOrdinaryFile(_path, reserveOplock: false);
            _ = OutputSize(current);
            return OutputIdentity(current) == Identity && OutputIdentity(_handle) == Identity;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or ObjectDisposedException)
        {
            return false;
        }
    }

    /// <inheritdoc/>
    public void Dispose() => _handle.Dispose();
}
