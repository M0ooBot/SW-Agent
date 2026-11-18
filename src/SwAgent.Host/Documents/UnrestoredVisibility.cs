using SwAgent.Core.Journal;

namespace SwAgent.Host.Documents;

/// <summary>
/// <c>DocumentVisible</c> defaults set off and not set back, per attached instance, with their journal
/// entries (still in the journal): the worker's own, and those an earlier worker left for the same
/// instance (seeded from the journal when the instance's state is made). The next hidden open sets
/// them back first and, for a type still outstanding, takes the value to restore from the entry,
/// never from the live setting, which is the worker's own "off". STA thread only.
/// </summary>
internal sealed class UnrestoredVisibility
{
    private readonly Dictionary<int, List<DocumentVisibleEntry>> _byType = [];

    /// <summary>Whether there are any.</summary>
    public bool Any => _byType.Count > 0;

    /// <summary>The outstanding entries, one per type (the first recorded).</summary>
    public IReadOnlyList<DocumentVisibleEntry> Entries => [.. _byType.Values.Select(l => l[0])];

    /// <summary>The outstanding entry for a document type (the first recorded), or null.</summary>
    /// <param name="type">The <c>swDocumentTypes_e</c> value.</param>
    /// <returns>The entry, or null.</returns>
    public DocumentVisibleEntry? For(int type) => _byType.TryGetValue(type, out var list) ? list[0] : null;

    /// <summary>Records an entry whose value is not set back.</summary>
    /// <param name="entry">The entry.</param>
    public void Add(DocumentVisibleEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!_byType.TryGetValue(entry.Type, out var list))
            _byType[entry.Type] = list = [];
        if (!list.Exists(e => e.Id == entry.Id))
            list.Add(entry);
    }

    /// <summary>Forgets a type whose value is set back.</summary>
    /// <param name="entry">An entry of that type.</param>
    /// <returns>Every entry that was outstanding for the type, so all of them can leave the journal.</returns>
    public IReadOnlyList<DocumentVisibleEntry> Remove(DocumentVisibleEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return _byType.Remove(entry.Type, out var list) ? list : [];
    }
}
