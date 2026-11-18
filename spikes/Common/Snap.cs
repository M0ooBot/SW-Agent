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
    IReadOnlyList<string> Errors);

/// <summary>
/// <c>Snap.Of(app)</c> (SPEC/00 "Harness"): the open documents (title, path, type, visible, dirty), the global
/// <c>DocumentVisible</c> per document type, and the active document. Every document pointer is released before
/// returning: a snapshot must never hold what a later step is trying to close (HiddenDoc's rule). Call on the STA.
/// A member that fails is recorded in <see cref="Snapshot.Errors"/> instead of failing the snapshot.
/// </summary>
public static class Snap
{
    public static Snapshot Of(ISldWorks app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var errors = new List<string>();
        var docs = new List<DocState>();

        object? raw = null;
        try { raw = app.GetDocuments(); }
        catch (COMException ex) { errors.Add($"GetDocuments: 0x{ex.HResult:X8}"); }

        if (raw is object[] all)
        {
            foreach (var item in all)
            {
                try
                {
                    if (item is ModelDoc2 doc) docs.Add(Describe(doc, errors));
                }
                finally
                {
                    Release(item);
                }
            }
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

        return new Snapshot(JsonLog.Now(), docs, visible, active, errors);
    }

    public static readonly IReadOnlyList<(string Name, int Type)> DocTypes =
    [
        ("part", (int)swDocumentTypes_e.swDocPART),
        ("assembly", (int)swDocumentTypes_e.swDocASSEMBLY),
        ("drawing", (int)swDocumentTypes_e.swDocDRAWING),
    ];

    private static DocState Describe(ModelDoc2 doc, List<string> errors)
    {
        string title = Try(() => doc.GetTitle(), "GetTitle", errors) ?? "";
        string path = Try(() => doc.GetPathName(), "GetPathName", errors) ?? "";
        int type = Try<int?>(() => doc.GetType(), "GetType", errors) ?? 0;
        bool? visible = Try<bool?>(() => doc.Visible, "Visible", errors);
        bool? dirty = Try<bool?>(() => doc.GetSaveFlag(), "GetSaveFlag", errors);
        return new DocState(title, path, type, visible, dirty);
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
