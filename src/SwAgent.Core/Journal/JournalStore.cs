using System.Text.Json;

namespace SwAgent.Core.Journal;

/// <summary>
/// Reads and writes <c>journal.json</c>. Only the attached worker writes it, always by writing a
/// temporary file, flushing it to disk, and replacing the journal with it, so a crash at any point
/// leaves either the old or the new journal (DESIGN.md §7.5).
/// </summary>
/// <param name="path">The journal file (<see cref="DataRoot.JournalPath(SlotId)"/>).</param>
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

        // The version first: an older or newer format is told apart from a damaged file.
        if (ReadVersion(bytes) is { } version && version != JournalDocument.CurrentVersion)
            throw new JournalVersionException(version, $"'{Path}' has journal version {version}; this build reads version {JournalDocument.CurrentVersion}.");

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
        if (document.Instances.SelectMany(instance => instance.Entries).OfType<ScopedHiddenOpenEntry>()
            .Any(entry => entry.Scope is null || entry.Scope.Count == 0))
            throw new JournalCorruptException($"'{Path}' holds a scoped hidden open without its scope.");
        return document;
    }

    /// <summary>Reads takeover exclusions saved independently when the main journal could not be replaced.</summary>
    public IReadOnlyList<string> HiddenOpenExclusions(string entryId)
    {
        var path = ExclusionPath(entryId);
        try { return File.ReadAllLines(path); }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
    }

    /// <summary>Writes independent exclusion evidence through a flushed atomic replacement.</summary>
    public void SaveHiddenOpenExclusions(string entryId, IEnumerable<string> paths)
    {
        var path = ExclusionPath(entryId);
        var temporary = path + ".tmp";
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            using (var writer = new StreamWriter(stream, leaveOpen: true))
            {
                foreach (var excluded in paths)
                    writer.WriteLine(excluded);
            }
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>Removes fallback exclusions after the primary journal has durably recorded them.</summary>
    public void ClearHiddenOpenExclusions(string entryId) => File.Delete(ExclusionPath(entryId));

    private string ExclusionPath(string entryId) => Path + ".exclude-" +
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(entryId)));

    // The top-level "version" number, or null when the bytes are not a JSON object that has one.
    private static int? ReadVersion(byte[] bytes)
    {
        try
        {
            using var json = JsonDocument.Parse(bytes);
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("version", out var version)
                && version.TryGetInt32(out var number)
                ? number
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Writes the journal: temporary file, flush to disk, replace.</summary>
    /// <param name="document">The journal.</param>
    /// <exception cref="IOException">The journal could not be written, for any reason (access denied included).</exception>
    public void Save(JournalDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(document, JournalJsonContext.Default.JournalDocument);
        try
        {
            var directory = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            using (var stream = new FileStream(TempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            ReplaceWithRetry();
        }
        catch (UnauthorizedAccessException ex)
        {
            // One failure type for callers: a journal that cannot be written is an IOException.
            throw new IOException($"'{Path}' could not be written: {ex.Message}", ex);
        }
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
public class JournalCorruptException : IOException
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

/// <summary>The journal file is in another schema version (an older build's, or a newer one's): readable by that build, not this one.</summary>
public sealed class JournalVersionException : JournalCorruptException
{
    /// <summary>Creates the exception.</summary>
    public JournalVersionException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    /// <param name="message">What was found.</param>
    public JournalVersionException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and a cause.</summary>
    /// <param name="message">What was found.</param>
    /// <param name="innerException">The cause.</param>
    public JournalVersionException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates the exception for a version.</summary>
    /// <param name="version">The version the file has.</param>
    /// <param name="message">What was found.</param>
    public JournalVersionException(int version, string message)
        : base(message)
    {
        Version = version;
    }

    /// <summary>The version the file has.</summary>
    public int Version { get; }
}
