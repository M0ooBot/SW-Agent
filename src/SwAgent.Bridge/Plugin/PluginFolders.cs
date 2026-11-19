using System.Globalization;
using System.IO;

namespace SwAgent.Bridge.Plugin;

/// <summary>
/// The plugin side folders' ownership and the file and folder operations of a generation (SPEC/03 §13.1,
/// §15; SPEC/01 §10). A side folder SW-Agent creates carries the marker file <see cref="MarkerFileName"/>,
/// the one the dev install has always written, so either may write into a side the other made; a side
/// in the way without it is never written to. The side folder itself is never renamed or deleted, so
/// its marker cannot be lost to a failed delete (C3a review R1): only generation folders inside it, and
/// the marketplace file, change.
/// </summary>
internal static class PluginFolders
{
    /// <summary>The ownership marker's file name (tools/lib/install.ps1's <c>$InstallMarkerName</c>).</summary>
    public const string MarkerFileName = ".sw-agent-dev-install";

    /// <summary>The marker's text. Only its presence counts.</summary>
    public const string MarkerText = "Created by SW-Agent (its plugin generator or tools/dev-install.ps1), which may replace or delete what is in this folder.\n";

    /// <summary>How many times a failed file replace is retried (SPEC/03 §13.1).</summary>
    public const int Retries = 10;

    /// <summary>The wait between attempts (SPEC/03 §13.1).</summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(500);

    /// <summary>Whether <paramref name="path"/> is a folder carrying the marker.</summary>
    /// <param name="path">The folder.</param>
    /// <returns>True when it is owned.</returns>
    public static bool IsOwned(string path) => File.Exists(Path.Combine(path, MarkerFileName));

    /// <summary>
    /// Makes sure <paramref name="path"/> is an owned folder: a missing one is created with the marker; an
    /// existing empty one is taken over (it holds nothing of anyone's, and is what a run stopped between
    /// creating the folder and writing the marker leaves).
    /// </summary>
    /// <param name="path">The folder.</param>
    /// <exception cref="PluginFolderNotOwnedException">It exists, is not empty and has no marker, or is a file.</exception>
    public static void EnsureOwned(string path)
    {
        if (IsOwned(path))
            return;
        if (File.Exists(path) || (Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any()))
            throw new PluginFolderNotOwnedException(path);
        Directory.CreateDirectory(path);
        // Written directly, not through a temporary name: only its presence counts, so a run stopped while
        // writing it leaves an owned folder, never one holding something else and no marker.
        PluginText.WriteFile(Path.Combine(path, MarkerFileName), MarkerText);
    }

    /// <summary>
    /// Deletes an owned folder with its marker last: everything else first, then the marker, then the
    /// folder. When something in it cannot be deleted (a file held open), the marker stays, so a later
    /// run still knows the folder as SW-Agent's and deletes it then. A folder without the marker is left alone.
    /// </summary>
    /// <param name="path">The folder.</param>
    /// <returns>True when it is gone (or was missing).</returns>
    public static bool TryDeleteOwned(string path)
    {
        if (!Directory.Exists(path))
            return true;
        if (!IsOwned(path))
            return false;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(path))
                Directory.Delete(dir, recursive: true);
            foreach (var file in Directory.EnumerateFiles(path).Where(f => !string.Equals(Path.GetFileName(f), MarkerFileName, StringComparison.OrdinalIgnoreCase)))
                File.Delete(file);
            File.Delete(Path.Combine(path, MarkerFileName));
            Directory.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Writes <paramref name="path"/> whole or not at all: the text goes to <c>&lt;path&gt;.new</c>, which then
    /// replaces the file in one rename (MoveFileEx with replace-existing). A replace refused because a
    /// reader holds the file is retried <see cref="Retries"/> times, <paramref name="retryDelay"/> apart.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="text">Its new text, written as UTF-8 without a byte-order mark with LF line ends.</param>
    /// <param name="retryDelay">The wait between attempts.</param>
    /// <exception cref="IOException">The file could not be replaced; it is as it was.</exception>
    /// <exception cref="UnauthorizedAccessException">The file could not be replaced; it is as it was.</exception>
    public static void ReplaceFile(string path, string text, TimeSpan retryDelay)
    {
        var incoming = path + ".new";
        PluginText.WriteFile(incoming, text);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(incoming, path, overwrite: true);
                    return;
                }
                catch (Exception ex) when (attempt < Retries && ex is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(retryDelay);
                }
            }
        }
        catch
        {
            TryDeleteFile(incoming);
            throw;
        }
    }

    /// <summary>
    /// Deletes a folder SW-Agent made inside an owned side, unless it is in use: it is first renamed to
    /// <c>&lt;name&gt;.deleting</c>, which fails, changing nothing, while any handle below it is open (a session
    /// reading it); the renamed folder is then deleted, and one that cannot be deleted whole stays for
    /// <see cref="SweepDeleting"/>.
    /// </summary>
    /// <param name="path">The folder.</param>
    /// <returns>True when it is gone or renamed out of the way; false when it is in use.</returns>
    public static bool TryRemove(string path)
    {
        if (!Directory.Exists(path))
            return true;
        var doomed = path + ".deleting";
        for (var n = 2; Directory.Exists(doomed) || File.Exists(doomed); n++)
            doomed = $"{path}.{n.ToString(CultureInfo.InvariantCulture)}.deleting";
        try
        {
            Directory.Move(path, doomed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        TryDelete(doomed);
        return true;
    }

    /// <summary>Deletes the <c>*.deleting</c> folders an earlier <see cref="TryRemove"/> could not finish.</summary>
    /// <param name="sideDir">The owned side folder.</param>
    public static void SweepDeleting(string sideDir)
    {
        foreach (var doomed in Directory.EnumerateDirectories(sideDir, "*.deleting"))
            TryDelete(doomed);
    }

    private static void TryDelete(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Still held: the next generation sweeps it.
        }
    }

    private static void TryDeleteFile(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A stray .new file: written over by the next replace.
        }
    }
}
