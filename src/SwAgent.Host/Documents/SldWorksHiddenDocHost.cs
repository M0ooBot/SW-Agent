using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Internal;

namespace SwAgent.Host.Documents;

/// <summary>
/// <see cref="IHiddenDocHost{TDoc}"/> over the attached SolidWorks. Every wrapper a read obtains is
/// released at once: a wrapper kept alive would keep SolidWorks from closing the very document it
/// names. STA thread only.
/// </summary>
/// <param name="app">The attached SolidWorks.</param>
internal sealed class SldWorksHiddenDocHost(ISldWorks app) : IHiddenDocHost<ModelDoc2>
{
    private const int OpenOptions = (int)swOpenDocOptions_e.swOpenDocOptions_Silent | (int)swOpenDocOptions_e.swOpenDocOptions_ReadOnly;

    /// <inheritdoc/>
    public bool GetDocumentVisible(int type) => app.GetDocumentVisible(type);

    /// <inheritdoc/>
    public void SetDocumentVisible(bool visible, int type) => app.DocumentVisible(visible, type);

    /// <inheritdoc/>
    /// <remarks>
    /// <c>GetDocuments</c> hands back a SAFEARRAY, marshalled as <c>object[]</c>, except with exactly
    /// one document open, when it arrives as the bare document; missing that case leaks the last
    /// reference a read pulled in.
    /// </remarks>
    public IReadOnlyList<OpenDocument> OpenDocuments()
    {
        var documents = new List<OpenDocument>();
        foreach (var item in ComObjects.AsArray(app.GetDocuments()))
        {
            try
            {
                if (item is ModelDoc2 model)
                    documents.Add(new OpenDocument(model.GetPathName() ?? string.Empty, model.GetTitle() ?? string.Empty, model.Visible));
            }
            finally
            {
                ComObjects.Release(item);
            }
        }
        return documents;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// An assembly's components are read from memory (<c>GetComponents</c>, every level), so a
    /// component the user added during the call counts; any other document's references are read
    /// from its file (<c>GetDocumentDependencies2</c>, every level, stored paths). Needs
    /// verification on SolidWorks: that a drawing's models and a derived part's base are listed.
    /// </remarks>
    public IReadOnlyCollection<string> ReferencedByVisibleDocuments()
    {
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in ComObjects.AsArray(app.GetDocuments()))
        {
            try
            {
                if (item is not ModelDoc2 { Visible: true } model)
                    continue;
                if (model is AssemblyDoc assembly)
                {
                    foreach (var component in ComObjects.AsArray(assembly.GetComponents(false)))
                    {
                        if (component is Component2 c && c.GetPathName() is { Length: > 0 } componentPath)
                            referenced.Add(componentPath);
                        ComObjects.Release(component);
                    }
                }
                else if (model.GetPathName() is { Length: > 0 } path)
                {
                    var flat = ComObjects.AsStrings(app.GetDocumentDependencies2(path, true, false, false));
                    for (var i = 1; i < flat.Length; i += 2)
                        referenced.Add(flat[i]);
                }
            }
            finally
            {
                ComObjects.Release(item);
            }
        }
        return referenced;
    }

    /// <inheritdoc/>
    public ModelDoc2? Open(string path, int type, out int errors, out int warnings)
    {
        errors = 0;
        warnings = 0;
        return app.OpenDoc6(path, type, OpenOptions, string.Empty, ref errors, ref warnings) as ModelDoc2;
    }

    /// <inheritdoc/>
    public string TitleOf(ModelDoc2 document) => document.GetTitle() ?? string.Empty;

    /// <inheritdoc/>
    /// <remarks>Every reference at once: the worker opened the document and nothing else in the worker holds it.</remarks>
    public void Release(ModelDoc2 document) => ComObjects.ReleaseFinal(document);

    /// <inheritdoc/>
    public void QuitDoc(string name) => app.QuitDoc(name);

    /// <inheritdoc/>
    public bool IsOpen(string path)
    {
        object? document = null;
        try
        {
            return (document = app.GetOpenDocumentByName(path)) is not null;
        }
        finally
        {
            ComObjects.Release(document);
        }
    }

    /// <inheritdoc/>
    public string LiveTitle(string path)
    {
        object? document = null;
        try
        {
            document = app.GetOpenDocumentByName(path);
            return document is ModelDoc2 model ? model.GetTitle() ?? string.Empty : string.Empty;
        }
        catch (COMException)
        {
            return string.Empty;
        }
        finally
        {
            ComObjects.Release(document);
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Runs the finalizers of wrappers nothing references any more and releases those that belong
    /// to this apartment. Needs verification on SolidWorks: whether this lets a document close that
    /// a leaked wrapper held (the sweep logs <c>hidden.collect</c> before and the outcome after).
    /// </remarks>
    public void CollectReleasedWrappers()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Marshal.CleanupUnusedObjectsInCurrentContext();
    }
}
