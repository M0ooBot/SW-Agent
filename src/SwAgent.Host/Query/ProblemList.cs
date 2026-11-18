using Microsoft.CodeAnalysis;

namespace SwAgent.Host.Query;

/// <summary>
/// Collects what a query is refused for, each construct or member once per line, in the order of
/// the agent's code.
/// </summary>
internal sealed class ProblemList
{
    private readonly List<QueryProblem> _items = [];
    private readonly HashSet<(string Name, int? Line)> _seen = [];

    /// <summary>How many problems were found.</summary>
    internal int Count => _items.Count;

    /// <summary>Adds a refused construct.</summary>
    /// <param name="name">The construct, as SPEC/01 §8.2 names it (<c>typeof</c>, <c>extern</c>, …).</param>
    /// <param name="location">Where it is, in the wrapper.</param>
    /// <param name="description">The sentence for the agent; by default "`name` is not allowed in a query".</param>
    internal void AddConstruct(string name, Location location, string? description = null) =>
        Add(name, description ?? $"`{name}` is not allowed in a query", location);

    /// <summary>Adds a member outside the allowlist.</summary>
    /// <param name="member">The member as bound.</param>
    /// <param name="location">Where the query reaches it, in the wrapper.</param>
    internal void AddMember(ISymbol member, Location location)
    {
        var name = QueryAllowlist.DisplayName(member);
        Add(name, name + " is not on the query allowlist", location);
    }

    /// <summary>The problems in the order of the agent's code (those with no place in it last).</summary>
    /// <returns>The problems.</returns>
    internal IEnumerable<QueryProblem> InCodeOrder() =>
        _items.OrderBy(p => p.Line ?? int.MaxValue).ThenBy(p => p.Column ?? int.MaxValue);

    private void Add(string name, string description, Location location)
    {
        var (line, column) = QuerySource.Locate(location);
        if (_seen.Add((name, line)))
            _items.Add(new QueryProblem(name, description, line, column));
    }
}
