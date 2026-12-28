using SolidWorks.Interop.sldworks;

namespace SwAgent.Host.Jobs;

/// <summary>Restricts a measured query to reads of the exact live model and its active configuration.</summary>
internal sealed class ObservedQueryRuntime(ISldWorks app, CallerContext caller, string generation, AgentDocument document,
    CancellationToken cancel) : IObservedKitRuntime, IKitWalkHolder
{
    public IKitWalkHold? HoldWalk() => KitWalkHold.Take();

    private readonly MeasurementState _begin = AgentDocuments.Measure(app, document, generation);
    private bool _read;
    private bool _denied;

    public CancellationToken Cancel => cancel;
    public CallerContext Caller => caller;
    public ISldWorks App => throw Reject("Direct SolidWorks access is outside the observed query scope.");

    public T WithDocument<T>(SwPath path, Func<ModelDoc2, T> read)
    {
        Cancel.ThrowIfCancellationRequested();
        if (!AgentDocuments.Matches(_begin.Document, path.WindowsPath) &&
            (_begin.Document.Path.Length == 0 || path.IsDocumentIdentity || path != SwPath.From(_begin.Document.Path, CallerContext.Windows)))
            throw Reject("A document read must target the live part named by observeDocument.");
        RequireUnchanged();
        var result = read(document.Model);
        RequireUnchanged();
        _read = true;
        return result;
    }

    public void RequireConfiguration(string configuration)
    {
        if (configuration != _begin.Document.Configuration)
            throw Reject("A configuration-specific read must use the observed active configuration.");
    }

    internal MeasurementState Complete()
    {
        if (_denied || !_read)
            throw new InvalidOperationException("An observed query must successfully read only the targeted live part and its active configuration.");
        RequireUnchanged();
        return _begin;
    }

    public IReadOnlyList<DocInfo> OpenDocuments() =>
        throw Reject("Use a document-specific Kit.Read operation in an observed query.");
    public IReadOnlyList<RefInfo> References(SwPath path, Traverse traverse, bool search) =>
        throw Reject("File dependency reads do not measure the live part.");
    public T WithHidden<T>(SwPath path, Func<ModelDoc2, T> read) =>
        throw Reject("An observed query cannot open a closed part.");
    public ModelDoc2? FindOpenDocument(string titleSubstring) => throw Reject("Use a document-specific Kit.Read operation.");
    public Feature? FindFeature(ModelDoc2 model, string name) => throw Reject("Use a document-specific Kit.Read operation.");
    public void WithTemporaryUi(ModelDoc2 model, Feature? feature, int mark, Action read) =>
        throw Reject("An observed query cannot change the SolidWorks UI.");

    private void RequireUnchanged()
    {
        Cancel.ThrowIfCancellationRequested();
        if (AgentDocuments.Measure(app, document, generation) != _begin)
            throw Reject("The live part changed during measurement. Rerun the observed query.");
    }

    private InvalidOperationException Reject(string reason)
    {
        _denied = true;
        return new(reason);
    }
}
