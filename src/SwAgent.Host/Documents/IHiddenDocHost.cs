using SwAgent.Core.Ipc;
namespace SwAgent.Host.Documents;

/// <summary>An open document as <see cref="HiddenDoc{TDoc}"/> sees it.</summary>
/// <param name="Path">Its full path; empty for a document never saved.</param>
/// <param name="Title">Its title.</param>
/// <param name="Visible">Whether it has a window (<c>IModelDoc2.Visible</c>).</param>
internal readonly record struct OpenDocument(string Path, string Title, bool Visible);

internal interface IHiddenModelIdentity : IDisposable
{
    void ReleaseForClose();
}

/// <summary>
/// The SolidWorks calls <see cref="HiddenDoc{TDoc}"/> makes, behind an interface so its rules (journal
/// before change, close only what is provably its own) are tested without SolidWorks. The real one
/// is <see cref="SldWorksHiddenDocHost"/>. Every member runs on the STA thread.
/// </summary>
/// <typeparam name="TDoc">The document type (<c>ModelDoc2</c> for the real one).</typeparam>
internal interface IHiddenDocHost<TDoc>
    where TDoc : class
{
    (int Pid, DateTimeOffset Started)? SessionIdentity => null;

    string? FindHiddenOpenBusy() => null;

    string? FindOpenFailureDialog() => FindHiddenOpenBusy();

    int? ExternalReferencesSetting() => null;

    IReadOnlyList<OpenDocument> CaptureImmediate(Func<OpenDocument, bool> outside,
        Action<OpenDocument, TDoc> observe, out IHiddenOpenPresentation? presentation)
    {
        presentation = null;
        return OpenDocuments();
    }

    IHiddenModelIdentity? Identify(TDoc document) => null;

    bool Matches(string path, IHiddenModelIdentity identity, bool requireInvisible = false) => true;

    JobFinding? ReturnWritable(string path, IHiddenModelIdentity? expected) => null;

    /// <summary><c>ISldWorks.GetDocumentVisible</c>.</summary>
    bool GetDocumentVisible(int type);

    /// <summary><c>ISldWorks.DocumentVisible</c>.</summary>
    void SetDocumentVisible(bool visible, int type);

    /// <summary>Every open document, in SolidWorks' order (<c>GetDocuments</c>), every wrapper released.</summary>
    IReadOnlyList<OpenDocument> OpenDocuments();

    /// <summary>
    /// The documents the visible open documents hold in memory, each with the visible document that
    /// holds it (full paths): an assembly's resolved, unsuppressed components (every level) and a
    /// drawing's views' models. File-level references that are not loaded do not count.
    /// </summary>
    IReadOnlyList<(string Held, string Holder)> ReferencedByVisibleDocuments();

    /// <summary>
    /// Borrows one reference to an invisible, resolved model held by a visible assembly. The
    /// caller releases that reference and leaves the document open.
    /// </summary>
    TDoc? BorrowLoadedComponent(SwPath path) => null;

    /// <summary>
    /// The first of <paramref name="paths"/> that an open assembly, visible or not, holds as a lightweight component, and that
    /// assembly; null when none does. Opening such a file resolves the component and the change outlives the close (SPEC/11 S0d).
    /// </summary>
    /// <param name="paths">Full paths.</param>
    /// <returns>The lightweight file and its holder, or null.</returns>
    (string Path, string Holder)? LightweightHolder(IReadOnlyCollection<string> paths) => null;

    /// <summary>
    /// A file's dependencies at every level, as written in it and as SolidWorks' search rules resolve
    /// them (<c>GetDocumentDependencies2</c>), without opening it: full paths.
    /// </summary>
    IReadOnlyList<string> Dependencies(string path);

    /// <summary><c>OpenDoc6</c> silent and read-only; null when it fails, with its error and warning codes.</summary>
    TDoc? Open(string path, int type, out int errors, out int warnings);

    /// <summary><c>IModelDoc2.GetPathName</c>: where the document SolidWorks handed back really is.</summary>
    string PathOf(TDoc document);

    /// <summary>Releases the worker's own pointer to a document it opened, every reference at once.</summary>
    void Release(TDoc document);

    /// <summary><c>ISldWorks.QuitDoc</c>: closes without saving.</summary>
    void QuitDoc(string name);

    /// <summary>Lets go of wrappers the worker no longer references but has not released yet.</summary>
    void CollectReleasedWrappers();
}
