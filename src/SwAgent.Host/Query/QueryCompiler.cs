using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Basic.Reference.Assemblies;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;

namespace SwAgent.Host.Query;

/// <summary>
/// Compiles <c>sw_query</c> code (SPEC/01 §8.2, DESIGN.md §11.1), in this order:
/// <list type="number">
/// <item>the shape check (<see cref="QuerySource"/>): statements or one expression, nothing else;</item>
/// <item>the refused constructs, by name (<see cref="ForbiddenConstructs"/>), before compile errors;</item>
/// <item>the size of the bound body's types (<see cref="TypeSizeCheck"/>), before anything is emitted;</item>
/// <item>compilation: a regular <see cref="CSharpCompilation"/> against the .NET 10 reference
/// assemblies and SwAgent.Kit only, with no metadata, source or XML resolvers (so <c>#r</c> and
/// <c>#load</c> are errors), emitted to memory with a portable PDB;</item>
/// <item>the allowlist walk over the IOperation tree (<see cref="AllowlistWalker"/>);</item>
/// <item>loading into a collectible <see cref="QueryLoadContext"/>.</item>
/// </list>
/// What a compilation may cost is bounded by <see cref="QueryLimits"/>: length, bracket depth,
/// nested interpolated strings, syntax depth and the nesting of lambdas passed as call arguments
/// are checked before Roslyn binds anything, and type size before anything is emitted; each
/// compilation runs on its own thread with a 256 MiB stack reserve
/// (<see cref="ThreadStacks.QueryCompilerBytes"/>), since a stack overflow would end the worker;
/// and inside a time budget. Exceeding any of them is a <c>compile_error</c>. A compilation that
/// ignores the budget is abandoned (<see cref="RunawayCompilations"/>,
/// <see cref="CompilationAbandoned"/>): the worker must then be replaced right away. Immutable
/// apart from those counters, and thread-safe; <see cref="QueryCache"/> keeps what it compiles.
/// </summary>
internal sealed class QueryCompiler
{
    /// <summary>C# 14, pinned so a Roslyn update cannot change what a query means.</summary>
    internal static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.CSharp14, DocumentationMode.None, SourceCodeKind.Regular);

    private static readonly EmitOptions EmitOptions = new(debugInformationFormat: DebugInformationFormat.PortablePdb);

    private const string WarmUpCode = """
        from n in Enumerable.Range(0, 4)
        let label = $"n{n}"
        where n % 2 == 0
        group new { n, label, Twice = n * 2 } by n > 1 into g
        select new { g.Key, Count = g.Count(), Labels = string.Join(",", g.Select(x => x.label)) }
        """;

    private readonly ImmutableArray<MetadataReference> _references;
    private readonly CSharpCompilationOptions _options;
    private readonly QueryAllowlist _allowlist;
    private int _runawayCompilations;
    private int _abandonedStillRunning;

    /// <summary>A compiler for the Kit the worker runs (SwAgent.Kit as loaded), with the worker's allowlist.</summary>
    /// <exception cref="InvalidOperationException">SwAgent.Kit was not loaded from a file (a single-file build, which the worker must not be).</exception>
    internal QueryCompiler()
        : this(LoadedKitReference(), KitVersionOf(typeof(Kit).Assembly), QueryAllowlist.Default)
    {
    }

    /// <summary>A compiler against a given Kit.</summary>
    /// <param name="kitReference">SwAgent.Kit's assembly (or its reference assembly).</param>
    /// <param name="kitVersion">Its version, part of the cache key.</param>
    /// <param name="allowlist">The allowlist.</param>
    /// <param name="limits">What a compilation may cost; <see cref="QueryLimits.Default"/> when null.</param>
    internal QueryCompiler(MetadataReference kitReference, string kitVersion, QueryAllowlist allowlist, QueryLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(kitReference);
        ArgumentException.ThrowIfNullOrEmpty(kitVersion);
        ArgumentNullException.ThrowIfNull(allowlist);
        Limits = limits ?? QueryLimits.Default;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(Limits.CompileBudget, TimeSpan.Zero, nameof(limits));
        if (Limits.AbandonAfter <= Limits.CompileBudget)
            throw new ArgumentOutOfRangeException(nameof(limits), "AbandonAfter must be longer than CompileBudget.");
        _references = [.. Net100.References.All, kitReference];
        KitVersion = kitVersion;
        _allowlist = allowlist;
        _options = new CSharpCompilationOptions(
            OutputKind.DynamicallyLinkedLibrary,
            optimizationLevel: OptimizationLevel.Release,
            checkOverflow: false,
            allowUnsafe: false,
            platform: Platform.AnyCpu,
            // Only errors fail a query, and nullable analysis is off altogether: its warnings could
            // never fail one, and its rewriter recurses deeply on nested code.
            nullableContextOptions: NullableContextOptions.Disable,
            deterministic: true,
            xmlReferenceResolver: null,
            sourceReferenceResolver: null,
            metadataReferenceResolver: null,
            assemblyIdentityComparer: DesktopAssemblyIdentityComparer.Default,
            strongNameProvider: null);
    }

    /// <summary>The Kit version queries compile against; part of every cache key.</summary>
    internal string KitVersion { get; }

    /// <summary>What a compilation may cost.</summary>
    internal QueryLimits Limits { get; }

    /// <summary>
    /// How many compilations were abandoned because they ran past <see cref="QueryLimits.AbandonAfter"/>
    /// without noticing their cancellation. Each may still be using a CPU core; when this is not
    /// zero the worker must be replaced right away (the job runner reports it to the
    /// bridge).
    /// </summary>
    internal int RunawayCompilations => Volatile.Read(ref _runawayCompilations);

    /// <summary>
    /// How many abandoned compilations are still running (their results are released when they
    /// end). While any is, <see cref="Compile(string, CancellationToken)"/> refuses new ones.
    /// </summary>
    internal int AbandonedStillRunning => Volatile.Read(ref _abandonedStillRunning);

    /// <summary>
    /// Raised, on the thread that asked for the compilation, when a compilation is abandoned. The
    /// abandoned thread keeps a CPU core busy and cannot be stopped, so the worker must be replaced
    /// at once (SPEC/01 §8.2): the job runner reports it with the job's <c>compile_error</c>, and the
    /// bridge then replaces the worker as it does after a deadline kill, without waiting for idle.
    /// </summary>
    internal event EventHandler? CompilationAbandoned;

    /// <summary>
    /// The version of a Kit assembly: its informational version (which carries the source
    /// revision in a build from git), else its assembly version.
    /// </summary>
    /// <param name="kit">SwAgent.Kit.</param>
    /// <returns>The version string.</returns>
    internal static string KitVersionOf(Assembly kit)
    {
        ArgumentNullException.ThrowIfNull(kit);
        return kit.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? kit.GetName().Version?.ToString()
            ?? "0";
    }

    private static PortableExecutableReference LoadedKitReference()
    {
        var location = typeof(Kit).Assembly.Location;
        if (string.IsNullOrEmpty(location))
            throw new InvalidOperationException("SwAgent.Kit has no file location, so queries cannot reference it; the worker must not be published as a single file (SPEC/01 §3).");
        return MetadataReference.CreateFromFile(location);
    }

    /// <summary>The cache key of <paramref name="code"/>: SHA-256 (hex) of the Kit version and the code.</summary>
    /// <param name="code">The agent's code.</param>
    /// <returns>The key.</returns>
    internal string KeyFor(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        // Length-prefixed, so no version/code pair can collide with another.
        var text = KitVersion.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + KitVersion + "\n" + code;
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    /// <summary>
    /// Compiles a query, without the cache. The result holds the compiled query: dispose it to
    /// unload the query's context.
    /// </summary>
    /// <param name="code">The agent's code: statements ending in <c>return …;</c>, or one expression.</param>
    /// <param name="cancellationToken">Cancels compilation (<see cref="OperationCanceledException"/>).</param>
    /// <returns>The compiled query, or a <c>compile_error</c> / <c>rejected_symbol</c> error.</returns>
    /// <exception cref="InvalidOperationException">Called on an STA thread.</exception>
    internal QueryCompileResult Compile(string code, CancellationToken cancellationToken = default) =>
        Compile(code, KeyFor(code), cancellationToken);

    /// <summary>
    /// Warms Roslyn at worker start (SPEC/01 §8.2), so the first real query meets DESIGN.md
    /// §13.1's 1 s target: compiles, runs and unloads a small query that uses LINQ, a query
    /// clause, an anonymous type and an interpolated string. Like every compilation, it must run
    /// off the STA thread (a thread-pool thread at start).
    /// </summary>
    /// <returns>How long the warm-up took.</returns>
    /// <exception cref="InvalidOperationException">The warm-up query did not compile (a broken install), or this is an STA thread.</exception>
    internal TimeSpan Warm()
    {
        var started = Stopwatch.GetTimestamp();
        using (var result = Compile(WarmUpCode))
        {
            if (!result.Succeeded)
                throw new InvalidOperationException("The warm-up query did not compile: " + result.Error.Message);
            if (result.Query.RunWithoutRuntime() is System.Collections.IEnumerable rows)
            {
                foreach (var row in rows)
                    _ = row?.ToString();
            }
        }
        return Stopwatch.GetElapsedTime(started);
    }

    /// <summary>
    /// Compiles a query whose key the caller already computed: checks its length, then compiles
    /// it on a thread of its own with a large stack, inside the time budget.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    /// <exception cref="InvalidOperationException">Called on an STA thread.</exception>
    internal QueryCompileResult Compile(string code, string key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(code);
        // Compiling blocks the caller for up to AbandonAfter; on an STA thread that wait would pump
        // messages and let COM calls re-enter. Jobs are compiled before they are queued to the STA.
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            throw new InvalidOperationException("Queries are compiled off the STA thread (SPEC/01 §8.2): compile before queuing the job to the STA.");
        var started = Stopwatch.GetTimestamp();
        if (code.Length > Limits.MaxCodeLength)
        {
            return QueryCompileResult.Failed(
                QueryError.Compile(string.Create(CultureInfo.InvariantCulture,
                    $"the query is {code.Length:N0} characters long; the limit is {Limits.MaxCodeLength:N0}")),
                Stopwatch.GetElapsedTime(started));
        }
        if (AbandonedStillRunning > 0)
        {
            return QueryCompileResult.Failed(
                QueryError.Compile("an earlier query's compilation ran away and is still running, so the worker is being restarted; try again in a moment"),
                Stopwatch.GetElapsedTime(started));
        }

        // The budget's source is disposed by the compiler thread, which may outlive this call.
        var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(Limits.CompileBudget);
        var outcome = new CompileOutcome();
        var thread = new Thread(
            () =>
            {
                QueryCompileResult? result = null;
                ExceptionDispatchInfo? failure = null;
                try
                {
                    result = CompileOnThisThread(code, key, started, budget.Token);
                }
                catch (Exception ex)
                {
                    failure = ExceptionDispatchInfo.Capture(ex);
                }
                finally
                {
                    budget.Dispose();
                }
                if (!outcome.TryDeliver(result, failure))
                {
                    // Abandoned (and counted, before the abandonment became visible here): nobody
                    // will take the result, so release it here.
                    result?.Dispose();
                    Interlocked.Decrement(ref _abandonedStillRunning);
                }
            },
            ThreadStacks.QueryCompilerBytes)
        {
            IsBackground = true,
            Name = "SwAgent query compiler",
        };
        thread.Start();
        if (!thread.Join(Limits.AbandonAfter) && outcome.TryAbandon(() => Interlocked.Increment(ref _abandonedStillRunning)))
        {
            Interlocked.Increment(ref _runawayCompilations);
            CompilationAbandoned?.Invoke(this, EventArgs.Empty);
            return QueryCompileResult.Failed(
                QueryError.Compile(string.Create(CultureInfo.InvariantCulture,
                    $"compiling the query took longer than {Limits.AbandonAfter.TotalSeconds:0.#} s and was abandoned; simplify it")),
                Stopwatch.GetElapsedTime(started));
        }
        thread.Join();

        switch (outcome.Failure?.SourceException)
        {
            case null:
                return outcome.Result!;
            case OperationCanceledException when !cancellationToken.IsCancellationRequested:
                return QueryCompileResult.Failed(
                    QueryError.Compile(string.Create(CultureInfo.InvariantCulture,
                        $"compiling the query took longer than {Limits.CompileBudget.TotalSeconds:0.#} s; simplify it")),
                    Stopwatch.GetElapsedTime(started));
            case InsufficientExecutionStackException:
                return QueryCompileResult.Failed(
                    QueryError.Compile("the query is nested too deeply to compile; simplify it"),
                    Stopwatch.GetElapsedTime(started));
            default:
                outcome.Failure.Throw();
                throw new UnreachableException();
        }
    }

    /// <summary>
    /// Hands a compilation's outcome from the compiler thread to the caller, unless the caller
    /// abandoned it first; exactly one of the two wins.
    /// </summary>
    private sealed class CompileOutcome
    {
        private readonly Lock _gate = new();
        private bool _delivered;
        private bool _abandoned;

        internal QueryCompileResult? Result { get; private set; }

        internal ExceptionDispatchInfo? Failure { get; private set; }

        /// <summary>Called by the compiler thread when it ends.</summary>
        /// <returns>False when the caller abandoned the compilation; the result is then the thread's to release.</returns>
        internal bool TryDeliver(QueryCompileResult? result, ExceptionDispatchInfo? failure)
        {
            lock (_gate)
            {
                if (_abandoned)
                    return false;
                Result = result;
                Failure = failure;
                _delivered = true;
                return true;
            }
        }

        /// <summary>Called by the caller when the backstop passes.</summary>
        /// <param name="counted">Counts the abandonment; run under the lock, so before the thread can see it and uncount it.</param>
        /// <returns>False when the thread delivered just in time; the caller then uses its outcome.</returns>
        internal bool TryAbandon(Action counted)
        {
            lock (_gate)
            {
                if (_delivered)
                    return false;
                counted();
                _abandoned = true;
                return true;
            }
        }
    }

    /// <summary>The compilation itself, on the compiler thread.</summary>
    private QueryCompileResult CompileOnThisThread(string code, string key, long started, CancellationToken cancellationToken)
    {
        QueryCompileResult Failed(QueryError error) => QueryCompileResult.Failed(error, Stopwatch.GetElapsedTime(started));

        if (!QuerySource.TryCreate(code, ParseOptions, Limits, out var source, out var shapeError))
            return Failed(shapeError);

        var tree = CSharpSyntaxTree.ParseText(source.Text, ParseOptions, path: "", encoding: Encoding.UTF8, cancellationToken: cancellationToken);
        if (!source.IsIntact(tree, out var body))
        {
            return Failed(QueryError.Shape(
                [new QueryProblem("shape", "the code changes the generated method around it (a preprocessor directive?)", null, null)]));
        }

        var problems = new ProblemList();
        ForbiddenConstructs.FindSyntactic(body, problems);
        var compilation = CSharpCompilation.Create("SwAgentQuery_" + key[..16], [tree], _references, _options);
        var model = compilation.GetSemanticModel(tree);
        ForbiddenConstructs.FindSemantic(body, model, problems, cancellationToken);
        if (problems.Count > 0)
            return Failed(QueryError.Rejected(problems.InCodeOrder()));

        var bound = model.GetOperation(body, cancellationToken)
            ?? throw new InvalidOperationException("The query's body has no operation tree.");
        if (TypeSizeCheck.Largest(bound, Limits.MaxTypeSize, cancellationToken) > Limits.MaxTypeSize)
        {
            return Failed(QueryError.Compile(string.Create(CultureInfo.InvariantCulture,
                $"a type in the query has more than {Limits.MaxTypeSize:N0} parts once its tuples, anonymous types and type arguments are expanded; simplify it")));
        }

        using var image = new MemoryStream();
        using var symbols = new MemoryStream();
        var emitted = compilation.Emit(image, symbols, options: EmitOptions, cancellationToken: cancellationToken);
        if (!emitted.Success)
            return Failed(QueryError.Compile(emitted.Diagnostics));

        AllowlistWalker.Walk(body, model, _allowlist, problems, cancellationToken);
        if (problems.Count > 0)
            return Failed(QueryError.Rejected(problems.InCodeOrder()));

        image.Position = 0;
        symbols.Position = 0;
        var context = new QueryLoadContext("SwAgentQuery " + key[..16]);
        try
        {
            var assembly = context.LoadFromStream(image, symbols);
            var run = assembly.GetType(QuerySource.ClassName, throwOnError: true)!
                .GetMethod(QuerySource.MethodName, BindingFlags.Public | BindingFlags.Static)!
                .CreateDelegate<Func<object?>>();
            return QueryCompileResult.Compiled(new CompiledQuery(key, context, run, image.Length + symbols.Length), fromCache: false, Stopwatch.GetElapsedTime(started));
        }
        catch
        {
            context.Unload();
            throw;
        }
    }
}
