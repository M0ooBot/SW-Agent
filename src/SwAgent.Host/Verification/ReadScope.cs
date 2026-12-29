using SolidWorks.Interop.sldworks;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Host.Documents;
using SwAgent.Host.Journal;
using SwAgent.Internal;

namespace SwAgent.Host.Verification;

internal sealed record ReadTarget(string Identity, string? File, Guid? OpenIdentity);
internal sealed record ReadReference(string Source, string Name, string Recorded, string Resolved, string? RecordedFile = null, bool Live = false);
internal sealed record ReadScope(ReadTarget[] Targets, HashSet<string> Inputs, ReadReference[] References, LiveOccurrence[] Occurrences)
{
    internal IReadOnlyDictionary<string, string> TargetAliases { get; init; } =
        new Dictionary<string, string>(PathIdentity.Comparer);

    internal static ReadScope Resolve(ISldWorks app, IReadOnlyList<string> targets, UiDocument[] inventory,
        UiDocumentScope identities, CallerContext caller, CancellationToken cancel, bool allowOpenTargets = true)
    {
        if (targets.Count == 0)
            throw new InvalidOperationException("Supply at least one explicit target.");

        var resolved = new List<ReadTarget>();
        var aliases = new Dictionary<string, string>(PathIdentity.Comparer);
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
                var supplied = PathTranslator.ToWindows(target, caller.ToCallerInfo());
                var path = Canonical(supplied);
                if (aliases.TryGetValue(supplied, out var previous) && !PathIdentity.Comparer.Equals(previous, path))
                    throw new InvalidOperationException($"The identity of target '{target}' changed during resolution.");
                aliases[supplied] = path;
                var type = DocTypes.FromPath(path);
                if (type == DocType.Other)
                    throw new InvalidOperationException($"'{target}' is not a SolidWorks model path.");
                RequireLoadedSource(type, target);
                if (!File.Exists(path))
                    throw new InvalidOperationException($"The target '{target}' does not exist or cannot be inspected.");
                resolved.Add(new(path, path, null));
            }
        }

        var distinct = resolved.DistinctBy(target => target.Identity, PathIdentity.Comparer).ToArray();
        if (!allowOpenTargets)
        {
            var openFiles = inventory.Where(document => !string.IsNullOrEmpty(document.Path))
                .Select(document => Canonical(document.Path)).ToHashSet(PathIdentity.Comparer);
            var openTarget = distinct.FirstOrDefault(candidate => candidate.OpenIdentity is not null || openFiles.Contains(candidate.Identity));
            if (openTarget is not null)
            {
                var name = openTarget.File is null ? openTarget.Identity
                    : PathTranslator.ToCaller(openTarget.File, caller.ToCallerInfo(), new WindowsPathSystem());
                throw new InvalidOperationException($"'{name}' is open, but this script requires its targets to be closed.");
            }
        }
        var inputs = new HashSet<string>(PathIdentity.Comparer);
        var references = new List<ReadReference>();
        var pending = new Queue<string>(distinct.Select(target => target.File).OfType<string>());
        var occurrences = new List<LiveOccurrence>();
        var open = ComObjects.AsArray(app.GetDocuments());
        try
        {
            var openByPath = open.Select(item =>
            {
                if (item is not ModelDoc2 model)
                    throw new InvalidOperationException("An open document could not be inspected for dependencies.");
                var identity = identities.Identify(model);
                var key = string.IsNullOrEmpty(identity.Path) ? "doc:" + identity.Title : Canonical(identity.Path);
                return (Identity: identity, Key: key, Model: model);
            }).ToLookup(entry => entry.Key, PathIdentity.Comparer);
            foreach (var target in distinct.Where(target => target.File is null))
                VisitLive(target.Identity);
            while (pending.TryDequeue(out var file))
            {
                cancel.ThrowIfCancellationRequested();
                JobCommandScope.Between();
                if (!inputs.Add(file))
                    continue;
                if (inputs.Count > 100_000)
                    throw new InvalidOperationException("The input reference inventory exceeded 100,000 files.");
                VisitLive(file);
                ReadStageTrace.Mark("scope.dependencies", file);
                var recorded = ReadPairs(app.GetDocumentDependencies2(file, false, false, false), file);
                ReadStageTrace.Mark("scope.search", file);
                var found = ReadPairs(Search(file), file);
                if (recorded.Length == 0 && found.Length == 0 &&
                    Traced("scope.versionHistory", file, () => ReadStrings(app.VersionHistory(file), file)).Length == 0)
                    throw SafetyRules.Attach(new InvalidOperationException($"SolidWorks could not validate the dependency inventory of '{file}'."), SafetyRules.ProofReadDependencyInventory);
                ResolvePairs(file, recorded, found);
            }
            ReadStageTrace.Mark("scope.comparable");
            LiveReferenceInventory.RequireComparable(occurrences, inventory.Select(doc => doc.Identity).ToHashSet());
            RequireLoadedEdges(references, occurrences,
                openByPath.ToDictionary(group => group.Key,
                    group => group.Select(entry => entry.Identity.Identity).ToArray(), PathIdentity.Comparer));

            void VisitLive(string file)
            {
                var matches = openByPath[file].ToArray();
                if (matches.Length > 1)
                    throw new InvalidOperationException($"Multiple loaded documents identify '{file}'.");
                if (matches.Length == 0)
                    return;
                var model = matches[0].Model;
                RequireLoadedSource(DocTypes.FromSolidWorks(model.GetType()), file);
                ReadStageTrace.Mark("scope.liveDependencies", file);
                ResolvePairs(file, ReadLivePairs(model, file), [], live: true);
                if (model is not AssemblyDoc)
                    return;
                ReadStageTrace.Mark("scope.componentTree", file);
                var tree = LiveReferenceInventory.Read(model, file, identities, cancel);
                occurrences.AddRange(tree);
                foreach (var occurrence in tree)
                    pending.Enqueue(occurrence.Path);
            }
        }
        finally
        {
            foreach (var item in open)
                ComObjects.Release(item);
        }

        return new(distinct, inputs, references.OrderBy(row => row.Source, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.Recorded, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.Resolved, StringComparer.OrdinalIgnoreCase).ToArray(),
            occurrences.OrderBy(row => row.Owner, StringComparer.OrdinalIgnoreCase)
                .ThenBy(row => row.Name, StringComparer.Ordinal).ThenBy(row => row.Path, StringComparer.OrdinalIgnoreCase)
                .ThenBy(row => row.Configuration, StringComparer.Ordinal).ThenBy(row => row.Model)
                .ThenBy(row => row.Suppression).ToArray()) { TargetAliases = aliases };

        object? Search(string file)
        {
            var before = app.GetCurrentWorkingDirectory();
            try { return app.GetDocumentDependencies2(file, false, true, false); }
            finally
            {
                var after = app.GetCurrentWorkingDirectory();
                if (!PathIdentity.Comparer.Equals(before, after) &&
                    (!PathIdentity.Comparer.Equals(Path.GetDirectoryName(file), after) ||
                     !PutBack(before) ||
                     !PathIdentity.Comparer.Equals(before, app.GetCurrentWorkingDirectory())))
#pragma warning disable CA2219 // An uncertain restoration must refuse preflight, even after a search failure.
                    throw new InvalidOperationException($"The reference search for '{file}' left an uncertain working directory.");
#pragma warning restore CA2219
            }
        }

        // A setting, not a read: outside the read job's CommandInProgress.
        bool PutBack(string directory)
        {
            using var aside = JobCommandScope.Aside();
            return app.SetCurrentWorkingDirectory(directory);
        }

        void ResolvePairs(string source, (string Name, string Path)[] recorded, (string Name, string Path)[] searched, bool live = false)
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
                        throw SafetyRules.Attach(new InvalidOperationException($"'{source}' has an unresolved dependency '{name}' ({original})."), SafetyRules.ProofReadDependencyUnresolved);
                    if (recordedFile is not null)
                        pending.Enqueue(recordedFile);
                    foreach (var file in resolvedSearch)
                        pending.Enqueue(file);
                    foreach (var resolvedFile in resolvedSearch.DefaultIfEmpty(recordedFile!))
                        references.Add(new(source, name, original, resolvedFile, recordedFile, live));
                }
            }
        }
    }

    private static T Traced<T>(string stage, string detail, Func<T> read)
    {
        ReadStageTrace.Mark(stage, detail);
        return read();
    }

    internal static void RequireLoadedSource(DocType type, string source)
    {
        if (type == DocType.Drawing)
            throw SafetyRules.Attach(new InvalidOperationException($"The referenced view configurations across sheets of drawing '{source}' are unavailable."), SafetyRules.ScopeReadDrawing);
    }

    internal static void RequireLoadedEdges(IEnumerable<ReadReference> references, IEnumerable<LiveOccurrence> occurrences,
        IReadOnlyDictionary<string, Guid[]> loaded)
    {
        var direct = occurrences.Where(item => item.Direct && item.Model is not null)
            .ToLookup(item => item.Owner, PathIdentity.Comparer);
        foreach (var edge in references)
        {
            if (!loaded.ContainsKey(edge.Source))
                continue;
            CheckEndpoint(edge.Resolved);
            if (edge.RecordedFile is { } recorded && !PathIdentity.Comparer.Equals(recorded, edge.Resolved))
                CheckEndpoint(recorded);

            void CheckEndpoint(string path)
            {
                if (!loaded.TryGetValue(path, out var models))
                    return;
                if (models.Length != 1 || !direct[edge.Source].Any(occurrence =>
                    occurrence.Model == models[0] && PathIdentity.Comparer.Equals(occurrence.Path, path)))
                    throw SafetyRules.Attach(new InvalidOperationException($"Loaded reference '{path}' from '{edge.Source}' has no proven occurrence configuration."), SafetyRules.ProofReadDependencyConfiguration);
            }
        }
    }

    internal static (string Name, string Path)[] ReadLivePairs(ModelDoc2 model, string identity)
    {
        var extension = model.Extension;
        try { return ReadPairs(extension.GetDependencies(false, false, false, true, false), identity); }
        finally { ComObjects.Release(extension); }
    }

    internal static (string Name, string Path)[] ReadPairs(object? raw, string source)
    {
        var values = ReadStrings(raw, source);
        if ((values.Length & 1) != 0)
            throw SafetyRules.Attach(new InvalidOperationException($"SolidWorks returned an incomplete dependency inventory for '{source}'."), SafetyRules.ProofReadDependencyMalformed);
        var pairs = new List<(string Name, string Path)>(values.Length / 2);
        for (var index = 0; index < values.Length; index += 2)
        {
            if (string.IsNullOrWhiteSpace(values[index]))
                throw SafetyRules.Attach(new InvalidOperationException($"SolidWorks did not identify a dependency of '{source}'."), SafetyRules.ProofReadDependencyMalformed);
            if (values[index].Contains('^', StringComparison.Ordinal))
                throw SafetyRules.Attach(new InvalidOperationException($"The embedded dependency '{values[index]}' of '{source}' could not be independently identified."), SafetyRules.ProofReadEmbeddedDependency);
            pairs.Add((values[index], values[index + 1]));
        }
        return pairs.ToArray();
    }

    private static string[] ReadStrings(object? raw, string source) => raw switch
    {
        null => [],
        object[] array when array.All(value => value is string) => array.Cast<string>().ToArray(),
        _ => throw SafetyRules.Attach(new InvalidOperationException($"SolidWorks returned a malformed string array for '{source}'."), SafetyRules.ProofReadDependencyMalformed),
    };

    internal bool SameTopology(ReadScope other) =>
        Targets.SequenceEqual(other.Targets) && Inputs.SetEquals(other.Inputs) &&
        References.SequenceEqual(other.References) && Occurrences.SequenceEqual(other.Occurrences) &&
        TargetAliases.Count == other.TargetAliases.Count && TargetAliases.All(entry =>
            other.TargetAliases.TryGetValue(entry.Key, out var identity) && PathIdentity.Comparer.Equals(entry.Value, identity));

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
