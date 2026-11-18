namespace SwAgent.Host.Query;

/// <summary>
/// What a query may cost the worker to compile (SPEC/01 §8.2). Roslyn's parser and binder are
/// not linear in every shape of code, and some of their paths recurse without a stack guard or
/// never look at the cancellation token, so the limits are checked before Roslyn sees the code
/// (length, then a token scan, then the syntax depth), and the compilation runs on its own
/// thread inside a time budget, with a backstop for a compilation that ignores the budget.
/// Measured 2026-11-18 (Roslyn 5.12): about 17,000 syntax levels of nested lambdas overflowed a
/// 256 MiB stack in the binder; interpolated strings nested in one another bind in time
/// exponential in their depth (16 deep: 1.5 s, 20 deep: 12 s); nested collection expressions
/// parse in time growing with the cube of their depth (2,000 deep: 4.5 s); lambdas passed to
/// overloaded methods and nested in one another bind in time exponential in their depth.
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
    /// past any budget (measured 2026-11-18, about 5 times per level). Realistic queries nest 1 to 3.
    /// </summary>
    internal int MaxLambdaNesting { get; init; } = 4;

    /// <summary>The time budget of one compilation; past it the compilation is cancelled.</summary>
    internal TimeSpan CompileBudget { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The backstop: a compilation still running this long after it started (it did not notice
    /// the cancellation) is abandoned: the caller gets a <c>compile_error</c> and the compiler
    /// records a runaway compilation, after which the worker should be replaced (a thread cannot
    /// be stopped; only ending the process stops it). Longer than <see cref="CompileBudget"/>:
    /// some shapes notice the cancellation only several seconds late (measured up to 8 s), and
    /// they are not runaways.
    /// </summary>
    internal TimeSpan AbandonAfter { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The largest type a query may use, counted in type nodes with nested types expanded (a tuple
    /// of two tuples of two ints is 7). Checked after binding, before emitting: a type that doubles
    /// at each step (<c>var a1 = (a0, a0); var a2 = (a1, a1); …</c>, or the same with anonymous
    /// types) is short in the code but exponential in metadata (22 steps: a 62 MB assembly, measured
    /// 2026-11-18). Ordinary query types are a few dozen nodes.
    /// </summary>
    internal int MaxTypeSize { get; init; } = 1000;
}
