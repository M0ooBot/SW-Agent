namespace SwAgent.Host.Documents;

/// <summary>An open document as <see cref="HiddenDoc{TDoc}"/> sees it.</summary>
/// <param name="Path">Its full path; empty for a document never saved.</param>
/// <param name="Title">Its title.</param>
/// <param name="Visible">Whether it has a window (<c>IModelDoc2.Visible</c>).</param>
internal readonly record struct OpenDocument(string Path, string Title, bool Visible);

/// <summary>
/// The SolidWorks calls <see cref="HiddenDoc{TDoc}"/> makes, behind an interface so its rules (journal
/// before change, close only what is provably its own) are tested without SolidWorks. The real one
/// is <see cref="SldWorksHiddenDocHost"/>. Every member runs on the STA thread.
/// </summary>
/// <typeparam name="TDoc">The document type (<c>ModelDoc2</c> for the real one).</typeparam>
internal interface IHiddenDocHost<TDoc>
    where TDoc : class
{
    /// <summary><c>ISldWorks.GetDocumentVisible</c>.</summary>
    bool GetDocumentVisible(int type);

    /// <summary><c>ISldWorks.DocumentVisible</c>.</summary>
    void SetDocumentVisible(bool visible, int type);

    /// <summary>Every open document, in SolidWorks' order (<c>GetDocuments</c>), every wrapper released.</summary>
    IReadOnlyList<OpenDocument> OpenDocuments();

    /// <summary>The full paths of the documents the visible open documents reference, at every level.</summary>
    IReadOnlyCollection<string> ReferencedByVisibleDocuments();

    /// <summary><c>OpenDoc6</c> silent and read-only; null when it fails, with its error and warning codes.</summary>
    TDoc? Open(string path, int type, out int errors, out int warnings);

    /// <summary><c>IModelDoc2.GetTitle</c>.</summary>
    string TitleOf(TDoc document);

    /// <summary>Releases the worker's own pointer to a document it opened, every reference at once.</summary>
    void Release(TDoc document);

    /// <summary><c>ISldWorks.QuitDoc</c>: closes without saving.</summary>
    void QuitDoc(string name);

    /// <summary>Whether a document is open under that path (<c>GetOpenDocumentByName</c>, wrapper released at once).</summary>
    bool IsOpen(string path);

    /// <summary>The title SolidWorks shows for an open document, or empty if it will not say.</summary>
    string LiveTitle(string path);

    /// <summary>Lets go of wrappers the worker no longer references but has not released yet.</summary>
    void CollectReleasedWrappers();
}
