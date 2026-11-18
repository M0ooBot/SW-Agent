using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SwAgent.Spikes;

public sealed record DocState(string Title, string Path, int Type, bool? Visible, bool? Dirty);

public sealed record Snapshot(
    string Time,
    IReadOnlyList<DocState> Documents,
    IReadOnlyDictionary<string, bool?> DocumentVisible,
    string? ActiveDocument,
    IReadOnlyList<string> Errors)
{
    /// <summary>
    /// True only when <see cref="Documents"/> is known to be the complete list, with every title and path read.
    /// False (the default, so a snapshot made any other way counts as unknown) when any of that failed: the list may
    /// then be missing a document, and the harness treats unknown as foreign (OwnDocuments.ForeignOrUnknown).
    /// </summary>
    public bool Readable { get; init; }

    /// <summary>The SolidWorks process the snapshot was read from (0 if that could not be read).</summary>
    public int Pid { get; init; }
}

/// <summary>
/// <c>Snap.Of(app)</c> (SPEC/00 "Harness"): the open documents (title, path, type, visible, dirty), the global
/// <c>DocumentVisible</c> per document type, and the active document. Every document pointer is released before
/// returning: a snapshot must never hold what a later step is trying to close (HiddenDoc's rule). Call on the STA.
/// A member that fails is recorded in <see cref="Snapshot.Errors"/> instead of failing the snapshot; if it is one that
/// identifies the open documents (the process id, the document list, a title, path or type), the snapshot is also
/// marked not <see cref="Snapshot.Readable"/>.
/// </summary>
public static class Snap
{
    public static Snapshot Of(ISldWorks app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var errors = new List<string>();
        var docs = new List<DocState>();
        bool readable = true;

        int pid = 0;
        try { pid = app.GetProcessID(); }
        catch (COMException ex)
        {
            errors.Add($"GetProcessID: 0x{ex.HResult:X8}");
            readable = false;
        }

        object? raw = null;
        try { raw = app.GetDocuments(); }
        catch (COMException ex)
        {
            errors.Add($"GetDocuments: 0x{ex.HResult:X8}");
            readable = false;
        }

        if (raw is object[] all)
        {
            foreach (var item in all)
            {
                try
                {
                    if (item is ModelDoc2 doc)
                    {
                        var (state, complete) = Describe(doc, errors);
                        docs.Add(state);
                        readable &= complete;
                    }
                    else
                    {
                        errors.Add($"GetDocuments returned a {item?.GetType().Name ?? "null"}, not a ModelDoc2");
                        readable = false;
                    }
                }
                finally
                {
                    Release(item);
                }
            }
        }
        else if (raw is not null)
        {
            errors.Add($"GetDocuments returned a {raw.GetType().Name}, not an array");
            readable = false;
        }
        else if (readable)
        {
            // No array: trust "no documents" only if the document chain agrees.
            object? first = null;
            try
            {
                first = app.GetFirstDocument();
                if (first is not null)
                {
                    errors.Add("GetDocuments returned nothing, but GetFirstDocument returned a document");
                    readable = false;
                }
            }
            catch (COMException ex)
            {
                errors.Add($"GetFirstDocument: 0x{ex.HResult:X8}");
                readable = false;
            }
            finally { Release(first); }
        }

        var visible = new Dictionary<string, bool?>();
        foreach (var (name, type) in DocTypes)
        {
            try { visible[name] = app.GetDocumentVisible(type); }
            catch (COMException ex)
            {
                visible[name] = null;
                errors.Add($"GetDocumentVisible({name}): 0x{ex.HResult:X8}");
            }
        }

        string? active = null;
        object? activeDoc = null;
        try
        {
            activeDoc = app.ActiveDoc;
            if (activeDoc is ModelDoc2 a) active = a.GetTitle();
        }
        catch (COMException ex) { errors.Add($"ActiveDoc: 0x{ex.HResult:X8}"); }
        finally { Release(activeDoc); }

        return new Snapshot(JsonLog.Now(), docs, visible, active, errors) { Readable = readable, Pid = pid };
    }

    public static readonly IReadOnlyList<(string Name, int Type)> DocTypes =
    [
        ("part", (int)swDocumentTypes_e.swDocPART),
        ("assembly", (int)swDocumentTypes_e.swDocASSEMBLY),
        ("drawing", (int)swDocumentTypes_e.swDocDRAWING),
    ];

    /// <summary>The document's state, and whether what identifies it (title, path, type) was all read.</summary>
    private static (DocState State, bool Complete) Describe(ModelDoc2 doc, List<string> errors)
    {
        string? title = Try(() => doc.GetTitle(), "GetTitle", errors);
        string? path = Try(() => doc.GetPathName(), "GetPathName", errors);
        int? type = Try<int?>(() => doc.GetType(), "GetType", errors);
        bool? visible = Try<bool?>(() => doc.Visible, "Visible", errors);
        bool? dirty = Try<bool?>(() => doc.GetSaveFlag(), "GetSaveFlag", errors);
        bool complete = title is not null && path is not null && type is not null;
        return (new DocState(title ?? "", path ?? "", type ?? 0, visible, dirty), complete);
    }

    private static T? Try<T>(Func<T> read, string what, List<string> errors)
    {
        try { return read(); }
        catch (COMException ex)
        {
            errors.Add($"{what}: 0x{ex.HResult:X8}");
            return default;
        }
    }

    /// <summary>Releases a COM pointer at once (not at the next GC), ignoring anything that is not one.</summary>
    public static void Release(object? com)
    {
        if (com is not null && Marshal.IsComObject(com))
        {
            try { Marshal.ReleaseComObject(com); }
            catch (ArgumentException) { }
        }
    }
}
