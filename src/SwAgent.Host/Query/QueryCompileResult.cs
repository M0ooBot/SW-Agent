using System.Diagnostics.CodeAnalysis;

namespace SwAgent.Host.Query;

/// <summary>
/// The outcome of compiling a query: a <see cref="CompiledQuery"/> or a <see cref="QueryError"/>.
/// A successful result holds the compiled query; dispose it when the job is done with it (the
/// cache keeps its own hold, so a cached query stays loaded).
/// </summary>
internal sealed class QueryCompileResult : IDisposable
{
    private int _disposed;

    private QueryCompileResult(CompiledQuery? query, QueryError? error, bool fromCache, TimeSpan elapsed, TimeSpan? serverElapsed)
    {
        Query = query;
        Error = error;
        FromCache = fromCache;
        Elapsed = elapsed;
        ServerElapsed = serverElapsed;
    }

    /// <summary>The compiled query, when compilation succeeded.</summary>
    internal CompiledQuery? Query { get; }

    /// <summary>Why it failed (<c>compile_error</c> or <c>rejected_symbol</c>), otherwise.</summary>
    internal QueryError? Error { get; }

    /// <summary>Whether compilation succeeded.</summary>
    [MemberNotNullWhen(true, nameof(Query))]
    [MemberNotNullWhen(false, nameof(Error))]
    internal bool Succeeded => Query is not null;

    /// <summary>Whether the query came from the cache, compiled by an earlier job.</summary>
    internal bool FromCache { get; }

    /// <summary>The time spent compiling (or looking up), for the timing log: the worker's wait, the transfer and the load included.</summary>
    internal TimeSpan Elapsed { get; }

    /// <summary>The part of <see cref="Elapsed"/> the compile server spent; null when the server was not asked.</summary>
    internal TimeSpan? ServerElapsed { get; }

    /// <summary>A compiled query, with this result holding it.</summary>
    internal static QueryCompileResult Compiled(CompiledQuery query, bool fromCache, TimeSpan elapsed, TimeSpan? serverElapsed = null) =>
        new(query, null, fromCache, elapsed, serverElapsed);

    /// <summary>A failed compilation.</summary>
    internal static QueryCompileResult Failed(QueryError error, TimeSpan elapsed, TimeSpan? serverElapsed = null) =>
        new(null, error, fromCache: false, elapsed, serverElapsed);

    /// <summary>Releases this result's hold on the compiled query (the last hold unloads it).</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            Query?.ReleaseHold();
    }
}
