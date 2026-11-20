using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Paths;
using SwAgent.Host.Verification;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>Kit borrows already verified models for scripts without opening documents.</summary>
internal sealed class VerifiedScriptRuntime(ISldWorks app, CallerContext caller, VerifiedReadContext scope,
    Action<VerifiedReadFinding> report, CancellationToken cancel) : IScopedKitRuntime, IDisposable
{
    public ISldWorks App => app;
    public CancellationToken Cancel => cancel;
    public CallerContext Caller => caller;

    private readonly List<Feature> _borrowedFeatures = [];

    public ModelDoc2? FindOpenDocument(string titleSubstring)
    {
        cancel.ThrowIfCancellationRequested();
        var active = App.ActiveDoc;
        try
        {
            if (active is ModelDoc2 current && Matches(current))
                return current;
        }
        finally { ComObjects.Release(active); }

        var item = App.GetFirstDocument();
        try
        {
            for (var visited = 0; item is ModelDoc2 model && visited < 200; visited++)
            {
                cancel.ThrowIfCancellationRequested();
                if (Matches(model))
                    return model;

                var next = model.GetNext();
                ComObjects.Release(item);
                item = next;
            }
            return null;
        }
        finally { ComObjects.Release(item); }

        bool Matches(ModelDoc2 model)
        {
            foreach (var (key, scoped) in scope.LiveModels)
            {
                if (!ReferenceEquals(scoped, model))
                    continue;
                RequireIdentity(key, model);
                return model.GetTitle().Contains(titleSubstring, StringComparison.OrdinalIgnoreCase);
            }
            return false;
        }
    }

    public Feature? FindFeature(ModelDoc2 document, string name)
    {
        cancel.ThrowIfCancellationRequested();
        var key = scope.LiveModels.FirstOrDefault(candidate => ReferenceEquals(candidate.Value, document)).Key;
        if (key is null)
            throw Refuse("(document handle)", "Kit can only read a loaded document in the verified target scope.");

        return WithInventory(open =>
        {
            RequireCurrent(open, key, document);
            var feature = FindPartFeature(document, name);
            if (feature is null)
            {
                var remaining = 5000;
                feature = WalkFeatures(document.FirstFeature(), name, depth: 0, ref remaining);
            }
            if (feature is not null)
                _borrowedFeatures.Add(feature);
            return feature;
        });
    }

    public void Dispose()
    {
        foreach (var feature in _borrowedFeatures)
            ComObjects.Release(feature);
        _borrowedFeatures.Clear();
    }

    private static Feature? FindPartFeature(ModelDoc2 document, string name)
    {
        if (document is not PartDoc part)
            return null;

        object? candidate;
        try { candidate = part.FeatureByName(name); }
        catch (COMException ex) when (ex.HResult is unchecked((int)0x80020003) or unchecked((int)0x80004001))
        {
            // This SolidWorks version does not implement the fast lookup.
            return null;
        }

        try
        {
            if (candidate is Feature feature && string.Equals(feature.Name, name, StringComparison.Ordinal))
            {
                candidate = null; // Transfer the reference to the job.
                return feature;
            }
            return null;
        }
        finally { ComObjects.Release(candidate); }
    }

    private Feature? WalkFeatures(object? item, string name, int depth, ref int remaining)
    {
        try
        {
            while (item is Feature feature && remaining > 0)
            {
                cancel.ThrowIfCancellationRequested();
                remaining--;
                if (string.Equals(feature.Name, name, StringComparison.Ordinal))
                {
                    item = null; // Transfer the reference to the job.
                    return feature;
                }

                if (depth < 4 && remaining > 0 &&
                    WalkFeatures(feature.GetFirstSubFeature(), name, depth + 1, ref remaining) is { } found)
                    return found;

                if (remaining == 0)
                    break;
                var next = depth == 0 ? feature.GetNextFeature() : feature.GetNextSubFeature();
                ComObjects.Release(item);
                item = next;
            }
            return null;
        }
        finally { ComObjects.Release(item); }
    }

    public T WithHidden<T>(SwPath path, Func<ModelDoc2, T> read) => WithDocument(path, read);

    public T WithDocument<T>(SwPath path, Func<ModelDoc2, T> read)
    {
        cancel.ThrowIfCancellationRequested();
        var key = Key(path.WindowsPath);
        if (!scope.LiveModels.TryGetValue(key, out var model))
            throw Refuse(path.WindowsPath, "Kit can only read a loaded document in the verified target scope.");
        return WithInventory(open =>
        {
            RequireCurrent(open, key, model);
            return read(model);
        });
    }

    public IReadOnlyList<DocInfo> OpenDocuments() => WithInventory(open =>
    {
        var active = App.ActiveDoc;
        try
        {
            var rows = new List<DocInfo>(scope.LiveModels.Count);
            foreach (var (key, model) in scope.LiveModels)
            {
                RequireCurrent(open, key, model);
                rows.Add(KitReader.DocumentInfo(model, (_, _) => ReferenceEquals(model, active)));
            }
            return rows;
        }
        finally { ComObjects.Release(active); }
    });

    public IReadOnlyList<RefInfo> References(SwPath path, Traverse traverse, bool search) =>
        WithDocument(path, _ => ReferencesFromBaseline(Key(path.WindowsPath), traverse, search));

    private List<RefInfo> ReferencesFromBaseline(string key, Traverse traverse, bool search)
    {
        var bySource = scope.Scope.References.Where(row => row.Live ==
            row.Source.StartsWith("doc:", StringComparison.OrdinalIgnoreCase))
            .ToLookup(row => row.Source, PathIdentity.Comparer);
        var rows = new List<RefInfo>();
        var seen = new HashSet<string>(PathIdentity.Comparer);
        var traversed = new HashSet<string>(PathIdentity.Comparer);
        var pending = new Queue<string>();
        pending.Enqueue(key);
        while (pending.TryDequeue(out var source))
        {
            if (!traversed.Add(source))
                continue;
            foreach (var reference in bySource[source])
            {
                cancel.ThrowIfCancellationRequested();
                var name = search ? reference.Resolved : reference.Recorded;
                if (string.IsNullOrEmpty(name))
                    continue;
                var exists = search || reference.RecordedFile is not null;
                if (seen.Add(name))
                    rows.Add(new(SwPath.From(name, CallerContext.Windows), DocTypes.FromPath(name), exists));
                if (traverse == Traverse.All && exists)
                    pending.Enqueue(search ? reference.Resolved : reference.RecordedFile!);
            }
        }
        return rows;
    }

    private T WithInventory<T>(Func<object?[], T> read)
    {
        cancel.ThrowIfCancellationRequested();
        var open = ComObjects.AsArray(App.GetDocuments());
        try { return read(open); }
        finally
        {
            foreach (var item in open)
                ComObjects.Release(item);
        }
    }

    private string Key(string path) => scope.TargetAliases.GetValueOrDefault(path, path);

    private void RequireCurrent(object?[] open, string key, ModelDoc2 model)
    {
        cancel.ThrowIfCancellationRequested();
        if (!open.Any(candidate => ReferenceEquals(candidate, model)))
            throw Refuse(key, "The verified model is no longer open.");
        RequireIdentity(key, model);
    }

    private void RequireIdentity(string key, ModelDoc2 model)
    {
        cancel.ThrowIfCancellationRequested();
        var path = model.GetPathName();
        var name = string.IsNullOrEmpty(path) ? "doc:" + model.GetTitle() : PathTranslator.NormalizeWindows(path);
        if (!PathIdentity.Comparer.Equals(Key(name), key))
            throw Refuse(key, "The verified model is no longer open under its original identity.");
    }

    private InvalidOperationException Refuse(string path, string evidence)
    {
        report(new("kitScopeRefused", path, evidence));
        return new($"{path}: {evidence}");
    }
}
