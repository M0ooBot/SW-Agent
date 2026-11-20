using SolidWorks.Interop.sldworks;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Internal;

namespace SwAgent.Host.Verification;

internal sealed record ReadTarget(string Identity, string? File, Guid? OpenIdentity);
internal sealed record ReadReference(string Source, string Name, string Recorded, string Resolved);
internal sealed record ReadScope(ReadTarget[] Targets, HashSet<string> Inputs, ReadReference[] References)
{
    internal static ReadScope Resolve(ISldWorks app, IReadOnlyList<string> targets, UiDocument[] inventory,
        CallerContext caller, CancellationToken cancel)
    {
        if (targets.Count == 0)
            throw new InvalidOperationException("Supply at least one explicit target.");

        var resolved = new List<ReadTarget>();
        foreach (var target in targets)
        {
            cancel.ThrowIfCancellationRequested();
            if (target.StartsWith("doc:", StringComparison.OrdinalIgnoreCase))
            {
                var matches = inventory.Where(doc => string.IsNullOrEmpty(doc.Path) &&
                    PathIdentity.Comparer.Equals(doc.Title, target[4..])).ToArray();
                if (matches.Length != 1)
                    throw new InvalidOperationException($"'{target}' must identify one untitled document in this SolidWorks session.");
                resolved.Add(new("doc:" + matches[0].Title, null, matches[0].Identity));
            }
            else
            {
                var path = Canonical(PathTranslator.ToWindows(target, caller.ToCallerInfo()));
                if (DocTypes.FromPath(path) == DocType.Other)
                    throw new InvalidOperationException($"'{target}' is not a SolidWorks model path.");
                if (!File.Exists(path))
                    throw new InvalidOperationException($"The target '{target}' does not exist or cannot be inspected.");
                resolved.Add(new(path, path, null));
            }
        }

        var distinct = resolved.DistinctBy(target => target.Identity, PathIdentity.Comparer).ToArray();
        var inputs = new HashSet<string>(PathIdentity.Comparer);
        var references = new List<ReadReference>();
        var pending = new Queue<string>(distinct.Select(target => target.File).OfType<string>());
        VisitOpenTargets();
        while (pending.TryDequeue(out var file))
        {
            cancel.ThrowIfCancellationRequested();
            if (!inputs.Add(file))
                continue;
            if (inputs.Count > 100_000)
                throw new InvalidOperationException("The input reference inventory exceeded 100,000 files.");
            var recorded = ReadPairs(app.GetDocumentDependencies2(file, false, false, false), file);
            var found = ReadPairs(Search(file), file);
            if (recorded.Length == 0 && found.Length == 0 &&
                ComObjects.AsStrings(app.VersionHistory(file)).Length == 0)
                throw new InvalidOperationException($"SolidWorks could not validate the dependency inventory of '{file}'.");
            ResolvePairs(file, recorded, found);
        }

        return new(distinct, inputs, references.OrderBy(row => row.Source, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.Recorded, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.Resolved, StringComparer.OrdinalIgnoreCase).ToArray());

        void VisitOpenTargets()
        {
            var open = ComObjects.AsArray(app.GetDocuments());
            try
            {
                foreach (var item in open)
                {
                    if (item is not ModelDoc2 model)
                        throw new InvalidOperationException("An open document could not be inspected for dependencies.");
                    var path = model.GetPathName();
                    var identity = string.IsNullOrEmpty(path) ? "doc:" + model.GetTitle() : Canonical(path);
                    if (distinct.Any(target => PathIdentity.Comparer.Equals(target.Identity, identity)))
                        ResolvePairs(identity, ReadLivePairs(model, identity), []);
                }
            }
            finally
            {
                foreach (var item in open)
                    ComObjects.Release(item);
            }
        }

        object? Search(string file)
        {
            var before = app.GetCurrentWorkingDirectory();
            try { return app.GetDocumentDependencies2(file, false, true, false); }
            finally
            {
                var after = app.GetCurrentWorkingDirectory();
                if (!PathIdentity.Comparer.Equals(before, after) &&
                    (!PathIdentity.Comparer.Equals(Path.GetDirectoryName(file), after) ||
                     !app.SetCurrentWorkingDirectory(before) ||
                     !PathIdentity.Comparer.Equals(before, app.GetCurrentWorkingDirectory())))
#pragma warning disable CA2219 // An uncertain restoration must refuse preflight, even after a search failure.
                    throw new InvalidOperationException($"The reference search for '{file}' left an uncertain working directory.");
#pragma warning restore CA2219
            }
        }

        void ResolvePairs(string source, (string Name, string Path)[] recorded, (string Name, string Path)[] searched)
        {
            foreach (var name in recorded.Select(row => row.Name).Concat(searched.Select(row => row.Name))
                         .Distinct(PathIdentity.Comparer))
            {
                cancel.ThrowIfCancellationRequested();
                var originals = recorded.Where(row => PathIdentity.Comparer.Equals(row.Name, name)).Select(row => row.Path).ToArray();
                var alternatives = searched.Where(row => PathIdentity.Comparer.Equals(row.Name, name)).Select(row => row.Path).ToArray();
                var resolvedSearch = alternatives.Where(File.Exists).Select(Canonical).Distinct(PathIdentity.Comparer).ToArray();
                foreach (var original in originals.DefaultIfEmpty(string.Empty))
                {
                    var recordedFile = File.Exists(original) ? Canonical(original) : null;
                    if (recordedFile is null && resolvedSearch.Length != 1)
                        throw new InvalidOperationException($"'{source}' has an unresolved dependency '{name}' ({original}).");
                    if (recordedFile is not null)
                        pending.Enqueue(recordedFile);
                    foreach (var file in resolvedSearch)
                        pending.Enqueue(file);
                    foreach (var resolvedFile in resolvedSearch.DefaultIfEmpty(recordedFile!))
                        references.Add(new(source, name, original, resolvedFile));
                }
            }
        }
    }

    internal static (string Name, string Path)[] ReadLivePairs(ModelDoc2 model, string identity)
    {
        var extension = model.Extension;
        try { return ReadPairs(extension.GetDependencies(false, false, false, true, false), identity); }
        finally { ComObjects.Release(extension); }
    }

    private static (string Name, string Path)[] ReadPairs(object? raw, string source)
    {
        var values = ComObjects.AsStrings(raw);
        if ((values.Length & 1) != 0 || raw is not null && raw is not Array)
            throw new InvalidOperationException($"SolidWorks returned an incomplete dependency inventory for '{source}'.");
        var pairs = new List<(string Name, string Path)>(values.Length / 2);
        for (var index = 0; index < values.Length; index += 2)
        {
            if (string.IsNullOrWhiteSpace(values[index]))
                throw new InvalidOperationException($"SolidWorks did not identify a dependency of '{source}'.");
            if (values[index].Contains('^', StringComparison.Ordinal))
                throw new InvalidOperationException($"The embedded dependency '{values[index]}' of '{source}' could not be independently identified.");
            pairs.Add((values[index], values[index + 1]));
        }
        return pairs.ToArray();
    }

    internal static string Canonical(string path)
    {
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' ||
            !Path.IsPathFullyQualified(path))
            throw new InvalidOperationException($"'{path}' is not on a supported local model volume.");
        var result = PathCanonicalizer.Windows.ResolveForGate(path);
        if (!result.Complete || result.Path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidOperationException($"Could not identify '{path}': {result.Problem}");
        return result.Path;
    }
}
