namespace SwAgent.Host.Documents;

/// <summary>
/// Documents the worker opened hidden and could not close, per hidden open (its journal entry id),
/// for the attached instance. They are the worker's own, never the user's: a later hidden open
/// tries to close them again first and does not count them among the documents that were open
/// before it, and their journal entries stay until they are closed, so a replay can close them.
/// STA thread only.
/// </summary>
internal sealed class LeftoverDocuments
{
    private readonly Dictionary<string, HashSet<string>> _byEntry = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _unpersistedExclusions = new(StringComparer.Ordinal);

    public void RememberExclusion(string entryId, string path)
    {
        if (!_unpersistedExclusions.TryGetValue(entryId, out var paths))
            _unpersistedExclusions.Add(entryId, paths = new(StringComparer.OrdinalIgnoreCase));
        paths.Add(path);
    }

    public IReadOnlyCollection<string> PendingExclusions(string entryId) =>
        _unpersistedExclusions.GetValueOrDefault(entryId) ?? [];

    public void ExclusionsSaved(string entryId) => _unpersistedExclusions.Remove(entryId);

    /// <summary>Whether there are any.</summary>
    public bool Any => _byEntry.Count > 0;

    /// <summary>Every leftover path.</summary>
    public IReadOnlySet<string> Paths =>
        new HashSet<string>(_byEntry.Values.SelectMany(p => p), StringComparer.OrdinalIgnoreCase);

    /// <summary>The hidden opens with leftovers, and their paths.</summary>
    public IReadOnlyList<(string EntryId, IReadOnlyCollection<string> Paths)> Entries =>
        [.. _byEntry.Select(e => (e.Key, (IReadOnlyCollection<string>)[.. e.Value]))];

    /// <summary>Records what one hidden open left open.</summary>
    /// <param name="entryId">The open's journal entry id.</param>
    /// <param name="paths">The documents it left open.</param>
    public void Add(string entryId, IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var set = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        if (set.Count > 0)
            _byEntry[entryId] = set;
    }

    /// <summary>Forgets every document one hidden open left (all of them are closed, or the entry is replayed).</summary>
    /// <param name="entryId">The open's journal entry id.</param>
    public void Remove(string entryId) => _byEntry.Remove(entryId);

    /// <summary>Forgets documents that are closed (or no longer the worker's); returns the entry ids left with none.</summary>
    /// <param name="entryId">The open's journal entry id.</param>
    /// <param name="paths">The documents to forget.</param>
    /// <returns>Whether the open has no leftovers any more.</returns>
    public bool Forget(string entryId, IEnumerable<string> paths)
    {
        if (!_byEntry.TryGetValue(entryId, out var set))
            return true;
        set.ExceptWith(paths);
        if (set.Count > 0)
            return false;
        _byEntry.Remove(entryId);
        return true;
    }
}
