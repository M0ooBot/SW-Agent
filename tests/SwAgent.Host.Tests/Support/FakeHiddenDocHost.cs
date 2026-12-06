using SwAgent.Core.Ipc;
using SwAgent.Host.Documents;

namespace SwAgent.Host.Tests.Support;

/// <summary>A document in <see cref="FakeHiddenDocHost"/>.</summary>
internal sealed class FakeDoc(string path, string? title = null)
{
    public string Path { get; } = path;

    public string Title { get; } = title ?? System.IO.Path.GetFileName(path);

    public bool Visible { get; set; }

    /// <summary>Has unsaved changes (the user's work: closing it without saving loses them).</summary>
    public bool Dirty { get; set; }

    /// <summary>Opened by the call; it will not close while the worker holds its wrapper.</summary>
    public bool HeldByWrapper { get; set; }

    /// <summary>Stays open while this other document is open (a reference held by its holder).</summary>
    public string? HeldBy { get; set; }

    /// <summary>Never closes.</summary>
    public bool Stuck { get; set; }

    /// <summary>Stays open until unreferenced wrappers are collected.</summary>
    public bool LeakedWrapper { get; set; }

    /// <summary>Answers to its title only, not to its path or file name, as a document pulled in as a reference may.</summary>
    public bool TitleOnly { get; set; }

    /// <summary>Throws when asked to close (SolidWorks failing mid-sweep).</summary>
    public bool CloseThrows { get; set; }

    /// <summary>
    /// Whether a close or lookup by <paramref name="name"/> reaches this document. As SolidWorks: by
    /// path, by title, and by file name, with or without extension, whatever folder a path names.
    /// </summary>
    public bool AnswersTo(string name) => TitleOnly
        ? name.Equals(Title, StringComparison.OrdinalIgnoreCase)
        : name.Equals(Path, StringComparison.OrdinalIgnoreCase)
        || name.Equals(Title, StringComparison.OrdinalIgnoreCase)
        || System.IO.Path.GetFileName(name).Equals(System.IO.Path.GetFileName(Path), StringComparison.OrdinalIgnoreCase)
        || name.Equals(System.IO.Path.GetFileNameWithoutExtension(Path), StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// A SolidWorks session for <see cref="HiddenDoc{TDoc}"/>: visibility defaults, an ordered list of
/// open documents, opens that drag references in, one document per file name, and closes that match
/// names as loosely as SolidWorks and refuse the way it does (a document a client holds, a reference
/// its holder still needs). Every call is recorded into the shared event list.
/// </summary>
internal sealed class FakeHiddenDocHost(List<string> events) : IHiddenDocHost<FakeDoc>
{
    public (int Pid, DateTimeOffset Started)? SessionIdentity { get; set; }

    private readonly List<FakeDoc> _open = [];
    private bool _collected;

    public Dictionary<int, bool> Visible { get; } = new() { [1] = true, [2] = true, [3] = true };

    /// <summary>What opening a path drags in, in order (shown or hidden as the defaults are then).</summary>
    public Dictionary<string, List<FakeDoc>> Drags { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What each file depends on, as GetDocumentDependencies2 would list it.</summary>
    public Dictionary<string, List<string>> Deps { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Files an open assembly holds lightweight, with that assembly.</summary>
    public Dictionary<string, string> Lightweight { get; } = new(StringComparer.OrdinalIgnoreCase);

    public (string Path, string Holder)? LightweightHolder(IReadOnlyCollection<string> paths) =>
        paths.FirstOrDefault(Lightweight.ContainsKey) is { } file ? (file, Lightweight[file]) : null;

    /// <summary>What reading dependencies throws, if anything.</summary>
    public Exception? DependenciesThrow { get; set; }

    public IReadOnlyList<string> Dependencies(string path)
    {
        events.Add($"dependencies {System.IO.Path.GetFileName(path)}");
        if (DependenciesThrow is { } ex)
            throw ex;
        return Deps.GetValueOrDefault(path) ?? Drags.GetValueOrDefault(path)?.Select(d => d.Path).ToList() ?? [];
    }

    /// <summary>Paths whose open fails, with the load error.</summary>
    public Action<FakeDoc>? AfterOpen { get; set; }

    public Dictionary<string, int> OpenWarnings { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, int> OpenErrors { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What each document holds in memory (its loaded components or views' models), for the visible-holder rule.</summary>
    public Dictionary<string, List<string>> Holds { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The documents open now, in order.</summary>
    public IReadOnlyList<FakeDoc> Documents => _open;

    public void AddUserDocument(FakeDoc doc)
    {
        doc.Visible = true;
        _open.Add(doc);
    }

    /// <summary>Adds a document as it is (visible or not): what an earlier worker's open left, say.</summary>
    public void AddDocument(FakeDoc doc) => _open.Add(doc);

    public bool GetDocumentVisible(int type) => Visible[type];

    public void SetDocumentVisible(bool visible, int type)
    {
        if (visible && RestoreThrows.TryGetValue(type, out var unexpected))
        {
            events.Add($"setVisible {type} {visible} threw");
            throw unexpected;
        }
        if (visible && RestoreFailures.GetValueOrDefault(type) > 0)
        {
            RestoreFailures[type]--;
            events.Add($"setVisible {type} {visible} failed");
            throw System.Runtime.InteropServices.Marshal.GetExceptionForHR(unchecked((int)0x80004005))!; // E_FAIL
        }
        events.Add($"setVisible {type} {visible}");
        Visible[type] = visible;
    }

    public Func<IReadOnlyList<string>, IHiddenOpenPresentation?>? PreparePresentation { get; set; }
    public Func<string, JobFinding?>? WritableHandoff { get; set; }

    public IReadOnlyList<OpenDocument> CaptureImmediate(Func<OpenDocument, bool> outside,
        Action<OpenDocument, FakeDoc> observe, out IHiddenOpenPresentation? presentation)
    {
        var inventory = OpenDocuments();
        foreach (var snapshot in inventory)
            observe(snapshot, _open.First(doc => doc.Path == snapshot.Path && doc.Title == snapshot.Title));
        presentation = PreparePresentation?.Invoke([.. inventory.Where(outside).Select(doc => doc.Path)]);
        return inventory;
    }

    public JobFinding? ReturnWritable(string path, IHiddenModelIdentity? expected) => WritableHandoff?.Invoke(path);

    public IReadOnlyList<OpenDocument> OpenDocuments() => [.. _open.Select(d => new OpenDocument(d.Path, d.Title, d.Visible))];

    /// <summary>How many times setting a type back to visible fails, by type (SolidWorks refusing the restore).</summary>
    public Dictionary<int, int> RestoreFailures { get; } = [];

    /// <summary>Thrown, by type, each time that type is set back to visible: any failure, a COM one or not.</summary>
    public Dictionary<int, Exception> RestoreThrows { get; } = [];

    /// <summary>How many times what visible documents hold was read (a walk of every visible assembly's components in SolidWorks).</summary>
    public Func<string?>? HiddenOpenBusy { get; set; }
    public int? ExternalReferencePreference { get; set; }

    public string? FindHiddenOpenBusy() => HiddenOpenBusy?.Invoke();
    public int? ExternalReferencesSetting() => ExternalReferencePreference;

    public int HolderReads { get; private set; }

    /// <summary>Called with each close request before it is acted on (the user acting meanwhile).</summary>
    public Action<string>? OnQuit { get; set; }

    public IReadOnlyList<(string Held, string Holder)> ReferencedByVisibleDocuments()
    {
        HolderReads++;
        return [.. _open.Where(d => d.Visible).SelectMany(d => (Holds.GetValueOrDefault(d.Path) ?? []).Where(IsOpen).Select(h => (h, d.Path)))];
    }

    public FakeDoc? Open(string path, int type, out int errors, out int warnings)
    {
        events.Add($"open {System.IO.Path.GetFileName(path)}");
        warnings = OpenWarnings.GetValueOrDefault(path);
        if (OpenErrors.TryGetValue(path, out errors))
            return null;
        var sameName = _open.FirstOrDefault(d => System.IO.Path.GetFileName(d.Path).Equals(System.IO.Path.GetFileName(path), StringComparison.OrdinalIgnoreCase));
        if (sameName is not null)
        {
            // The same file under another spelling is the same document to SolidWorks.
            if (!System.IO.Path.GetFullPath(sameName.Path).Equals(System.IO.Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
            {
                errors = 65536; // swFileWithSameTitleAlreadyOpen
                return null;
            }
            warnings = 128; // swFileLoadWarning_AlreadyOpen: the user's document comes back
            return sameName;
        }
        var doc = new FakeDoc(path) { HeldByWrapper = true, Visible = Visible[1] };
        _open.Add(doc);
        if (Drags.TryGetValue(path, out var dragged))
        {
            foreach (var d in dragged)
                d.Visible = Visible[1];
            _open.AddRange(dragged);
        }
        AfterOpen?.Invoke(doc);
        return doc;
    }

    public string PathOf(FakeDoc document) => document.Path;

    public void Release(FakeDoc document)
    {
        events.Add($"release {document.Title}");
        document.HeldByWrapper = false;
    }

    public void QuitDoc(string name)
    {
        events.Add($"quit {name}");
        OnQuit?.Invoke(name);
        var doc = _open.FirstOrDefault(d => d.AnswersTo(name));
        if (doc is { CloseThrows: true })
            throw System.Runtime.InteropServices.Marshal.GetExceptionForHR(unchecked((int)0x80004005))!; // E_FAIL
        if (doc is null || doc.HeldByWrapper || doc.Stuck || (doc.LeakedWrapper && !_collected))
            return;
        if (doc.HeldBy is { } holder && _open.Exists(d => d.Path.Equals(holder, StringComparison.OrdinalIgnoreCase)))
            return;
        _open.Remove(doc);
        if (doc.Dirty)
            events.Add($"LOST UNSAVED WORK in {doc.Path}");
    }

    private bool IsOpen(string path) => _open.Exists(d => d.Path.Equals(path, StringComparison.OrdinalIgnoreCase));

    public void CollectReleasedWrappers()
    {
        events.Add("collect");
        _collected = true;
    }
}
