namespace SwAgent.Host.Jobs;

/// <summary>Opaque references backed by leases on currently observed COM identities.</summary>
internal sealed class AgentDocumentReferences(Action<nint> retain, Action<nint> release) : IDisposable
{
    private readonly Dictionary<nint, string> _references = [];

    internal string For(nint identity)
    {
        if (_references.TryGetValue(identity, out var reference))
            return reference;
        reference = AgentDocuments.ReferencePrefix + Guid.NewGuid().ToString("N");
        retain(identity);
        _references.Add(identity, reference);
        return reference;
    }

    internal string[] RetireMissing(IReadOnlySet<nint> open)
    {
        var closed = new List<string>();
        foreach (var (identity, reference) in _references.Where(entry => !open.Contains(entry.Key)).ToArray())
        {
            _references.Remove(identity);
            release(identity);
            closed.Add(reference);
        }
        return [.. closed];
    }

    public void Dispose()
    {
        foreach (var identity in _references.Keys)
            release(identity);
        _references.Clear();
    }
}
