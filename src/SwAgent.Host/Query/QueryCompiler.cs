using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using SwAgent.Host.Query.Server;

namespace SwAgent.Host.Query;

/// <summary>
/// Compiles <c>sw_query</c> code for the worker (SPEC/01 §8.2, DESIGN.md §11.1): the checks and
/// Roslyn run in the compile server (<see cref="CompileServer"/>, through
/// <see cref="CompileServerClient"/>), a separate process with a hard memory limit and a hard
/// wall-clock kill, so no query can exhaust or hang the SolidWorks worker; the worker only loads
/// the emitted bytes into a collectible <see cref="QueryLoadContext"/>. A compilation the server
/// cannot finish within its limits is a <c>compile_error</c> ("the query is too costly to
/// compile: …"), the server is replaced for the next query, and the worker carries on.
/// Thread-safe; <see cref="QueryCache"/> keeps what it compiles. Never call it on the STA thread:
/// it waits for the server.
/// </summary>
internal sealed class QueryCompiler : IDisposable
{
    private readonly CompileServerClient _server;

    /// <summary>A compiler for the Kit the worker runs, with the worker's limits.</summary>
    /// <param name="limits">What a compilation may cost; <see cref="QueryLimits.Default"/> when null.</param>
    /// <param name="kitVersion">The Kit version in the cache key; the loaded Kit's by default.</param>
    /// <param name="serverExecutable">SwAgent.Host.exe, run as the compile server; the one next to this assembly by default.</param>
    /// <param name="serverArguments">Extra compile-server arguments (tests: a Debug-only fault to inject).</param>
    internal QueryCompiler(QueryLimits? limits = null, string? kitVersion = null, string? serverExecutable = null, IReadOnlyList<string>? serverArguments = null)
    {
        Limits = limits ?? QueryLimits.Default;
        Limits.Validate();
        KitVersion = kitVersion ?? KitVersionOf(typeof(Kit).Assembly);
        ArgumentException.ThrowIfNullOrEmpty(KitVersion, nameof(kitVersion));
        _server = new CompileServerClient(serverExecutable, serverArguments);
    }

    /// <summary>The Kit version queries compile against; part of every cache key.</summary>
    internal string KitVersion { get; }

    /// <summary>What a compilation may cost.</summary>
    internal QueryLimits Limits { get; }

    /// <summary>The compile server's client (how many servers it started; the running one's id).</summary>
    internal CompileServerClient Server => _server;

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

    /// <summary>The cache key of <paramref name="code"/>: SHA-256 (hex) of the Kit version and the code.</summary>
    /// <param name="code">The agent's code.</param>
    /// <param name="contract">The active query or script contract.</param>
    /// <param name="timeCalls">Whether a script's calls are to be timed; the two modes have their own keys.</param>
    /// <returns>The key.</returns>
    internal string KeyFor(string code, CompileContract contract = CompileContract.Query, bool timeCalls = true)
    {
        ArgumentNullException.ThrowIfNull(code);
        var wrapper = contract == CompileContract.Script ? ScriptContract.Template.Value.Identity : QuerySource.Identity;
        var interop = contract == CompileContract.Script ? ScriptContract.ReferenceIdentity.Value : "";
        // The Host module version includes the build's compiler and pinned framework references
        // without loading their embedded metadata into the worker.
        var compiler = typeof(QueryCompiler).Module.ModuleVersionId;
        var kit = typeof(Kit).Module.ModuleVersionId;
        // An image compiled with timing switched off is never served once it is on, or the other way round.
        var calls = contract == CompileContract.Script && !timeCalls ? "untimed\n" : "";
        var text = string.Create(CultureInfo.InvariantCulture,
            $"{calls}{contract}\n{wrapper}\n{compiler}\n{kit}\n{interop.Length}:{interop}{KitVersion.Length}:{KitVersion}{code}");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    /// <summary>
    /// Compiles a query, without the cache. The result holds the compiled query: dispose it to
    /// unload the query's context.
    /// </summary>
    /// <param name="code">The agent's code: statements ending in <c>return …;</c>, or one expression.</param>
    /// <param name="cancellationToken">Cancels compilation (<see cref="OperationCanceledException"/>); the compile server is then replaced.</param>
    /// <returns>The compiled query, or a <c>compile_error</c> / <c>rejected_symbol</c> error.</returns>
    /// <exception cref="InvalidOperationException">Called on an STA thread.</exception>
    internal QueryCompileResult Compile(string code, CancellationToken cancellationToken = default) =>
        Compile(code, KeyFor(code), CompileContract.Query, cancellationToken);

    /// <summary>
    /// Starts and warms the compile server at worker start, and warms the worker's side (a small
    /// query compiled, loaded, run and unloaded), so the first real query meets DESIGN.md §13.1's
    /// 1 s target. Off the STA thread (a thread-pool thread at start), like every compilation.
    /// </summary>
    /// <returns>How long the warm-up took.</returns>
    /// <exception cref="InvalidOperationException">The warm-up query did not compile (a broken install), or this is an STA thread.</exception>
    internal TimeSpan Warm()
    {
        var started = Stopwatch.GetTimestamp();
        using (var result = Compile(QueryEmitter.WarmUpCode))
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
    /// Compiles, loads and prepares a small timed script, which is not run, so that the first write does not pay for the interop
    /// references and the rewriter. The worker does this in the background after ready: a script that arrives meanwhile waits
    /// for this one compilation at most.
    /// </summary>
    /// <param name="cancellationToken">The worker's stop: cancels the wait, and ends a compile server that hangs.</param>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    internal void WarmScripts(CancellationToken cancellationToken) =>
        Compile(QueryEmitter.WarmUpScript, KeyFor(QueryEmitter.WarmUpScript, CompileContract.Script), CompileContract.Script,
            cancellationToken).Dispose();

    /// <summary>Compiles a query whose key the caller already computed.</summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    /// <exception cref="InvalidOperationException">Called on an STA thread.</exception>
    internal QueryCompileResult Compile(string code, string key, CompileContract contract, CancellationToken cancellationToken,
        bool timeCalls = true)
    {
        ArgumentNullException.ThrowIfNull(code);
        // Compiling waits for the server for up to ServerWallClockLimit; on an STA thread that wait
        // would pump messages and let COM calls re-enter. Jobs are compiled before they reach the STA.
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            throw new InvalidOperationException("Queries are compiled off the STA thread (SPEC/01 §8.2): compile before queuing the job to the STA.");
        cancellationToken.ThrowIfCancellationRequested();
        var started = Stopwatch.GetTimestamp();
        if (code.Length > Limits.MaxCodeLength)
            return QueryCompileResult.Failed(QueryEmitter.TooLong(code.Length, Limits, contract), Stopwatch.GetElapsedTime(started));

        var response = _server.Compile(new CompileRequest(code, key, Limits, contract, timeCalls), cancellationToken);
        switch (response)
        {
            case CompileResponse.Compiled compiled:
                var query = Load(key, compiled, contract);
                if (compiled.Calls == CallTimingMode.Timed && !TryPrepare(query))
                {
                    query.ReleaseHold();
                    var plain = _server.Compile(new CompileRequest(code, key, Limits, contract, TimeCalls: false), cancellationToken);
                    if (plain is not CompileResponse.Compiled untimed)
                        return QueryCompileResult.Failed(QueryError.Compile("the script could not be compiled again without call timing"),
                            Stopwatch.GetElapsedTime(started), plain.ServerElapsed);
                    query = Load(key, untimed, contract);
                    query.Calls = CallTimingMode.Rejected;
                }
                return QueryCompileResult.Compiled(query, fromCache: false, Stopwatch.GetElapsedTime(started), response.ServerElapsed);
            case CompileResponse.Refused refused:
                return QueryCompileResult.Failed(refused.Error, Stopwatch.GetElapsedTime(started), response.ServerElapsed);
            case CompileResponse.Exhausted { Costly: true } costly:
                return QueryCompileResult.Failed(QueryError.Compile("the query is too costly to compile: " + costly.Reason + "; simplify it"), Stopwatch.GetElapsedTime(started), response.ServerElapsed);
            case CompileResponse.Exhausted failed:
                return QueryCompileResult.Failed(QueryError.Compile("the query could not be compiled: the compiler failed: " + failed.Reason), Stopwatch.GetElapsedTime(started), response.ServerElapsed);
            default:
                throw new UnreachableException();
        }
    }

    /// <summary>Prepares a timed script's methods; a test sets one that fails.</summary>
    internal Action<Assembly> Prepare { get; init; } = ScriptPreparation.Prepare;

    private bool TryPrepare(CompiledQuery query)
    {
        var started = Stopwatch.GetTimestamp();
#pragma warning disable CA1031 // Whatever the runtime rejects the rewritten image with, the script still runs, as compiled.
        try
        {
            Prepare(query.Assembly);
            query.PrepareTime = Stopwatch.GetElapsedTime(started);
            return true;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return false;
        }
#pragma warning restore CA1031
    }

    /// <summary>Ends the compile server.</summary>
    public void Dispose() => _server.Dispose();

    /// <summary>Loads emitted bytes into a collectible context of their own.</summary>
    private static CompiledQuery Load(string key, CompileResponse.Compiled compiled, CompileContract contract)
    {
        var context = new QueryLoadContext("SwAgentQuery " + key[..Math.Min(16, key.Length)]);
        try
        {
            using var image = new MemoryStream(compiled.Image, writable: false);
            using var symbols = new MemoryStream(compiled.Symbols, writable: false);
            var assembly = context.LoadFromStream(image, symbols);
            var isScript = contract == CompileContract.Script;
            var method = assembly.GetType(isScript ? ScriptContract.ClassName : QuerySource.ClassName, throwOnError: true)!
                .GetMethod(QuerySource.MethodName, BindingFlags.Public | BindingFlags.Static)!;
            var bytes = compiled.Image.LongLength + compiled.Symbols.LongLength;
            return isScript
                ? new CompiledQuery(key, context, method.CreateDelegate<Action<ScriptContext>>(), bytes) { Calls = compiled.Calls }
                : new CompiledQuery(key, context, method.CreateDelegate<Func<object?>>(), bytes);
        }
        catch
        {
            context.Unload();
            throw;
        }
    }
}
