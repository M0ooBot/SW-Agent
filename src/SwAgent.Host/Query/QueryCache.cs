using System.Diagnostics;

namespace SwAgent.Host.Query;

/// <summary>
/// The compiled-query cache (SPEC/01 §8.2): least recently used, keyed by SHA-256 of the Kit
/// version and the code, bounded both by count (50 by default) and by the total size of the
/// cached assemblies (64 MiB by default); a single assembly larger than 4 MiB is never cached
/// (its result still runs, and unloads when disposed). An evicted query's context is unloaded
/// once no <see cref="QueryCompileResult"/> holds it any more. Only successful compilations are
/// kept. Thread-safe; compilation runs outside the lock.
/// </summary>
internal sealed class QueryCache : IDisposable
{
    /// <summary>The default number of compiled queries kept.</summary>
    internal const int DefaultCapacity = 50;

    /// <summary>The default limit on the total size of the cached assemblies (and their PDBs).</summary>
    internal const long DefaultMaxTotalBytes = 64L * 1024 * 1024;

    /// <summary>The default limit on one cached assembly (and its PDB); larger ones are not cached.</summary>
    internal const long DefaultMaxEntryBytes = 4L * 1024 * 1024;

    private readonly QueryCompiler _compiler;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, LinkedListNode<CompiledQuery>> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<CompiledQuery> _recency = new(); // first: most recently used
    private bool _disposed;
    private long _totalBytes;

    /// <summary>A cache over <paramref name="compiler"/>.</summary>
    /// <param name="compiler">Compiles what is not cached.</param>
    /// <param name="capacity">How many compiled queries to keep.</param>
    /// <param name="maxTotalBytes">The most bytes of assemblies to keep in all.</param>
    /// <param name="maxEntryBytes">The largest assembly to keep; larger ones are not cached.</param>
    internal QueryCache(QueryCompiler compiler, int capacity = DefaultCapacity, long maxTotalBytes = DefaultMaxTotalBytes, long maxEntryBytes = DefaultMaxEntryBytes)
    {
        ArgumentNullException.ThrowIfNull(compiler);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEntryBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxTotalBytes, maxEntryBytes);
        _compiler = compiler;
        Capacity = capacity;
        MaxTotalBytes = maxTotalBytes;
        MaxEntryBytes = maxEntryBytes;
    }

    /// <summary>The compiler behind the cache (the worker warms it at start).</summary>
    internal QueryCompiler Compiler => _compiler;

    /// <summary>How many compiled queries are kept.</summary>
    internal int Capacity { get; }

    /// <summary>The most bytes of assemblies kept in all.</summary>
    internal long MaxTotalBytes { get; }

    /// <summary>The largest assembly kept.</summary>
    internal long MaxEntryBytes { get; }

    /// <summary>The total size of the cached assemblies now.</summary>
    internal long TotalBytes
    {
        get
        {
            lock (_gate)
                return _totalBytes;
        }
    }

    /// <summary>Called after a compilation, before the result is cached; lets tests act in that window.</summary>
    internal Action<QueryCompileResult>? AfterCompileForTesting { get; init; }

    /// <summary>Whether scripts compiled from now on time their SolidWorks and Kit calls.</summary>
    internal Func<bool> TimeScriptCalls { get; init; } = () => true;

    /// <summary>Told, for each script, whether its calls are timed; a line for the worker log.</summary>
    internal Action<string>? ScriptCallsLog { get; init; }

    private void LogCalls(CompiledQuery query, string how)
    {
        // Only a script's calls are ever timed; a query's mode is left at its default and says nothing.
        if (query.Contract == CompileContract.Script)
            ScriptCallsLog?.Invoke(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{query.Key[..16]} {query.Calls}, {how}, prepared in {query.PrepareTime.TotalMilliseconds:0} ms"));
    }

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
    internal QueryCompileResult GetOrCompile(string code, CancellationToken cancellationToken = default) =>
        GetOrCompile(code, CompileContract.Query, cancellationToken);

    internal QueryCompileResult GetOrCompileScript(string code, CancellationToken cancellationToken = default) =>
        GetOrCompile(code, CompileContract.Script, cancellationToken);

    private QueryCompileResult GetOrCompile(string code, CompileContract contract, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        // Read at every compile: switching takes effect on the next script, without a restart.
        var timeCalls = contract == CompileContract.Script && TimeScriptCalls();
        var key = _compiler.KeyFor(code, contract, timeCalls);
        if (TryHold(key) is { } cached)
        {
            LogCalls(cached, "cached");
            return QueryCompileResult.Compiled(cached, fromCache: true, Stopwatch.GetElapsedTime(started));
        }

        var result = _compiler.Compile(code, key, contract, cancellationToken, timeCalls);
        if (!result.Succeeded)
            return result;

        LogCalls(result.Query, "compiled");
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
            else if (result.Query.ImageBytes > MaxEntryBytes)
            {
                // Too large to keep: the caller's result is the only hold, so it unloads when disposed.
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
                _totalBytes += result.Query.ImageBytes;
                while (_entries.Count > Capacity || _totalBytes > MaxTotalBytes)
                {
                    var oldest = _recency.Last!;
                    _recency.RemoveLast();
                    _entries.Remove(oldest.Value.Key);
                    _totalBytes -= oldest.Value.ImageBytes;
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
            _totalBytes = 0;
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
