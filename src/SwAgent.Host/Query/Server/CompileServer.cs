using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;

namespace SwAgent.Host.Query.Server;

/// <summary>
/// The compile server (SPEC/01 §8.2, DESIGN.md §4.1): <c>SwAgent.Host.exe --compile-server
/// &lt;in&gt; &lt;out&gt;</c>, started by the worker (<see cref="CompileServerClient"/>) in a job object with a
/// memory limit, and killed by it past a wall-clock limit. It has no SolidWorks and no COM: it
/// reads compile requests from one inherited anonymous pipe and answers each on the other
/// (<see cref="CompileProtocol"/>), checking and emitting with <see cref="QueryEmitter"/> on a
/// thread with a 256 MiB stack. The protocol never shares standard output, which is silenced, so
/// nothing the runtime or a library prints can corrupt it. Whatever a query costs to compile is
/// spent here, so it can never exhaust or hang the worker. It warms Roslyn before serving and ends
/// when its input ends.
/// </summary>
internal static class CompileServer
{
    /// <summary>The command-line switch that runs <c>SwAgent.Host.exe</c> as the compile server.</summary>
    internal const string Switch = "--compile-server";

    /// <summary>Debug-only switch that makes the server misbehave, for the client's tests (<see cref="Fault"/>).</summary>
    internal const string FaultSwitch = "--test-fault";

    /// <summary>Exit code: the input ended (the worker closed it).</summary>
    internal const int ExitInputEnded = 0;

    /// <summary>Exit code: the command line was wrong.</summary>
    internal const int ExitUsage = 2;

    /// <summary>Exit code: a compilation exhausted the server, which ended after answering.</summary>
    internal const int ExitExhausted = 3;

    /// <summary>Exit code: <see cref="Fault.DieMidFrame"/>.</summary>
    internal const int ExitFault = 5;

    /// <summary>Ways the server misbehaves on purpose (Debug builds only), so tests see the client survive them.</summary>
    internal enum Fault
    {
        /// <summary>Behaves.</summary>
        None,

        /// <summary>Answers each request with a well-framed but unreadable response.</summary>
        Junk,

        /// <summary>Writes the start of a response frame, then exits.</summary>
        DieMidFrame,

        /// <summary>Floods its real standard output before each answer, which must not disturb the protocol.</summary>
        Chatty,
    }

    /// <summary>Runs the compile server from its command line (after <see cref="Switch"/>).</summary>
    /// <param name="args">The input and output pipe handles; in Debug builds, optionally <see cref="FaultSwitch"/> and a <see cref="Fault"/>.</param>
    /// <returns>The exit code.</returns>
    internal static int RunFromCommandLine(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var fault = Fault.None;
        var usable = args.Count == 2
            || args.Count == 4 && WorkerOptions.TestSwitchesAllowed && args[2] == FaultSwitch && Enum.TryParse(args[3], ignoreCase: true, out fault);
        if (!usable)
        {
            Console.Error.WriteLine($"usage: SwAgent.Host.exe {Switch} <input pipe handle> <output pipe handle>");
            return ExitUsage;
        }
        // Standard output is not the protocol; silence it so a stray write cannot block on a full pipe.
        Console.SetOut(TextWriter.Null);
        using var input = new AnonymousPipeClientStream(PipeDirection.In, args[0]);
        using var output = new AnonymousPipeClientStream(PipeDirection.Out, args[1]);
        return Run(input, output, fault);
    }

    /// <summary>Serves until the input ends, on a thread with a 256 MiB stack.</summary>
    /// <param name="input">Requests.</param>
    /// <param name="output">Responses.</param>
    /// <param name="fault">How to misbehave (tests only).</param>
    /// <returns>The exit code.</returns>
    internal static int Run(Stream input, Stream output, Fault fault = Fault.None)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        var exitCode = ExitInputEnded;
        var thread = new Thread(() => exitCode = Serve(input, output, fault), ThreadStacks.QueryCompilerBytes)
        {
            Name = "SwAgent compile server",
        };
        thread.Start();
        thread.Join();
        return exitCode;
    }

    private static int Serve(Stream input, Stream output, Fault fault)
    {
        var emitter = new QueryEmitter();
        _ = emitter.Emit(QueryEmitter.WarmUpCode, "warm-up", QueryLimits.Default, CancellationToken.None);
        WarmScripts(emitter);
        while (CompileProtocol.ReadRequest(input) is { } request)
        {
            switch (fault)
            {
                case Fault.Junk:
                    WriteRaw(output, length: 5, [0xFF, 1, 2, 3, 4]);
                    continue;
                case Fault.DieMidFrame:
                    WriteRaw(output, length: 100, [1, 2, 3]);
                    return ExitFault;
                case Fault.Chatty:
                    using (var stdout = Console.OpenStandardOutput())
                        stdout.Write(new byte[256 * 1024]);
                    break;
            }
            var (response, exhausted) = Handle(emitter, request);
            CompileProtocol.Write(output, response);
            if (exhausted)
                return ExitExhausted;
        }
        return ExitInputEnded;
    }

    // A script also loads the interop references and the rewriter that times its calls, which the first write would otherwise pay.
    private static void WarmScripts(QueryEmitter emitter)
    {
#pragma warning disable CA1031 // A warm-up only saves time: the request that needs what failed here reports it.
        try
        {
            _ = emitter.Emit(QueryEmitter.WarmUpScript, "warm-up-script", QueryLimits.Default, CompileContract.Script,
                CancellationToken.None);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
        }
#pragma warning restore CA1031
    }

    private static void WriteRaw(Stream output, int length, byte[] payload)
    {
        Span<byte> header = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, length);
        output.Write(header);
        output.Write(payload);
        output.Flush();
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
            var outcome = emitter.Emit(request.Code, request.Key, request.Limits, request.Contract, budget.Token, request.TimeCalls);
            response = outcome.Error is { } error
                ? new CompileResponse.Refused(error)
                : new CompileResponse.Compiled(outcome.Image!, outcome.Symbols!, outcome.Calls);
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
            response = new CompileResponse.Exhausted(CompileServerClient.MemoryReason(request.Limits), Costly: true);
            exhausted = true;
        }
#pragma warning disable CA1031 // Any failure of the compiler is the query's compile_error, never the worker's crash.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            response = new CompileResponse.Exhausted($"{ex.GetType().Name}: {ex.Message}", Costly: false);
            exhausted = true;
        }
        return (response with { ServerElapsed = Stopwatch.GetElapsedTime(started) }, exhausted);
    }
}
