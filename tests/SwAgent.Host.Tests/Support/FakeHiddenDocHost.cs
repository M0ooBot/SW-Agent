using SwAgent.Host.Documents;

namespace SwAgent.Host.Tests.Support;

/// <summary>A document in <see cref="FakeHiddenDocHost"/>.</summary>
internal sealed class FakeDoc(string path, string? title = null)
{
    public string Path { get; } = path;

    public string Title { get; } = title ?? System.IO.Path.GetFileName(path);

    /// <summary>Opened by the call; it will not close while the worker holds its wrapper.</summary>
    public bool HeldByWrapper { get; set; }

    /// <summary>Stays open while this other document is open (a reference held by its holder).</summary>
    public string? HeldBy { get; set; }

    /// <summary>Never closes.</summary>
    public bool Stuck { get; set; }

    /// <summary>Stays open until unreferenced wrappers are collected.</summary>
    public bool LeakedWrapper { get; set; }

    /// <summary>Answers to its title only, not its path.</summary>
    public bool TitleOnly { get; set; }

    public bool AnswersTo(string name) =>
        name.Equals(Title, StringComparison.OrdinalIgnoreCase) || (!TitleOnly && name.Equals(Path, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// A SolidWorks session for <see cref="HiddenDoc{TDoc}"/>: visibility defaults, an ordered list of
/// open documents, opens that drag references in, and closes that refuse the way SolidWorks does
/// (a document a client holds, a reference its holder still needs). Every call is recorded into
/// the shared event list.
/// </summary>
internal sealed class FakeHiddenDocHost(List<string> events) : IHiddenDocHost<FakeDoc>
{
    private readonly List<FakeDoc> _open = [];
    private bool _collected;

    public Dictionary<int, bool> Visible { get; } = new() { [1] = true, [2] = true, [3] = true };

    /// <summary>What opening a path drags in, in order.</summary>
    public Dictionary<string, List<FakeDoc>> Drags { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Paths whose open fails, with the load error.</summary>
    public Dictionary<string, int> OpenErrors { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The documents open now, in order.</summary>
    public IReadOnlyList<FakeDoc> Documents => _open;

    public void AddUserDocument(FakeDoc doc) => _open.Add(doc);

    public bool GetDocumentVisible(int type) => Visible[type];

    public void SetDocumentVisible(bool visible, int type)
    {
        events.Add($"setVisible {type} {visible}");
        Visible[type] = visible;
    }

    public IReadOnlyList<OpenDocument> OpenDocuments() => [.. _open.Select(d => new OpenDocument(d.Path, d.Title))];

    public FakeDoc? Open(string path, int type, out int errors, out int warnings)
    {
        events.Add($"open {System.IO.Path.GetFileName(path)}");
        warnings = 0;
        if (OpenErrors.TryGetValue(path, out errors))
            return null;
        var doc = new FakeDoc(path) { HeldByWrapper = true };
        _open.Add(doc);
        if (Drags.TryGetValue(path, out var dragged))
            _open.AddRange(dragged);
        return doc;
    }

    public string TitleOf(FakeDoc document) => document.Title;

    public void Release(FakeDoc document)
    {
        events.Add($"release {document.Title}");
        document.HeldByWrapper = false;
    }

    public void QuitDoc(string name)
    {
        events.Add($"quit {name}");
        var doc = _open.FirstOrDefault(d => d.AnswersTo(name));
        if (doc is null || doc.HeldByWrapper || doc.Stuck || (doc.LeakedWrapper && !_collected))
            return;
        if (doc.HeldBy is { } holder && _open.Exists(d => d.Path.Equals(holder, StringComparison.OrdinalIgnoreCase)))
            return;
        _open.Remove(doc);
    }

    public bool IsOpen(string path) => _open.Exists(d => d.Path.Equals(path, StringComparison.OrdinalIgnoreCase));

    public string LiveTitle(string path) => _open.FirstOrDefault(d => d.Path.Equals(path, StringComparison.OrdinalIgnoreCase))?.Title ?? string.Empty;

    public void CollectReleasedWrappers()
    {
        events.Add("collect");
        _collected = true;
    }
}
