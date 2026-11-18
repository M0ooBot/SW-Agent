namespace SwAgent.Host;

/// <summary>
/// Stack reserves for the worker's own threads (DESIGN.md §11.1, SPEC/01 §8.2). Queries and
/// Roslyn recurse: deep nesting in the code being compiled, and recursion in a query, can need
/// far more than .NET's default 1.5 MB, and a stack overflow cannot be caught: it ends the
/// worker. The reserve is address space only; pages are committed as the stack grows, so a
/// large reserve costs nothing until used.
/// </summary>
internal static class ThreadStacks
{
    /// <summary>256 MiB.</summary>
    internal const int LargeReserveBytes = 256 * 1024 * 1024;

    /// <summary>
    /// The STA thread that runs jobs (queries, their materialisation and serialisation, and every
    /// SolidWorks call): pass it as <c>maxStackSize</c> to <see cref="Thread(ThreadStart, int)"/>.
    /// Unbounded recursion in a query still ends the worker, as a tight loop does at its deadline
    /// (the bridge restarts it); this only makes deep but finite recursion work.
    /// </summary>
    internal const int StaThreadBytes = LargeReserveBytes;

    /// <summary>The compile server's thread, on which every query is compiled (<see cref="Query.Server.CompileServer"/>).</summary>
    internal const int QueryCompilerBytes = LargeReserveBytes;
}
