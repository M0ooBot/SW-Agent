namespace SwAgent.Host.Query;

/// <summary>
/// What a query may cost to compile (SPEC/01 §8.2). Two kinds of bound:
/// <list type="bullet">
/// <item><b>The safety bound is the compile server</b> (<see cref="ServerMemoryLimitBytes"/>,
/// <see cref="ServerWallClockLimit"/>): queries are compiled in a separate process with a hard
/// memory limit and a hard wall-clock kill, so no query can exhaust or hang the SolidWorks
/// worker, whatever new costly shape it finds.</item>
/// <item><b>The other limits are fast, clear refusals</b> of shapes known to be costly, checked
/// before Roslyn binds (length, tokens, syntax) or before it emits (types). Measured 2026-11-18
/// (Roslyn 5.12): about 17,000 syntax levels of nested lambdas overflowed a 256 MiB stack;
/// interpolated strings nested in one another bind in time exponential in their depth (20 deep:
/// 12 s); nested collection expressions parse in cubic time; lambdas passed to overloaded methods
/// rebind per overload (<c>Sum</c> 5 deep: past any budget), and so do nested query expressions
/// (about twice per level); a type doubled at each step is exponential metadata (22 steps: 62 MB);
/// a constant string doubled at each step is exponential memory (22 steps: a 400 MB image).</item>
/// </list>
/// A record, so a request carries a copy of the limits it was compiled under.
/// </summary>
internal sealed record QueryLimits
{
    /// <summary>The worker's limits.</summary>
    internal static QueryLimits Default { get; } = new();

    /// <summary>The longest query accepted, in characters.</summary>
    internal int MaxCodeLength { get; init; } = 64 * 1024;

    /// <summary>The deepest nesting of brackets (<c>( [ {</c>), counted on tokens before parsing.</summary>
    internal int MaxBracketDepth { get; init; } = 64;

    /// <summary>The most interpolated strings one interpolated string may hold (nested in its holes).</summary>
    internal int MaxNestedInterpolations { get; init; } = 3;

    /// <summary>The deepest syntax tree accepted (ordinary queries are a few dozen levels deep).</summary>
    internal int MaxNestingDepth { get; init; } = 1000;

    /// <summary>
    /// The deepest nesting of lambdas passed as call arguments (a lambda in an argument of a call
    /// inside another such lambda). Roslyn binds each such lambda once per candidate overload,
    /// without looking at the cancellation token: with <c>Sum</c>, 4 deep took 1.3 s and 5 deep ran
    /// past any budget. Realistic queries nest 1 to 3.
    /// </summary>
    internal int MaxLambdaNesting { get; init; } = 4;

    /// <summary>
    /// The most binding work the query's nesting may imply, as a weighted count: each lambda
    /// passed as a call argument counts 10^(d-1) and each query expression 2^(q-1), where d and q
    /// multiply through the lambdas (×10) and query expressions (×2) around it. A chain of 4
    /// argument lambdas is 1,111; 4 deep with 5 lambdas at each level is about 127,000; 14 nested
    /// query expressions are 16,383.
    /// </summary>
    internal long MaxBindingCost { get; init; } = 10_000;

    /// <summary>The highest <see cref="MaxBindingCost"/> accepted (far from overflow; "unlimited" for tests).</summary>
    internal const long MaxBindingCostCeiling = 1_000_000_000_000_000;

    /// <summary>
    /// The longest constant string the query may build, estimated from the code before binding
    /// (string literals, and constant locals concatenated, interpolated or chosen between, each
    /// estimated once): Roslyn folds constants while binding, so doubling a constant at each step
    /// costs exponential memory and image size.
    /// </summary>
    internal int MaxStringConstantLength { get; init; } = 64 * 1024;

    /// <summary>The largest type a query may use, counted in type nodes with nested types expanded (a tuple of two tuples of two ints is 7).</summary>
    internal int MaxTypeSize { get; init; } = 1000;

    /// <summary>The largest emitted assembly and PDB accepted, in bytes.</summary>
    internal long MaxImageBytes { get; init; } = 16L * 1024 * 1024;

    /// <summary>
    /// The compile server's time budget for one compilation: its cancellation token is cancelled
    /// then. Roslyn looks at the token between statements and members, but not while it binds a
    /// single expression, so one costly expression can run past it; <see cref="ServerWallClockLimit"/>
    /// is the bound.
    /// </summary>
    internal TimeSpan CompileBudget { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The hard bound on one compilation's time: past it the worker kills the compile server,
    /// answers <c>compile_error</c> and starts a fresh server for the next query. Longer than
    /// <see cref="CompileBudget"/>, so a compilation that notices its cancellation late is not killed.
    /// </summary>
    internal TimeSpan ServerWallClockLimit { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The hard bound on the compile server's memory (a job-object process memory limit; its GC
    /// heap is held to three quarters of it, so a costly compilation fails with
    /// <see cref="OutOfMemoryException"/> before the limit kills the process).
    /// </summary>
    internal long ServerMemoryLimitBytes { get; init; } = 1024L * 1024 * 1024;

    /// <summary>Checks that the limits make sense together.</summary>
    /// <exception cref="ArgumentOutOfRangeException">They do not.</exception>
    internal void Validate()
    {
        if (CompileBudget <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(CompileBudget), CompileBudget, "The compile budget must be positive.");
        if (ServerWallClockLimit <= CompileBudget)
            throw new ArgumentOutOfRangeException(nameof(ServerWallClockLimit), ServerWallClockLimit, "The server wall-clock limit must be longer than the compile budget.");
        if (MaxBindingCost is < 1 or > MaxBindingCostCeiling)
            throw new ArgumentOutOfRangeException(nameof(MaxBindingCost), MaxBindingCost, "The binding-cost limit must be between 1 and 10^15.");
        if (ServerMemoryLimitBytes < 64L * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(ServerMemoryLimitBytes), ServerMemoryLimitBytes, "The compile server needs at least 64 MiB.");
    }
}
