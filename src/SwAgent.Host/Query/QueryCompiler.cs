using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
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
/// <item>compilation: a regular <see cref="CSharpCompilation"/> against the .NET 10 reference
/// assemblies and SwAgent.Kit only, with no metadata, source or XML resolvers (so <c>#r</c> and
/// <c>#load</c> are errors), emitted to memory with a portable PDB;</item>
/// <item>the allowlist walk over the IOperation tree (<see cref="AllowlistWalker"/>);</item>
/// <item>loading into a collectible <see cref="QueryLoadContext"/>.</item>
/// </list>
/// Immutable and thread-safe; <see cref="QueryCache"/> keeps what it compiles.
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
    internal QueryCompiler(MetadataReference kitReference, string kitVersion, QueryAllowlist allowlist)
    {
        ArgumentNullException.ThrowIfNull(kitReference);
        ArgumentException.ThrowIfNullOrEmpty(kitVersion);
        ArgumentNullException.ThrowIfNull(allowlist);
        _references = [.. Net100.References.All, kitReference];
        KitVersion = kitVersion;
        _allowlist = allowlist;
        _options = new CSharpCompilationOptions(
            OutputKind.DynamicallyLinkedLibrary,
            optimizationLevel: OptimizationLevel.Release,
            checkOverflow: false,
            allowUnsafe: false,
            platform: Platform.AnyCpu,
            // Only errors fail a query; nullable and other warnings never do.
            nullableContextOptions: NullableContextOptions.Enable,
            deterministic: true,
            xmlReferenceResolver: null,
            sourceReferenceResolver: null,
            metadataReferenceResolver: null,
            assemblyIdentityComparer: DesktopAssemblyIdentityComparer.Default,
            strongNameProvider: null);
    }

    /// <summary>The Kit version queries compile against; part of every cache key.</summary>
    internal string KitVersion { get; }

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
    internal QueryCompileResult Compile(string code, CancellationToken cancellationToken = default) =>
        Compile(code, KeyFor(code), cancellationToken);

    /// <summary>
    /// Warms Roslyn at worker start (SPEC/01 §8.2), so the first real query meets DESIGN.md
    /// §13.1's 1 s target: compiles, runs and unloads a small query that uses LINQ, a query
    /// clause, an anonymous type and an interpolated string.
    /// </summary>
    /// <returns>How long the warm-up took.</returns>
    /// <exception cref="InvalidOperationException">The warm-up query did not compile (a broken install).</exception>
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

    /// <summary>Compiles a query whose key the caller already computed.</summary>
    internal QueryCompileResult Compile(string code, string key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(code);
        var started = Stopwatch.GetTimestamp();
        QueryCompileResult Failed(QueryError error) => QueryCompileResult.Failed(error, Stopwatch.GetElapsedTime(started));

        if (!QuerySource.TryCreate(code, ParseOptions, out var source, out var shapeError))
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
            return QueryCompileResult.Compiled(new CompiledQuery(key, context, run), fromCache: false, Stopwatch.GetElapsedTime(started));
        }
        catch
        {
            context.Unload();
            throw;
        }
    }
}
