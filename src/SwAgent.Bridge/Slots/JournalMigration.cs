using System.Globalization;
using System.IO;
using SwAgent.Core;
using SwAgent.Core.Journal;

namespace SwAgent.Bridge.Slots;

/// <summary>
/// The one-time move of Phase A's journal (SPEC/02 §7.1): at bridge start, before any worker starts,
/// <c>&lt;data root&gt;\journal.json</c> is merged into <c>journal\user.json</c> (entries are kept per instance, so the
/// merge is a union; an instance in both keeps both entry lists, the old file's first), <c>journal\user.json</c> is
/// written, and <c>journal.json</c> is renamed <c>journal.json.migrated</c> (logged <c>journal.migrated</c>). A merge
/// interrupted before the rename is done again at the next start without doubling entries (an entry id already
/// there is not added twice). Nothing else reads the old name.
/// </summary>
internal static class JournalMigration
{
    /// <summary>The suffix the old file gets once merged.</summary>
    public const string MigratedSuffix = ".migrated";

    /// <summary>Merges and renames the old journal, when there is one; a failure is logged and leaves both files as they were.</summary>
    /// <param name="dataRoot">The data root.</param>
    /// <param name="log">The bridge log.</param>
    /// <returns>True when a journal was migrated.</returns>
    public static bool Run(DataRoot dataRoot, IBridgeLog log)
    {
        ArgumentNullException.ThrowIfNull(dataRoot);
        ArgumentNullException.ThrowIfNull(log);
        var legacy = dataRoot.LegacyJournalPath;
        if (!File.Exists(legacy))
            return false;
        var target = new JournalStore(dataRoot.JournalPath(SlotId.User));
        try
        {
            var old = new JournalStore(legacy).Load();
            var current = target.Load();
            var merged = Merge(old, current);
            target.Save(merged);
            File.Move(legacy, legacy + MigratedSuffix, overwrite: true);
            log.Event("journal.migrated", string.Create(CultureInfo.InvariantCulture,
                $"{legacy} merged into {target.Path} ({old?.Instances.Sum(i => i.Entries.Count) ?? 0} entries from the old file, {merged.Instances.Sum(i => i.Entries.Count)} in all); the old file is now {Path.GetFileName(legacy)}{MigratedSuffix}"));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // JournalCorruptException is an IOException: an old file this build cannot read stays for the user.
            log.Event("journal.migrateFailed", $"{legacy}: {ex.Message}; left as it is (tried again at the next start)");
            return false;
        }
    }

    /// <summary>The union of two journals: per instance (process id and start time), the old entries first, an entry id once.</summary>
    /// <param name="old">Phase A's journal, or null.</param>
    /// <param name="current">The user slot's journal, or null.</param>
    /// <returns>The merged journal.</returns>
    public static JournalDocument Merge(JournalDocument? old, JournalDocument? current)
    {
        var instances = new List<JournalInstance>();
        foreach (var section in (old?.Instances ?? []).Concat(current?.Instances ?? []))
        {
            var index = instances.FindIndex(i => i.IsFor(section.SwPid, section.SwStart));
            if (index < 0)
            {
                instances.Add(section with { Entries = [.. section.Entries.DistinctBy(e => e.Id)] });
                continue;
            }
            var known = instances[index];
            var ids = known.Entries.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
            instances[index] = known with
            {
                Entries = [.. known.Entries, .. section.Entries.Where(e => ids.Add(e.Id))],
                SwMajor = section.SwMajor ?? known.SwMajor,
            };
        }
        return new JournalDocument(JournalDocument.CurrentVersion, instances);
    }
}
