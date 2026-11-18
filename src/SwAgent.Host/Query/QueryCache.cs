using System.Diagnostics;

namespace SwAgent.Host.Query;

/// <summary>
/// The compiled-query cache (SPEC/01 §8.2): least recently used, 50 entries by default, keyed by
/// SHA-256 of the Kit version and the code. An evicted query's context is unloaded once no
/// <see cref="QueryCompileResult"/> holds it any more. Only successful compilations are kept.
/// Thread-safe; compilation runs outside the lock.
/// </summary>
internal sealed class QueryCache : IDisposable
{
    /// <summary>The default number of compiled queries kept.</summary>
    internal const int DefaultCapacity = 50;

    private readonly QueryCompiler _compiler;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, LinkedListNode<CompiledQuery>> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<CompiledQuery> _recency = new(); // first: most recently used
    private bool _disposed;

    /// <summary>A cache over <paramref name="compiler"/>.</summary>
    /// <param name="compiler">Compiles what is not cached.</param>
    /// <param name="capacity">How many compiled queries to keep.</param>
    internal QueryCache(QueryCompiler compiler, int capacity = DefaultCapacity)
    {
        ArgumentNullException.ThrowIfNull(compiler);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _compiler = compiler;
        Capacity = capacity;
    }

    /// <summary>How many compiled queries are kept.</summary>
    internal int Capacity { get; }

    /// <summary>Called after a compilation, before the result is cached; lets tests act in that window.</summary>
    internal Action<QueryCompileResult>? AfterCompileForTesting { get; init; }

    /// <summary>How many compiled queries are cached now.</summary>
    internal int Count
    {
        get
        {
            lock (_gate)
                return _entries.Count;
        }
    }

    /// <summary>
    /// The compiled query for <paramref name="code"/>: from the cache, or compiled and cached.
    /// Dispose the result when the job is done with it.
    /// </summary>
    /// <param name="code">The agent's code.</param>
    /// <param name="cancellationToken">Cancels compilation (<see cref="OperationCanceledException"/>).</param>
    /// <returns>The compiled query, or why it did not compile.</returns>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    internal QueryCompileResult GetOrCompile(string code, CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        var key = _compiler.KeyFor(code);
        if (TryHold(key) is { } cached)
            return QueryCompileResult.Compiled(cached, fromCache: true, Stopwatch.GetElapsedTime(started));

        var result = _compiler.Compile(code, key, cancellationToken);
        if (!result.Succeeded)
            return result;

        AfterCompileForTesting?.Invoke(result);
        List<CompiledQuery> evicted = [];
        CompiledQuery? racedIn = null;
        bool disposed;
        lock (_gate)
        {
            disposed = _disposed;
            if (disposed)
            {
                // Disposed while compiling: nothing is cached; the result is released below.
            }
            else if (_entries.TryGetValue(key, out var existing))
            {
                // Another thread compiled the same code meanwhile: keep its copy, drop ours.
                _recency.Remove(existing);
                _recency.AddFirst(existing);
                existing.Value.AddHold();
                racedIn = existing.Value;
            }
            else
            {
                result.Query.AddHold(); // the cache's own hold
                _entries.Add(key, _recency.AddFirst(result.Query));
                while (_entries.Count > Capacity)
                {
                    var oldest = _recency.Last!;
                    _recency.RemoveLast();
                    _entries.Remove(oldest.Value.Key);
                    evicted.Add(oldest.Value);
                }
            }
        }

        foreach (var query in evicted)
            query.ReleaseHold();
        if (disposed)
        {
            result.Dispose();
            throw new ObjectDisposedException(GetType().FullName);
        }
        if (racedIn is null)
            return result;
        result.Dispose();
        return QueryCompileResult.Compiled(racedIn, fromCache: true, Stopwatch.GetElapsedTime(started));
    }

    /// <summary>Drops every cached query (each unloads once no result holds it).</summary>
    internal void Clear()
    {
        List<CompiledQuery> released;
        lock (_gate)
        {
            released = [.. _recency];
            _entries.Clear();
            _recency.Clear();
        }
        foreach (var query in released)
            query.ReleaseHold();
    }

    /// <summary>Drops every cached query; the cache cannot be used afterwards.</summary>
    public void Dispose()
    {
        lock (_gate)
            _disposed = true;
        Clear();
    }

    private CompiledQuery? TryHold(string key)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_entries.TryGetValue(key, out var node))
                return null;
            _recency.Remove(node);
            _recency.AddFirst(node);
            node.Value.AddHold();
            return node.Value;
        }
    }
}
