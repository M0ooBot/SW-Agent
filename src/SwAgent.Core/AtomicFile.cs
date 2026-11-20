namespace SwAgent.Core;

/// <summary>
/// A whole file written as a temp file beside it and a move over the old one, so a reader sees the old file or the
/// new one, never half of one (<c>tools.json</c>, the start markers). The temp file never outlives a failed write.
/// </summary>
public static class AtomicFile
{
    /// <summary>Writes the file atomically, creating its folder.</summary>
    public static void Write(string path, ReadOnlySpan<byte> bytes) => Write(path, bytes, flushToDisk: false);

    /// <summary>Writes the file atomically, creating its folder.</summary>
    /// <param name="path">The file.</param>
    /// <param name="bytes">Its whole content.</param>
    /// <param name="flushToDisk">Flush the temporary file before replacing the original.</param>
    /// <exception cref="IOException">It could not be written.</exception>
    /// <exception cref="UnauthorizedAccessException">It could not be written.</exception>
    public static void Write(string path, ReadOnlySpan<byte> bytes, bool flushToDisk)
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
            File.Move(temp, full, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }
}
