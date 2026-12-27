using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Host.Verification;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>Kit borrows already verified models for scripts without opening documents.</summary>
internal sealed class VerifiedScriptRuntime(ISldWorks app, int pid, CallerContext caller, VerifiedReadContext scope,
    Action<VerifiedReadFinding> report, CancellationToken cancel) : IScopedKitRuntime, IDisposable
{
    public ISldWorks App => app;
    public CancellationToken Cancel => cancel;
    public CallerContext Caller => caller;

    private readonly List<(ModelDoc2 Model, Feature Feature)> _borrowedFeatures = [];
    private readonly TemporaryPartUi _ui = new(app, pid, scope.UiIdentities, scope.Notices, report, cancel);

    // Never by the active window: it is the user's, so with two matches it would decide which document a verified read reads.
    public ModelDoc2? FindOpenDocument(string titleSubstring) => WithInventory(open =>
    {
        var matches = new List<(ModelDoc2 Model, string Title)>();
        foreach (var (key, model) in scope.LiveModels)
        {
            if (!open.Any(item => ReferenceEquals(item, model)))
                continue;
            RequireIdentity(key, model);
            var title = model.GetTitle();
            if (title.Contains(titleSubstring, StringComparison.OrdinalIgnoreCase))
                matches.Add((model, title));
        }
        if (matches.Count > 1)
        {
            throw new KitArgumentException(
                $"'{titleSubstring}' matches several documents in the verified scope: " +
                $"{string.Join(", ", matches.Select(match => match.Title).Order(StringComparer.OrdinalIgnoreCase))}. " +
                "Use more of the title, or ctx.Sw.GetOpenDocumentByName with the path.", nameof(titleSubstring));
        }
        return matches.Count == 0 ? null : matches[0].Model;
    });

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
            feature ??= FeatureLookup.Walk(document, name, cancel);
            if (feature is not null)
                _borrowedFeatures.Add((document, feature));
            return feature;
        });
    }

    public void WithTemporaryUi(ModelDoc2 document, Feature? feature, int mark, Action read)
    {
        cancel.ThrowIfCancellationRequested();
        var key = scope.LiveModels.FirstOrDefault(candidate => ReferenceEquals(candidate.Value, document)).Key;
        if (key is null)
            throw Refuse("(document handle)", "Kit can only borrow the UI of a loaded document in the verified target scope.");
        if (feature is not null && !_borrowedFeatures.Any(candidate =>
            ReferenceEquals(candidate.Model, document) && ReferenceEquals(candidate.Feature, feature)))
            throw Refuse(key, "Borrow the feature from this document through Kit.Features.FindByName.");

        WithInventory(open =>
        {
            RequireCurrent(open, key, document);
            _ui.Run(document, feature, mark, read);
            return 0;
        });
    }

    public void Dispose()
    {
        foreach (var (_, feature) in _borrowedFeatures)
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
