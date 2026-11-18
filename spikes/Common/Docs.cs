using System.Diagnostics;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SwAgent.Spikes;

/// <summary>One <c>OpenDoc6</c>: what was asked, what came back, and how long it took.</summary>
public sealed record OpenResult(
    string Path, bool Ok, double Seconds, int Errors, int Warnings, string? Title, string? PathName, bool? ReadOnly, bool? Visible);

/// <summary>What the API says about one open document, read through <c>GetOpenDocumentByName</c>.</summary>
public sealed record DocInfo(
    string Title, string PathName, int Type, bool? Visible, bool? ReadOnly, bool? ViewOnly, bool? Dirty, bool? HasModelView);

/// <summary>One component of an open assembly: its file and how it is loaded.</summary>
public sealed record ComponentInfo(string Name, string PathName, int Suppression, bool? Resolved);

/// <summary>
/// Small document reads and opens the spikes share. Every method runs on the session's STA (inside
/// <c>SwSession.Run</c> or <c>OwnOnly.Run</c>) and releases every COM pointer it took before it returns, so nothing it
/// read can keep a document from closing (HiddenDoc's rule).
/// </summary>
public static class Docs
{
    public static int TypeOf(string path) => Path.GetExtension(path).ToUpperInvariant() switch
    {
        ".SLDPRT" => (int)swDocumentTypes_e.swDocPART,
        ".SLDASM" => (int)swDocumentTypes_e.swDocASSEMBLY,
        ".SLDDRW" => (int)swDocumentTypes_e.swDocDRAWING,
        _ => throw new ArgumentException($"Not a SolidWorks model file: {path}", nameof(path)),
    };

    /// <summary><c>OpenDoc6(path, type, options)</c>, timed. The document stays open; the pointer is released.</summary>
    public static OpenResult Open(ISldWorks app, string path, swOpenDocOptions_e options)
    {
        ArgumentNullException.ThrowIfNull(app);
        int errors = 0, warnings = 0;
        var clock = Stopwatch.StartNew();
        object? doc = app.OpenDoc6(path, TypeOf(path), (int)options, "", ref errors, ref warnings);
        double seconds = clock.Elapsed.TotalSeconds;
        try
        {
            if (doc is not ModelDoc2 m) return new OpenResult(path, false, seconds, errors, warnings, null, null, null, null);
            return new OpenResult(path, true, seconds, errors, warnings, m.GetTitle(), m.GetPathName(), m.IsOpenedReadOnly(), m.Visible);
        }
        finally
        {
            Snap.Release(doc);
        }
    }

    /// <summary>
    /// The open document called <paramref name="name"/> (full path or title), or null. <c>GetOpenDocumentByName</c>
    /// first; when that finds nothing, the open documents are walked and matched by title or path, because SolidWorks
    /// 2026 did not find an untitled part by its title ("Part1") that way (first real run of spike 3, 2026-11-18).
    /// The caller releases the document returned.
    /// </summary>
    public static ModelDoc2? Find(ISldWorks app, string name)
    {
        ArgumentNullException.ThrowIfNull(app);
        object? byName = app.GetOpenDocumentByName(name);
        if (byName is ModelDoc2 found) return found;
        Snap.Release(byName);

        object? raw = app.GetDocuments();
        ModelDoc2? match = null;
        if (raw is object[] all)
        {
            foreach (var item in all)
            {
                if (match is null && item is ModelDoc2 m
                    && (string.Equals(m.GetTitle(), name, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(m.GetPathName(), name, StringComparison.OrdinalIgnoreCase)))
                {
                    match = m;
                    continue;
                }
                Snap.Release(item);
            }
        }
        Snap.Release(raw);
        return match;
    }

    /// <summary>The open document called <paramref name="name"/> (path or title), or null if none is.</summary>
    public static DocInfo? Describe(ISldWorks app, string name)
    {
        ArgumentNullException.ThrowIfNull(app);
        object? doc = null;
        object? view = null;
        try
        {
            doc = Find(app, name);
            if (doc is not ModelDoc2 m) return null;
            view = Try(() => m.GetFirstModelView());
            return new DocInfo(
                m.GetTitle(), m.GetPathName(), m.GetType(),
                Try<bool?>(() => m.Visible), Try<bool?>(() => m.IsOpenedReadOnly()), Try<bool?>(() => m.IsOpenedViewOnly()),
                Try<bool?>(() => m.GetSaveFlag()), view is not null);
        }
        finally
        {
            Snap.Release(view);
            Snap.Release(doc);
        }
    }

    /// <summary>The top-level components of the open assembly <paramref name="name"/>, or null if it is not open.</summary>
    public static IReadOnlyList<ComponentInfo>? Components(ISldWorks app, string name)
    {
        ArgumentNullException.ThrowIfNull(app);
        object? doc = null;
        object? raw = null;
        try
        {
            doc = Find(app, name);
            if (doc is not AssemblyDoc asm) return null;
            raw = asm.GetComponents(true);
            var list = new List<ComponentInfo>();
            if (raw is object[] all)
            {
                foreach (var item in all)
                {
                    if (item is Component2 c)
                    {
                        int state = Try<int?>(() => c.GetSuppression2()) ?? -1;
                        list.Add(new ComponentInfo(c.Name2, c.GetPathName(), state,
                            state < 0 ? null : state is (int)swComponentSuppressionState_e.swComponentResolved
                                or (int)swComponentSuppressionState_e.swComponentFullyResolved));
                    }
                    Snap.Release(item);
                }
            }
            return list;
        }
        finally
        {
            Snap.Release(raw);
            Snap.Release(doc);
        }
    }

    private static T? Try<T>(Func<T> read)
    {
        try { return read(); }
        catch (COMException) { return default; }
    }
}
