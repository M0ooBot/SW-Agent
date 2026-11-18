using SwAgent.Core.Journal;

namespace SwAgent.Host.Documents;

/// <summary>
/// <c>DocumentVisible</c> defaults the worker set off and could not set back, per attached instance,
/// with their journal entries (still in the journal). The next hidden open sets them back first and,
/// for a type still outstanding, takes the value to restore from the entry, never from the live
/// setting, which is the worker's own "off". STA thread only.
/// </summary>
internal sealed class UnrestoredVisibility
{
    private readonly Dictionary<int, DocumentVisibleEntry> _byType = [];

    /// <summary>Whether there are any.</summary>
    public bool Any => _byType.Count > 0;

    /// <summary>The outstanding entries.</summary>
    public IReadOnlyList<DocumentVisibleEntry> Entries => [.. _byType.Values];

    /// <summary>The outstanding entry for a document type, or null.</summary>
    /// <param name="type">The <c>swDocumentTypes_e</c> value.</param>
    /// <returns>The entry, or null.</returns>
    public DocumentVisibleEntry? For(int type) => _byType.GetValueOrDefault(type);

    /// <summary>Records an entry whose value could not be set back.</summary>
    /// <param name="entry">The entry.</param>
    public void Add(DocumentVisibleEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        _byType[entry.Type] = entry;
    }

    /// <summary>Forgets an entry whose value is set back.</summary>
    /// <param name="entry">The entry.</param>
    public void Remove(DocumentVisibleEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (_byType.TryGetValue(entry.Type, out var known) && known.Id == entry.Id)
            _byType.Remove(entry.Type);
    }
}
