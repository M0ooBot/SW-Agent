using System.Text.Json;

namespace SwAgent.Core.Journal;

/// <summary>
/// Reads and writes <c>journal.json</c>. Only the attached worker writes it, always by writing a
/// temporary file, flushing it to disk, and replacing the journal with it, so a crash at any point
/// leaves either the old or the new journal (DESIGN.md §7.5).
/// </summary>
/// <param name="path">The journal file (<see cref="DataRoot.JournalPath"/>).</param>
public sealed class JournalStore(string path)
{
    /// <summary>The journal file.</summary>
    public string Path { get; } = path;

    private const int MaxReplaceAttempts = 8;
    private const int ReplaceRetryDelayMs = 50;
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;

    private string TempPath => Path + ".tmp";

    /// <summary>Reads the journal.</summary>
    /// <returns>The journal, or null when there is none.</returns>
    /// <exception cref="JournalCorruptException">The file exists but is not a valid journal of this schema version.</exception>
    public JournalDocument? Load()
    {
        byte[] bytes;
        try
        {
            // Share read, write and delete, so this read never stops another handle opening; Save
            // retries while any reader briefly holds the file (Windows refuses to replace an open file).
            using var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }

        JournalDocument? document;
        try
        {
            document = JsonSerializer.Deserialize(bytes, JournalJsonContext.Default.JournalDocument);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new JournalCorruptException($"'{Path}' is not a valid journal: {ex.Message}", ex);
        }

        if (document is null)
            throw new JournalCorruptException($"'{Path}' holds JSON null, not a journal.");
        if (document.Version != JournalDocument.CurrentVersion)
            throw new JournalCorruptException($"'{Path}' has journal version {document.Version}; this build reads version {JournalDocument.CurrentVersion}.");
        return document;
    }

    /// <summary>Writes the journal: temporary file, flush to disk, replace.</summary>
    /// <param name="document">The journal.</param>
    public void Save(JournalDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var directory = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var bytes = JsonSerializer.SerializeToUtf8Bytes(document, JournalJsonContext.Default.JournalDocument);
        using (var stream = new FileStream(TempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        ReplaceWithRetry();
    }

    // A scanner or indexer may hold the journal open for a moment without delete sharing; retry
    // the replace briefly (about 1.5 s in all) before giving up.
    private void ReplaceWithRetry()
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(TempPath, Path, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < MaxReplaceAttempts && IsTransientLock(ex))
            {
                Thread.Sleep(ReplaceRetryDelayMs * attempt);
            }
        }
    }

    private static bool IsTransientLock(Exception ex) =>
        ex is UnauthorizedAccessException
        || (ex is IOException && (ex.HResult & 0xFFFF) is ErrorSharingViolation or ErrorLockViolation);

    /// <summary>Removes the journal (nothing left to replay).</summary>
    public void Delete()
    {
        File.Delete(Path);
        File.Delete(TempPath);
    }
}

/// <summary>The journal file exists but cannot be read; the worker must not guess what it held.</summary>
public sealed class JournalCorruptException : IOException
{
    /// <summary>Creates the exception.</summary>
    public JournalCorruptException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    /// <param name="message">What was wrong.</param>
    public JournalCorruptException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and a cause.</summary>
    /// <param name="message">What was wrong.</param>
    /// <param name="innerException">The cause.</param>
    public JournalCorruptException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
