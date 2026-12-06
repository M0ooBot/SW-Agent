using System.Globalization;
using SwAgent.Core;
using SwAgent.Core.Ipc;

namespace SwAgent.Host.Jobs;

/// <summary>
/// Retention of the unrestricted snippets' copy folders (DESIGN §5: <c>backups\&lt;changeId&gt;\</c> with <c>copies.json</c>). The copies are
/// best effort and every unsaved document is copied before each snippet, so they would grow without bound: before a new snippet
/// takes its copies, the folders beyond the newest <see cref="KeepNewest"/> are deleted, and older ones while the copies together
/// exceed <see cref="BudgetBytes"/>, never the newest <see cref="KeepAlways"/>. Folders of other routes are never touched.
/// </summary>
internal static class UnrestrictedCopyRetention
{
    internal const int KeepNewest = 20;
    internal const int KeepAlways = 3;
    internal const long BudgetBytes = 10L * 1024 * 1024 * 1024;

    /// <summary>Prunes the copy folders other than <paramref name="current"/>; a folder that cannot be deleted is reported.</summary>
    internal static void Prune(DataRoot data, string current, Action<JobFinding> report)
    {
        if (!Directory.Exists(data.BackupsDir))
            return;
        var folders = new List<(DirectoryInfo Folder, DateTime Written, long Bytes)>();
        foreach (var folder in new DirectoryInfo(data.BackupsDir).EnumerateDirectories())
        {
            var manifest = Path.Combine(folder.FullName, UnrestrictedCopies.FileName);
            if (string.Equals(folder.Name, current, StringComparison.OrdinalIgnoreCase) || !File.Exists(manifest))
                continue;
            folders.Add((folder, File.GetLastWriteTimeUtc(manifest), Bytes(folder)));
        }
        var kept = 0;
        long total = 0;
        foreach (var (folder, _, bytes) in folders.OrderByDescending(item => item.Written))
        {
            if (kept < KeepAlways || (kept < KeepNewest && total + bytes <= BudgetBytes))
            {
                kept++;
                total += bytes;
                continue;
            }
            try
            {
                folder.Delete(recursive: true);
                report(new("copiesPruned", folder.FullName, string.Create(CultureInfo.InvariantCulture,
                    $"Deleted an older unrestricted snippet's copies ({bytes / (1024 * 1024)} MB) under the retention of the newest {KeepNewest} and {BudgetBytes / (1024 * 1024 * 1024)} GB.")));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                report(new("copiesPruneFailed", folder.FullName, error.Message));
            }
        }
    }

    private static long Bytes(DirectoryInfo folder)
    {
        try { return folder.EnumerateFiles("*", SearchOption.AllDirectories).Sum(file => file.Length); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }
}
