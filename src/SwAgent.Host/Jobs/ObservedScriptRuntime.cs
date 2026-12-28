using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>
/// The Kit runtime of an observed read (SPEC/11 §6.1 items 2 and 3). Kit sees the whole session, as a plain query does. A visible
/// document, or one the read itself holds (a declared target, or what its hidden opens loaded), is read in place. Another invisible
/// document is read in place under the shared hidden-open claim: an invisible component of a visible assembly through
/// <c>BorrowLoadedComponent</c>, as queries do. A closed document is opened hidden through the job's journaled <c>HiddenDoc</c>, leaving
/// documents already loaded as they were. A lightweight component's file is never opened (that resolves it, S0d): the refusal points
/// to the component's own API. Kit write grants stay absent, and so do the temporary UI scopes, which need a verified read.
/// </summary>
/// <param name="job">The job's ordinary runtime: hidden opens, the claim and the read stamp.</param>
/// <param name="held">The paths the read holds: declared targets and what their hidden opens loaded.</param>
internal sealed class ObservedScriptRuntime(JobKitRuntime job, IReadOnlySet<string> held) : ISessionKitRuntime, IDisposable, IKitWalkHolder
{
    public IKitWalkHold? HoldWalk() => KitWalkHold.Take();

    internal const string NoTemporaryUi =
        "Kit.Docs.WithActiveDocument and Kit.Select need a verified read: an observed read never changes the user's active window or selection.";

    private readonly List<object> _borrowed = [];

    public ISldWorks App => job.App;

    public CancellationToken Cancel => job.Cancel;

    public CallerContext Caller => job.Caller;

    public ModelDoc2? FindOpenDocument(string titleSubstring)
    {
        Cancel.ThrowIfCancellationRequested();
        var active = App.ActiveDoc;
        if (active is ModelDoc2 current && Matches(current))
            return Borrow(current);
        ComObjects.Release(active);

        var open = ComObjects.AsArray(App.GetDocuments());
        ModelDoc2? found = null;
        try
        {
            foreach (var item in open)
            {
                Cancel.ThrowIfCancellationRequested();
                if (found is null && item is ModelDoc2 model && Matches(model))
                    found = model;
            }
            return found is null ? null : Borrow(found);
        }
        finally
        {
            foreach (var item in open)
            {
                if (!ReferenceEquals(item, found))
                    ComObjects.Release(item);
            }
        }

        bool Matches(ModelDoc2 model) => (model.GetTitle() ?? string.Empty).Contains(titleSubstring, StringComparison.OrdinalIgnoreCase);
    }

    public Feature? FindFeature(ModelDoc2 document, string name)
    {
        ArgumentNullException.ThrowIfNull(document);
        Cancel.ThrowIfCancellationRequested();
        var feature = FindPartFeature(document, name) ?? FeatureLookup.Walk(document, name, Cancel);
        return feature is null ? null : Borrow(feature);
    }

    public void WithTemporaryUi(ModelDoc2 document, Feature? feature, int mark, Action read) => throw new InvalidOperationException(NoTemporaryUi);

    public T WithHidden<T>(SwPath path, Func<ModelDoc2, T> read) => WithDocument(path, read);

    public T WithDocument<T>(SwPath path, Func<ModelDoc2, T> read)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(read);
        Cancel.ThrowIfCancellationRequested();
        if (path.WindowsPath.StartsWith("doc:", StringComparison.OrdinalIgnoreCase))
        {
            var untitled = ObservedReadExecutor.FindByTitle(App, path.WindowsPath[4..]) ??
                throw new KitArgumentException($"'{path.WindowsPath}' is not open in SolidWorks.", nameof(path));
            try { return read(untitled); }
            finally { ComObjects.Release(untitled); }
        }

        KitPaths.RequireNotOnWslFileSystem(path, Caller);
        var open = ObservedReadExecutor.FindOpen(App, path, Caller);
        if (open is not null)
        {
            try
            {
                if (open.Visible || held.Contains(open.GetPathName() ?? string.Empty))
                    return read(open);
                if (job.TryWithLoadedComponent(path, read, out var borrowed))
                    return borrowed;
                return job.WithClaim(path.WindowsPath, () => read(open));
            }
            finally { ComObjects.Release(open); }
        }

        if (DocTypes.FromPath(path.WindowsPath) != DocType.Drawing && job.TryWithLoadedComponent(path, read, out var component))
            return component;
        if (!File.Exists(path.WindowsPath))
            throw new KitFileNotFoundException($"'{path.ToString(Caller)}' does not exist.", path.WindowsPath);
        return job.WithHiddenRetainingLoaded(path, read);
    }

    public IReadOnlyList<DocInfo> OpenDocuments() => KitReader.SessionOpenDocuments(this);

    public IReadOnlyList<RefInfo> References(SwPath path, Traverse traverse, bool search) => KitReader.DiskReferences(this, path, traverse, search);

    /// <summary>Releases every handle Kit lent the script, so the read's hidden opens can close.</summary>
    public void Dispose()
    {
        foreach (var item in _borrowed)
            ComObjects.Release(item);
        _borrowed.Clear();
    }

    private T Borrow<T>(T item) where T : class
    {
        _borrowed.Add(item);
        return item;
    }

    private static Feature? FindPartFeature(ModelDoc2 document, string name)
    {
        if (document is not PartDoc part)
            return null;
        object? candidate;
        try { candidate = part.FeatureByName(name); }
        catch (COMException ex) when (ex.HResult is unchecked((int)0x80020003) or unchecked((int)0x80004001))
        {
            return null; // This SolidWorks version does not implement the fast lookup.
        }
        if (candidate is Feature feature && string.Equals(feature.Name, name, StringComparison.Ordinal))
            return feature;
        ComObjects.Release(candidate);
        return null;
    }
}
