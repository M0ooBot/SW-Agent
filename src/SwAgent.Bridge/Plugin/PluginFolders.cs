using System.Globalization;
using System.IO;

namespace SwAgent.Bridge.Plugin;

/// <summary>
/// The plugin folders' ownership and their swap (SPEC/03 §13.1, §15; SPEC/01 §10). A folder SW-Agent
/// creates carries the marker file <see cref="MarkerFileName"/>, the one the dev install has always
/// written, so either may replace a folder the other made; a folder in the way without it is never
/// replaced or deleted. A side is swapped in by directory renames only: the old folder is renamed
/// aside, the new one renamed in, the old one deleted; when the rename in fails, the old folder is
/// put back, so the side is never half written. Every rename is retried (antivirus and the indexer
/// hold fresh files briefly).
/// </summary>
internal static class PluginFolders
{
    /// <summary>The ownership marker's file name (tools/lib/install.ps1's <c>$InstallMarkerName</c>).</summary>
    public const string MarkerFileName = ".sw-agent-dev-install";

    /// <summary>The marker's text. Only its presence counts.</summary>
    public const string MarkerText = "Created by SW-Agent (its plugin generator or tools/dev-install.ps1), which may replace or delete this folder.\n";

    /// <summary>How many times a failed rename is retried (SPEC/03 §13.1).</summary>
    public const int RenameRetries = 10;

    /// <summary>The wait between rename attempts (SPEC/03 §13.1).</summary>
    public static readonly TimeSpan RenameRetryDelay = TimeSpan.FromMilliseconds(500);

    /// <summary>Whether <paramref name="path"/> is a folder carrying the marker.</summary>
    /// <param name="path">The folder.</param>
    /// <returns>True when it is owned.</returns>
    public static bool IsOwned(string path) => File.Exists(Path.Combine(path, MarkerFileName));

    /// <summary>Throws when <paramref name="path"/> exists and is not an owned folder.</summary>
    /// <param name="path">The folder.</param>
    /// <exception cref="PluginFolderNotOwnedException">It exists without the marker.</exception>
    public static void AssertOwnedOrMissing(string path)
    {
        if ((Directory.Exists(path) || File.Exists(path)) && !IsOwned(path))
            throw new PluginFolderNotOwnedException(path);
    }

    /// <summary>A fresh, empty, owned folder (an owned leftover of the same name is deleted first).</summary>
    /// <param name="path">The folder.</param>
    /// <exception cref="PluginFolderNotOwnedException">It exists without the marker.</exception>
    public static void CreateOwned(string path)
    {
        AssertOwnedOrMissing(path);
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
        Directory.CreateDirectory(path);
        PluginText.WriteFile(Path.Combine(path, MarkerFileName), MarkerText);
    }

    /// <summary>
    /// Moves the finished folder <paramref name="staged"/> to <paramref name="target"/> by renames: the
    /// old target is renamed aside to <c>&lt;target&gt;.old-&lt;UTC time&gt;</c>, the staged folder renamed in, and
    /// the old one deleted (with any owned <c>.old-*</c> leftovers of earlier swaps; one still in use stays
    /// for a later swap). When the staged folder cannot be renamed in, the old one is put back and the
    /// rename's error is thrown; when the put-back fails too, the error says where the old folder is.
    /// The staged folder is left where it is on failure.
    /// </summary>
    /// <param name="staged">The new folder, owned.</param>
    /// <param name="target">The folder to replace; missing or owned.</param>
    /// <param name="retryDelay">The wait between rename attempts; <see cref="RenameRetryDelay"/> when null.</param>
    /// <exception cref="PluginFolderNotOwnedException">The target exists without the marker; nothing changed.</exception>
    /// <exception cref="IOException">A rename failed after its retries (see above for what was put back).</exception>
    /// <exception cref="UnauthorizedAccessException">A rename was refused after its retries.</exception>
    public static void Swap(string staged, string target, TimeSpan? retryDelay = null)
    {
        var delay = retryDelay ?? RenameRetryDelay;
        AssertOwnedOrMissing(target);
        string? aside = null;
        if (Directory.Exists(target))
        {
            aside = AsideName(target);
            Rename(target, aside, delay);
        }
        try
        {
            Rename(staged, target, delay);
        }
        catch (Exception original) when (aside is not null && original is IOException or UnauthorizedAccessException)
        {
            try
            {
                Rename(aside, target, delay);
            }
            catch (Exception putBack) when (putBack is IOException or UnauthorizedAccessException)
            {
                throw new IOException(
                    $"{original.Message} Putting the old folder back failed too ({putBack.Message}): it is at {aside}; rename it to {target}.", original);
            }
            throw;
        }
        RemoveOldCopies(target);
    }

    /// <summary>Deletes the owned leftovers <c>&lt;target&gt;.old-*</c> of earlier swaps; one that cannot be deleted yet stays.</summary>
    /// <param name="target">The swapped folder.</param>
    public static void RemoveOldCopies(string target)
    {
        var parent = Path.GetDirectoryName(target)!;
        if (!Directory.Exists(parent))
            return;
        foreach (var old in Directory.EnumerateDirectories(parent, Path.GetFileName(target) + ".old-*"))
        {
            if (!IsOwned(old))
                continue;
            try
            {
                Directory.Delete(old, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still in use (a file held open in it): a later swap deletes it.
            }
        }
    }

    /// <summary>Deletes an owned folder if it exists, ignoring a failure (a later run deletes it).</summary>
    /// <param name="path">The folder.</param>
    public static void TryDeleteOwned(string path)
    {
        if (!Directory.Exists(path) || !IsOwned(path))
            return;
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left for the next generation, which empties it first.
        }
    }

    /// <summary>
    /// Renames a folder, retrying a failure <see cref="RenameRetries"/> times, <paramref name="delay"/>
    /// apart. A missing source is not retried.
    /// </summary>
    private static void Rename(string from, string to, TimeSpan delay)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Move(from, to);
                return;
            }
            catch (Exception ex) when (attempt < RenameRetries && ex is IOException or UnauthorizedAccessException
                                       && ex is not DirectoryNotFoundException && Directory.Exists(from))
            {
                Thread.Sleep(delay);
            }
        }
    }

    private static string AsideName(string target)
    {
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
        var aside = $"{target}.old-{stamp}";
        for (var n = 2; Directory.Exists(aside) || File.Exists(aside); n++)
            aside = $"{target}.old-{stamp}-{n.ToString(CultureInfo.InvariantCulture)}";
        return aside;
    }
}
