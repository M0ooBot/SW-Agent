using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Reads the as-saved and resolved dependency graph of a closed set of native parts.</summary>
internal static class ClosedPartReferenceGraph
{
    internal sealed record Node(string Path, string[] References);

    internal static IReadOnlyList<Node> Inspect(ISldWorks app, string root, CancellationToken cancel)
    {
        var paths = new HashSet<string>(PathIdentity.Comparer) { root };
        var pending = new Queue<string>();
        pending.Enqueue(root);
        var nodes = new List<Node>();
        while (pending.TryDequeue(out var path))
        {
            cancel.ThrowIfCancellationRequested();
            var references = ReadDirect(app, path);
            nodes.Add(new(path, references));
            foreach (var reference in references)
                if (paths.Add(reference))
                    pending.Enqueue(reference);
        }

        var transitive = Read(app, root, traverse: true, search: false);
        RequireSameReferences(root, transitive, Read(app, root, traverse: true, search: true));
        if (!transitive.ToHashSet(PathIdentity.Comparer).SetEquals(nodes.Skip(1).Select(node => node.Path)))
            throw new IOException($"The direct and transitive reference inventories for '{root}' differ.");
        return nodes;
    }

    internal static WriteNativeClosure? Fingerprint(ISldWorks app, string root, CancellationToken cancel,
        IReadOnlyList<Node>? previouslyObserved = null)
    {
        var initial = previouslyObserved ?? Inspect(app, root, cancel);
        if (initial.Count == 1)
            return null;

        foreach (var node in initial)
        {
            cancel.ThrowIfCancellationRequested();
            WritePreflight.RequireFileAvailable(node.Path);
        }

        using var observer = FileWriteObservation.Arm(initial.Select(node => node.Path), cancel);
        observer.CaptureBaseline(cancel);
        var members = new List<WriteClosureMember>(initial.Count);
        foreach (var node in initial)
        {
            cancel.ThrowIfCancellationRequested();
            var measured = FileFingerprint.Read(node.Path);
            members.Add(new(node.Path, new(StepOutputInventory.Wire(measured.Identity), measured.Length, measured.Sha256), node.References));
        }
        RequireGraph(root, Inspect(app, root, cancel), members);
        if (observer.Verify(cancel) is { Count: > 0 } findings)
            throw new IOException($"The native dependency closure changed during preflight at '{findings[0].Path}'.");
        return new(members);
    }

    internal static string[] ReadDirect(ISldWorks app, string path)
    {
        var saved = Read(app, path, traverse: false, search: false);
        RequireSameReferences(path, saved, Read(app, path, traverse: false, search: true));
        return saved;
    }

    internal static void RequireGraph(string root, IReadOnlyList<Node> actual, IReadOnlyList<WriteClosureMember> expected)
    {
        if (!actual.Select(node => node.Path).SequenceEqual(expected.Select(node => node.Path), PathIdentity.Comparer))
        {
            var actualPaths = actual.Select(node => node.Path).ToHashSet(PathIdentity.Comparer);
            var expectedPaths = expected.Select(node => node.Path).ToHashSet(PathIdentity.Comparer);
            var missing = expectedPaths.Except(actualPaths, PathIdentity.Comparer);
            var unexpected = actualPaths.Except(expectedPaths, PathIdentity.Comparer);
            throw new IOException($"The native reference closure of '{root}' differs from the approved scope. " +
                $"Missing: [{string.Join(", ", missing)}]. Unexpected: [{string.Join(", ", unexpected)}].");
        }
        foreach (var pair in actual.Zip(expected))
            RequireSameReferences(pair.First.Path, pair.Second.References, pair.First.References);
    }

    internal static void RequireRootReferences(ISldWorks app, string root, WriteNativeClosure closure, CancellationToken cancel)
    {
        var expected = closure.Members.ToArray();
        expected[0] = expected[0] with { Path = root };
        RequireGraph(root, Inspect(app, root, cancel), expected);
    }

    internal static bool Matches(WriteFileState expected, FileFingerprint actual) =>
        actual.Identity == ClosedStepAct.Identity(expected.Identity) && actual.Length == expected.Length &&
        string.Equals(actual.Sha256, expected.Sha256, StringComparison.OrdinalIgnoreCase);

    internal static void RequireSameReferences(string file, IReadOnlyList<string> expected, IReadOnlyList<string> actual)
    {
        if (!expected.SequenceEqual(actual, PathIdentity.Comparer))
        {
            var changed = expected.Except(actual, PathIdentity.Comparer).Concat(actual.Except(expected, PathIdentity.Comparer));
            throw new IOException($"The resolved references for '{file}' differ at {string.Join(", ", changed)}.");
        }
    }

    private static string[] Read(ISldWorks app, string path, bool traverse, bool search)
    {
        var value = app.GetDocumentDependencies2(path, traverse, search, false);
        if (value is null or object[] { Length: 0 })
            return [];
        if (value is not object[] rows || rows.Length % 2 != 0 ||
            rows.Any(row => row is not string { Length: > 0 }))
            throw new IOException($"The native reference inventory for '{path}' could not be read.");

        var found = new HashSet<string>(PathIdentity.Comparer);
        for (var index = 1; index < rows.Length; index += 2)
        {
            var declared = (string)rows[index];
            if (!Path.IsPathFullyQualified(declared) || !ClosedStepPlan.IsPartLeaf(Path.GetFileName(declared)))
                throw new IOException($"'{path}' references unsupported native dependency '{declared}'.");
            var canonical = WritePreflight.ResolveDeclaredPath(declared, "Native dependency");
            if (!File.Exists(canonical))
                throw new IOException($"'{path}' references missing or unreadable native dependency '{canonical}'.");
            found.Add(canonical);
        }
        return [.. found.Order(PathIdentity.Comparer)];
    }
}
