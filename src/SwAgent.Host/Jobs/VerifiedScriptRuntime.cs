using SolidWorks.Interop.sldworks;
using SwAgent.Core.Paths;
using SwAgent.Host.Verification;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>Kit borrows already verified models for scripts without opening documents.</summary>
internal sealed class VerifiedScriptRuntime(ISldWorks app, CallerContext caller, VerifiedReadContext scope,
    Action<VerifiedReadFinding> report, CancellationToken cancel) : IScopedKitRuntime
{
    public ISldWorks App => app;
    public CancellationToken Cancel => cancel;
    public CallerContext Caller => caller;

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
