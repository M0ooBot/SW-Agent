using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Basic.Reference.Assemblies;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;

namespace SwAgent.Host.Query;

/// <summary>What <see cref="QueryEmitter.Emit(string, string, QueryLimits, CompileContract, CancellationToken, bool)"/> made: the assembly and its PDB, or why there is none.</summary>
/// <param name="Image">The emitted assembly.</param>
/// <param name="Symbols">Its portable PDB.</param>
/// <param name="Calls">For a script, whether its calls are timed.</param>
/// <param name="Error">Why the query did not compile (<c>compile_error</c> or <c>rejected_symbol</c>).</param>
internal sealed record EmitOutcome(byte[]? Image, byte[]? Symbols, QueryError? Error, CallTimingMode Calls = CallTimingMode.Off)
{
    /// <summary>An emitted query.</summary>
    internal static EmitOutcome Emitted(byte[] image, byte[] symbols, CallTimingMode calls = CallTimingMode.Off) =>
        new(image, symbols, null, calls);

    /// <summary>A refused query.</summary>
    internal static EmitOutcome Failed(QueryError error) => new(null, null, error);
}

/// <summary>
/// Checks and compiles <c>sw_query</c> code to an assembly (SPEC/01 §8.2, DESIGN.md §11.1); runs in
/// the compile server (<see cref="Server.CompileServer"/>), never in the SolidWorks worker. In this order:
/// <list type="number">
/// <item>the shape check and the fast limits before Roslyn binds (<see cref="QuerySource"/>):
/// length, brackets and interpolated strings on tokens, syntax depth, lambda nesting, the weighted
/// binding cost, constant strings;</item>
/// <item>the refused constructs, by name (<see cref="ForbiddenConstructs"/>), before compile errors;</item>
/// <item>the size of the bound body's types (<see cref="TypeSizeCheck"/>), before anything is emitted;</item>
/// <item>compilation: a regular <see cref="CSharpCompilation"/> against the .NET 10 reference
/// assemblies and SwAgent.Kit only, with no metadata, source or XML resolvers (so <c>#r</c> and
/// <c>#load</c> are errors), emitted to memory with a portable PDB, within
/// <see cref="QueryLimits.MaxImageBytes"/>;</item>
/// <item>the allowlist walk over the IOperation tree (<see cref="AllowlistWalker"/>).</item>
/// </list>
/// Loading the bytes into a collectible context is the worker's (<see cref="QueryCompiler"/>).
/// Immutable and thread-safe.
/// </summary>
internal sealed class QueryEmitter
{
    /// <summary>C# 14, pinned so a Roslyn update cannot change what a query means.</summary>
    internal static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.CSharp14, DocumentationMode.None, SourceCodeKind.Regular);

    /// <summary>
    /// A small query that exercises LINQ, a query clause, an anonymous type and an interpolated
    /// string, compiled to warm Roslyn (SPEC/01 §8.2: the first real query meets DESIGN.md §13.1's 1 s target).
    /// </summary>
    internal const string WarmUpCode = """
        from n in Enumerable.Range(0, 4)
        let label = $"n{n}"
        where n % 2 == 0
        group new { n, label, Twice = n * 2 } by n > 1 into g
        select new { g.Key, Count = g.Count(), Labels = string.Join(",", g.Select(x => x.label)) }
        """;

    /// <summary>A small script with a Kit and a SolidWorks call, compiled to warm the script and rewriting path.</summary>
    internal const string WarmUpScript = """ctx.Log(ctx.Sw.RevisionNumber());""";

    private static readonly EmitOptions EmitOptions = new(debugInformationFormat: DebugInformationFormat.PortablePdb);

    private readonly ImmutableArray<MetadataReference> _references;
    private readonly CSharpCompilationOptions _options;
    private readonly Lazy<ImmutableArray<MetadataReference>> _scriptReferences;
    private readonly QueryAllowlist _allowlist;

    /// <summary>An emitter against the Kit next to this program, with the worker's allowlist.</summary>
    /// <exception cref="InvalidOperationException">SwAgent.Kit was not loaded from a file (a single-file build, which the worker must not be).</exception>
    internal QueryEmitter()
        : this(LoadedKitReference(), QueryAllowlist.Default)
    {
    }

    /// <summary>An emitter against a given Kit.</summary>
    /// <param name="kitReference">SwAgent.Kit's assembly (or its reference assembly).</param>
    /// <param name="allowlist">The allowlist.</param>
    internal QueryEmitter(MetadataReference kitReference, QueryAllowlist allowlist)
    {
        ArgumentNullException.ThrowIfNull(kitReference);
        ArgumentNullException.ThrowIfNull(allowlist);
        _references = [.. Net100.References.All, kitReference];
        _scriptReferences = new(() => [.. _references, .. ScriptContract.InteropAssemblies.Value
            .Select(assembly => MetadataReference.CreateFromFile(assembly.Location))]);
        _allowlist = allowlist;
        _options = new CSharpCompilationOptions(
            OutputKind.DynamicallyLinkedLibrary,
            // Debug: the JIT then keeps every frame of the query's. Optimised, a call in tail position
            // (`return list.Single(...);`) became a tail call and the query's line was lost from the
            // error (first Smoke run against SolidWorks 2026, 2026-11-18). A query's time is
            // SolidWorks', not its own code's, so the unoptimised code costs nothing that shows.
            optimizationLevel: OptimizationLevel.Debug,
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

    /// <summary>Checks and compiles a query.</summary>
    /// <param name="code">The agent's code: statements ending in <c>return …;</c>, or one expression.</param>
    /// <param name="key">Its cache key (names the assembly).</param>
    /// <param name="limits">What the compilation may cost.</param>
    /// <param name="cancellationToken">The time budget; Roslyn looks at it between statements, not inside one expression.</param>
    /// <returns>The emitted assembly and PDB, or the error.</returns>
    /// <exception cref="OperationCanceledException">The budget ran out.</exception>
    internal EmitOutcome Emit(string code, string key, QueryLimits limits, CancellationToken cancellationToken) =>
        Emit(code, key, limits, CompileContract.Query, cancellationToken);

    internal EmitOutcome Emit(string code, string key, QueryLimits limits, CompileContract contract, CancellationToken cancellationToken,
        bool timeCalls = true)
    {
        ArgumentNullException.ThrowIfNull(code);
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(limits);
        if (code.Length > limits.MaxCodeLength)
            return EmitOutcome.Failed(TooLong(code.Length, limits, contract));

        if (!QuerySource.TryCreate(code, ParseOptions, limits, out var source, out var shapeError, contract))
            return EmitOutcome.Failed(shapeError);

        var tree = CSharpSyntaxTree.ParseText(source.Text, ParseOptions, path: "", encoding: Encoding.UTF8, cancellationToken: cancellationToken);
        if (!source.IsIntact(tree, out var body))
        {
            return EmitOutcome.Failed(QueryError.Shape(
                [new QueryProblem("shape", "the code changes the generated method around it (a preprocessor directive?)", null, null)], contract));
        }

        var problems = new ProblemList();
        var isScript = contract == CompileContract.Script;
        if (!isScript)
            ForbiddenConstructs.FindSyntactic(body, problems);
        var assemblyPrefix = isScript ? "SwAgentScript_" : "SwAgentQuery_";
        var compilation = CSharpCompilation.Create(assemblyPrefix + key[..Math.Min(16, key.Length)],
            [tree], isScript ? _scriptReferences.Value : _references, _options);
        var model = compilation.GetSemanticModel(tree);
        if (!isScript)
            ForbiddenConstructs.FindSemantic(body, model, problems, cancellationToken);
        if (problems.Count > 0)
            return EmitOutcome.Failed(QueryError.Rejected(problems.InCodeOrder()));

        var bound = model.GetOperation(body, cancellationToken)
            ?? throw new InvalidOperationException("The query's body has no operation tree.");
        if (TypeSizeCheck.Largest(bound, limits.MaxTypeSize, cancellationToken) > limits.MaxTypeSize)
        {
            return EmitOutcome.Failed(QueryError.Compile(string.Create(CultureInfo.InvariantCulture,
                $"a type in the query has more than {limits.MaxTypeSize:N0} parts once its tuples, anonymous types and type arguments are expanded; simplify it")));
        }

        if (isScript && ScriptSynchronous.FindDispatch(bound, compilation, cancellationToken) is { } dispatch)
            return EmitOutcome.Failed(QueryError.Shape([dispatch], contract));
        if (isScript && ScriptEventInterfaces.Find(bound, cancellationToken) is { Count: > 0 } eventInterfaces)
            return EmitOutcome.Failed(QueryError.Script(eventInterfaces, ScriptEventInterfaces.Hint));

        using var image = new MemoryStream();
        using var symbols = new MemoryStream();
        var emitted = compilation.Emit(image, symbols, options: EmitOptions, cancellationToken: cancellationToken);
        if (!emitted.Success)
            return EmitOutcome.Failed(QueryError.Compile(emitted.Diagnostics, contract));
        if (image.Length + symbols.Length > limits.MaxImageBytes)
        {
            return EmitOutcome.Failed(QueryError.Compile(string.Create(CultureInfo.InvariantCulture,
                $"the compiled query is {image.Length + symbols.Length:N0} bytes; the limit is {limits.MaxImageBytes:N0}; simplify it")));
        }

        if (!isScript)
            AllowlistWalker.Walk(body, model, _allowlist, problems, cancellationToken);
        if (problems.Count > 0)
            return EmitOutcome.Failed(QueryError.Rejected(problems.InCodeOrder()));

        if (!isScript || !timeCalls)
            return EmitOutcome.Emitted(image.ToArray(), symbols.ToArray());
        // A script's SolidWorks and Kit calls are timed (DESIGN.md §13.1). The size limit is on what the code compiles to, so a
        // rewrite that would pass it is dropped, not refused.
        var (timedImage, timedSymbols, mode) = CallInstrumentation.Rewrite(image.ToArray(), symbols.ToArray());
        return timedImage.Length + timedSymbols.Length <= limits.MaxImageBytes
            ? EmitOutcome.Emitted(timedImage, timedSymbols, mode)
            : EmitOutcome.Emitted(image.ToArray(), symbols.ToArray(), CallTimingMode.TooLarge);
    }

    /// <summary>The error for code over <see cref="QueryLimits.MaxCodeLength"/>.</summary>
    internal static QueryError TooLong(int length, QueryLimits limits, CompileContract contract = CompileContract.Query) =>
        QueryError.Compile(string.Create(CultureInfo.InvariantCulture,
            $"the code is {length:N0} characters long; the limit is {limits.MaxCodeLength:N0}"), contract);

    private static PortableExecutableReference LoadedKitReference()
    {
        var location = typeof(Kit).Assembly.Location;
        if (string.IsNullOrEmpty(location))
            throw new InvalidOperationException("SwAgent.Kit has no file location, so queries cannot reference it; the worker must not be published as a single file (SPEC/01 §3).");
        return MetadataReference.CreateFromFile(location);
    }
}
