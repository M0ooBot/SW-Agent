using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Host.Verification;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>Kit borrows already verified models for scripts without opening documents.</summary>
internal sealed class VerifiedScriptRuntime(ISldWorks app, int pid, CallerContext caller, VerifiedReadContext scope,
    Action<VerifiedReadFinding> report, CancellationToken cancel) : IScopedKitRuntime, IDisposable, IKitWalkHolder
{
    public IKitWalkHold? HoldWalk() => KitWalkHold.Take();

    public ISldWorks App => app;
    public CancellationToken Cancel => cancel;
    public CallerContext Caller => caller;

    private readonly List<(ModelDoc2 Model, Feature Feature)> _borrowedFeatures = [];
    private readonly TemporaryPartUi _ui = new(app, pid, scope.UiIdentities, scope.Notices, report, cancel);

    // Never by the active window: it is the user's, so with two matches it would decide which document a verified read reads.
    public ModelDoc2? FindOpenDocument(string titleSubstring) => WithInventory(open =>
    {
        var documents = new List<(ModelDoc2 Model, string Title, string Path)>();
        foreach (var (key, model) in scope.LiveModels)
        {
            if (!open.Any(item => ReferenceEquals(item, model)))
                continue;
            RequireIdentity(key, model);
            documents.Add((model, model.GetTitle(), model.GetPathName() ?? string.Empty));
        }
        return ChooseByTitle(documents, titleSubstring, path => KitPaths.FromSolidWorks(path)?.ToString(caller) ?? path);
    });

    /// <summary>
    /// The one document a title names: a single exact title match, with or without its model extension; else a single substring
    /// match; else null when nothing matches.
    /// </summary>
    /// <exception cref="KitArgumentException">Several documents match; the message names them.</exception>
    internal static T? ChooseByTitle<T>(IReadOnlyList<(T Model, string Title, string Path)> documents, string query, Func<string, string> show)
        where T : class
    {
        var exact = documents.Where(document => IsExactTitle(document.Title, document.Path, query)).ToArray();
        if (exact.Length == 1)
            return exact[0].Model;
        if (exact.Length > 1)
        {
            // Their titles are the same, so only the paths tell them apart.
            throw Ambiguous($"'{query}' is the title of several documents in the verified scope",
                exact.Select(document => document.Path.Length == 0 ? document.Title : show(document.Path)),
                "Use ctx.Sw.GetOpenDocumentByName with the path.");
        }

        var partial = documents.Where(document => document.Title.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (partial.Length > 1)
        {
            throw Ambiguous($"'{query}' matches several documents in the verified scope", partial.Select(document => document.Title),
                "Use the whole title, or ctx.Sw.GetOpenDocumentByName with the path.");
        }
        return partial.Length == 0 ? null : partial[0].Model;

        static KitArgumentException Ambiguous(string what, IEnumerable<string> names, string next) =>
            new($"{what}: {string.Join(", ", names.Order(StringComparer.OrdinalIgnoreCase))}. {next}", nameof(query));
    }

    // SolidWorks leaves the extension out of a title when Windows hides extensions; the file name restores it. A drawing's title
    // ("Part1 - Sheet1") is not its file name, so it is never taken for the part of the same name.
    internal static bool IsExactTitle(string title, string path, string query)
    {
        var file = System.IO.Path.GetFileName(path);
        var name = !HasModelExtension(title) && HasModelExtension(file) && Same(System.IO.Path.GetFileNameWithoutExtension(file), title)
            ? file
            : title;
        return Same(query, title) || Same(query, name) || HasModelExtension(name) && Same(query, System.IO.Path.GetFileNameWithoutExtension(name));

        static bool Same(string one, string other) => string.Equals(one, other, StringComparison.OrdinalIgnoreCase);

        static bool HasModelExtension(string value) =>
            System.IO.Path.GetExtension(value).ToUpperInvariant() is ".SLDPRT" or ".SLDASM" or ".SLDDRW";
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
