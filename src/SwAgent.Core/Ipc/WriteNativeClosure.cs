namespace SwAgent.Core.Ipc;

/// <summary>A closed native part and the direct on-disk references resolved at preflight.</summary>
public sealed record WriteClosureMember(string Path, WriteFileState State, IReadOnlyList<string> References);

/// <summary>The complete resolved scope of a closed native part edit, including its root.</summary>
public sealed record WriteNativeClosure(IReadOnlyList<WriteClosureMember> Members)
{
    /// <summary>Compares the exact ordered paths, fingerprints and dependency edges of two closures.</summary>
    public static bool Matches(WriteNativeClosure? left, WriteNativeClosure? right)
    {
        if (left is null || right is null)
            return left is null && right is null;
        var comparer = StringComparer.OrdinalIgnoreCase;
        return left.Members.Count == right.Members.Count && left.Members.Zip(right.Members).All(pair =>
            comparer.Equals(pair.First.Path, pair.Second.Path) && pair.First.State == pair.Second.State &&
            pair.First.References.SequenceEqual(pair.Second.References, comparer));
    }

    internal void ValidateLocator(string source, ulong volume)
    {
        if (Members is not { Count: > 0 } || Members[0]?.State is not { } rootState)
            throw Invalid();
        Validate(source, rootState, volume);
    }

    internal void Validate(string source, WriteFileState sourceState, ulong volume)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        if (Members is not { Count: >= 2 } ||
            Members.Any(member => member is null || string.IsNullOrWhiteSpace(member.Path) ||
                !Path.IsPathFullyQualified(member.Path) || !ClosedStepPlan.IsPartLeaf(Path.GetFileName(member.Path)) ||
                !ClosedStepPlan.IsFingerprint(member.State) || member.State.Identity.Volume != volume ||
                member.References is null || member.References.Any(string.IsNullOrWhiteSpace) ||
                member.References.Distinct(comparer).Count() != member.References.Count) ||
            !comparer.Equals(source, Members[0].Path) || Members[0].State != sourceState ||
            Members.Select(member => member.Path).Distinct(comparer).Count() != Members.Count ||
            Members.Select(member => member.State.Identity).Distinct().Count() != Members.Count)
            throw Invalid();

        var byPath = Members.ToDictionary(member => member.Path, comparer);
        var incoming = Members.ToDictionary(member => member.Path, _ => 0, comparer);
        foreach (var reference in Members.SelectMany(member => member.References))
        {
            if (!incoming.TryGetValue(reference, out var count))
                throw Invalid();
            incoming[reference] = count + 1;
        }

        if (incoming[source] != 0)
            throw Invalid();
        var ready = new Queue<string>();
        ready.Enqueue(source);
        var resolved = 0;
        while (ready.TryDequeue(out var path))
        {
            resolved++;
            foreach (var dependency in byPath[path].References)
            {
                if (--incoming[dependency] == 0)
                    ready.Enqueue(dependency);
            }
        }
        if (resolved != Members.Count)
            throw Invalid();
    }

    private static ArgumentException Invalid() =>
        new("The approved native part closure must contain distinct saved parts and a complete acyclic reference graph.");
}
