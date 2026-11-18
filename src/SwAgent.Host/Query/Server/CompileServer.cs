using System.Diagnostics;
using System.Globalization;

namespace SwAgent.Host.Query.Server;

/// <summary>
/// The compile server (SPEC/01 §8.2, DESIGN.md §4.1): <c>SwAgent.Host.exe --compile-server</c>,
/// started by the worker (<see cref="CompileServerClient"/>) in a job object with a memory limit,
/// and killed by it past a wall-clock limit. It has no SolidWorks and no COM: it reads compile
/// requests on its standard input and answers each on its standard output
/// (<see cref="CompileProtocol"/>), checking and emitting with <see cref="QueryEmitter"/> on a
/// thread with a 256 MiB stack. Whatever a query costs to compile is spent here, so it can never
/// exhaust or hang the worker. It warms Roslyn before serving and ends when its input ends.
/// </summary>
internal static class CompileServer
{
    /// <summary>The command-line switch that runs <c>SwAgent.Host.exe</c> as the compile server.</summary>
    internal const string Switch = "--compile-server";

    /// <summary>Exit code: the input ended (the worker closed it).</summary>
    internal const int ExitInputEnded = 0;

    /// <summary>Exit code: a compilation exhausted the server, which ended after answering.</summary>
    internal const int ExitExhausted = 3;

    /// <summary>Serves until the input ends.</summary>
    /// <param name="input">Requests.</param>
    /// <param name="output">Responses.</param>
    /// <returns>The exit code.</returns>
    internal static int Run(Stream input, Stream output)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        var exitCode = ExitInputEnded;
        var thread = new Thread(() => exitCode = Serve(input, output), ThreadStacks.QueryCompilerBytes)
        {
            Name = "SwAgent compile server",
        };
        thread.Start();
        thread.Join();
        return exitCode;
    }

    private static int Serve(Stream input, Stream output)
    {
        var emitter = new QueryEmitter();
        _ = emitter.Emit(QueryEmitter.WarmUpCode, "warm-up", QueryLimits.Default, CancellationToken.None);
        while (CompileProtocol.ReadRequest(input) is { } request)
        {
            var (response, exhausted) = Handle(emitter, request);
            CompileProtocol.Write(output, response);
            if (exhausted)
                return ExitExhausted;
        }
        return ExitInputEnded;
    }

    /// <summary>One request; never throws. Exhausted means the server must end after answering.</summary>
    private static (CompileResponse Response, bool Exhausted) Handle(QueryEmitter emitter, CompileRequest request)
    {
        var started = Stopwatch.GetTimestamp();
        CompileResponse response;
        var exhausted = false;
        try
        {
            using var budget = new CancellationTokenSource(request.Limits.CompileBudget);
            var outcome = emitter.Emit(request.Code, request.Key, request.Limits, budget.Token);
            response = outcome.Error is { } error
                ? new CompileResponse.Refused(error)
                : new CompileResponse.Compiled(outcome.Image!, outcome.Symbols!);
        }
        catch (OperationCanceledException)
        {
            response = new CompileResponse.Refused(QueryError.Compile(string.Create(CultureInfo.InvariantCulture,
                $"compiling the query took longer than {request.Limits.CompileBudget.TotalSeconds:0.#} s; simplify it")));
        }
        catch (InsufficientExecutionStackException)
        {
            response = new CompileResponse.Refused(QueryError.Compile("the query is nested too deeply to compile; simplify it"));
        }
        catch (OutOfMemoryException)
        {
            // The heap may be in any state now: answer, then end; the worker starts a fresh server.
            response = new CompileResponse.Exhausted(string.Create(CultureInfo.InvariantCulture,
                $"it needed more than the compiler's {request.Limits.ServerMemoryLimitBytes / (1024 * 1024)} MiB of memory"));
            exhausted = true;
        }
#pragma warning disable CA1031 // Any failure of the compiler is the query's compile_error, never the worker's crash.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            response = new CompileResponse.Exhausted($"the compiler failed ({ex.GetType().Name}: {ex.Message})");
            exhausted = true;
        }
        return (response with { ServerElapsed = Stopwatch.GetElapsedTime(started) }, exhausted);
    }
}
