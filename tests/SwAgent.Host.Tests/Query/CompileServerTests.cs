using System.Diagnostics;
using System.Globalization;
using System.Text;
using SwAgent.Core.Errors;
using SwAgent.Host.Query;
using SwAgent.Host.Query.Server;
using Xunit;
using static SwAgent.Host.Tests.Query.Queries;

namespace SwAgent.Host.Tests.Query;

/// <summary>
/// The compile server (review 4, coordinator decision A): queries compile in a child process with
/// a hard memory limit and a hard wall-clock kill; whatever a query costs, the worker (here, the
/// test process) only ever gets a compile_error, and the next query compiles in a fresh server.
/// </summary>
[Collection(nameof(QueryMemoryRunsAlone))]
public sealed class CompileServerTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string Doubling(int steps) =>
        "const string c0 = \"0123456789abcdef\";\n"
        + string.Concat(Enumerable.Range(1, steps).Select(i => string.Create(CultureInfo.InvariantCulture, $"const string c{i} = c{i - 1} + c{i - 1};\n")))
        + string.Create(CultureInfo.InvariantCulture, $"return c{steps}.Length;");

    internal static string NestedSums(int depth) =>
        new StringBuilder().Insert(0, "new[] { 1 }.Sum(x => ", depth).Append('1').Append(new string(')', depth)).ToString();

    private static string NestedQueries(int depth) =>
        string.Concat(Enumerable.Range(1, depth).Select(i => string.Create(CultureInfo.InvariantCulture, $"from a{i} in new[] {{ 1 }} select "))) + "1";

    [Fact]
    public void A_query_compiles_in_the_server_and_runs_in_the_worker()
    {
        using var result = Compile("Enumerable.Range(1, 3).Select(i => new { i, Twice = i * 2 })");
        Assert.True(result.Succeeded, result.Error?.Message);
        Assert.NotNull(result.ServerElapsed);
        Assert.Equal("[{ i = 1, Twice = 2 }, { i = 2, Twice = 4 }, { i = 3, Twice = 6 }]", result.Query.Execute(new FakeKitRuntime(), Render));
        Assert.NotEqual(Environment.ProcessId, Compiler.Server.ServerProcessId);
    }

    [Fact]
    public void Refusals_cross_the_process_boundary_whole()
    {
        var rejected = AssertFails("var x = 1;\n\"x\".GetType()", ErrorCode.CompileError);
        Assert.NotEmpty(rejected.Problems);
        var error = AssertFails("var a = 1;\nreturn \"x\".GetType();", ErrorCode.RejectedSymbol);
        var problem = Assert.Single(error.Problems);
        Assert.Equal(("System.Object.GetType()", 2, 8), (problem.Name, problem.Line, problem.Column));
    }

    [Fact]
    public void A_compilation_past_the_memory_limit_kills_the_server_and_the_next_one_compiles()
    {
        // The reviewer's doubling constants (22 steps: a 400 MB image, 2.2 GB peak), with the fast
        // refusal relaxed so the memory limit is what stops it.
        using var compiler = new QueryCompiler(new QueryLimits
        {
            MaxStringConstantLength = int.MaxValue,
            MaxImageBytes = long.MaxValue,
            ServerMemoryLimitBytes = 384L * 1024 * 1024,
            CompileBudget = TimeSpan.FromSeconds(60),
            ServerWallClockLimit = TimeSpan.FromSeconds(90),
        });
        using (var result = compiler.Compile(Doubling(22), Token))
        {
            Assert.False(result.Succeeded);
            Assert.Equal(ErrorCode.CompileError, result.Error.Code);
            Assert.Contains("the query is too costly to compile: it needed more than the compiler's 384 MiB of memory", result.Error.Message, StringComparison.Ordinal);
        }
        Assert.Null(compiler.Server.ServerProcessId);

        using var next = compiler.Compile("1 + 1", Token);
        Assert.True(next.Succeeded, next.Error?.Message);
        Assert.Equal(2, compiler.Server.Starts);
    }

    [Fact]
    public void A_compilation_past_the_wall_clock_limit_kills_the_server_and_the_next_one_compiles()
    {
        // Nested Sum lambdas past the fast limits bind for minutes without looking at the budget.
        using var compiler = new QueryCompiler(new QueryLimits
        {
            MaxLambdaNesting = 10,
            MaxBindingCost = QueryLimits.MaxBindingCostCeiling,
            CompileBudget = TimeSpan.FromSeconds(1),
            // The limit also covers starting a server: the next compilation below starts a fresh one (and its warm-up emit), which
            // on a loaded machine took longer than the 3 s this test once used. NestedSums(7) binds for minutes, so it still hits it.
            ServerWallClockLimit = TimeSpan.FromSeconds(15),
        });
        compiler.Warm();
        var pid = compiler.Server.ServerProcessId!.Value;
        var started = Stopwatch.StartNew();
        using (var result = compiler.Compile(NestedSums(7), Token))
        {
            Assert.False(result.Succeeded);
            Assert.Contains("the query is too costly to compile: it took longer than 15 s", result.Error.Message, StringComparison.Ordinal);
        }
        // The answer comes from the wall-clock kill (its message above), not from the compilation running to its end (minutes); how
        // soon after the 15 s limit depends on the machine's load, so the bound only rules out the latter.
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(90), $"answering took {started.Elapsed}");
        Assert.True(HasExited(pid), "the killed server is still running");

        using var next = compiler.Compile("1 + 1", Token);
        Assert.True(next.Succeeded, next.Error?.Message);
        Assert.Equal(2, compiler.Server.Starts);
    }

    [Fact]
    public void Cancelling_a_compilation_kills_the_server_and_the_next_one_compiles()
    {
        using var compiler = new QueryCompiler(new QueryLimits { MaxLambdaNesting = 10, MaxBindingCost = QueryLimits.MaxBindingCostCeiling });
        compiler.Warm();
        var pid = compiler.Server.ServerProcessId!.Value;
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        Assert.ThrowsAny<OperationCanceledException>(() => compiler.Compile(NestedSums(7), cancel.Token));
        Assert.True(HasExited(pid));
        using var next = compiler.Compile("2 + 2", Token);
        Assert.True(next.Succeeded, next.Error?.Message);
    }

    // --- Review of the compile server: a broken server is a dead server ----------------------------

    private static QueryCompiler FaultyCompiler(CompileServer.Fault fault) =>
        new(serverArguments: [CompileServer.FaultSwitch, fault.ToString()]);

    [Fact]
    public void A_server_that_answers_junk_is_killed_and_the_query_gets_a_compile_error()
    {
        Assert.SkipUnless(WorkerOptions.TestSwitchesAllowed, "Fault injection exists in Debug builds only.");
        using var compiler = FaultyCompiler(CompileServer.Fault.Junk);
        compiler.Server.Start(compiler.Limits, Token);
        var pid = compiler.Server.ServerProcessId!.Value;
        using var result = compiler.Compile("1 + 1", Token);
        Assert.False(result.Succeeded);
        Assert.Equal(ErrorCode.CompileError, result.Error.Code);
        Assert.Contains("the query could not be compiled: the compiler failed: it answered something that could not be read (InvalidDataException", result.Error.Message, StringComparison.Ordinal);
        Assert.Null(compiler.Server.ServerProcessId);
        Assert.True(HasExited(pid), "the out-of-step server is still running");
    }

    [Fact]
    public void A_server_that_dies_inside_a_frame_is_reported_by_its_exit_code()
    {
        Assert.SkipUnless(WorkerOptions.TestSwitchesAllowed, "Fault injection exists in Debug builds only.");
        using var compiler = FaultyCompiler(CompileServer.Fault.DieMidFrame);
        using var result = compiler.Compile("1 + 1", Token);
        Assert.False(result.Succeeded);
        Assert.Contains("the compiler failed: it stopped with exit code 0x00000005", result.Error.Message, StringComparison.Ordinal);
        Assert.Null(compiler.Server.ServerProcessId);
    }

    [Fact]
    public void What_the_server_prints_on_standard_output_does_not_disturb_the_protocol()
    {
        Assert.SkipUnless(WorkerOptions.TestSwitchesAllowed, "Fault injection exists in Debug builds only.");
        using var compiler = FaultyCompiler(CompileServer.Fault.Chatty);
        for (var i = 0; i < 3; i++)
        {
            using var result = compiler.Compile(string.Create(CultureInfo.InvariantCulture, $"{i} + 1"), Token);
            Assert.True(result.Succeeded, result.Error?.Message);
        }
        Assert.Equal(1, compiler.Server.Starts);
    }

    [Fact]
    public void Failed_starts_leak_no_handles()
    {
        // Each failed start makes pipes, a job and a standard-error pipe before CreateProcess fails; the leak this guards
        // against grew the count by 2 per start, 40 a round. The count is the whole process's, so a thread the runtime or
        // the runner starts meanwhile counts too (21 more in one round once, 2026-11-19; not seen again in 20 runs of the
        // suite beside a full build): the smallest growth of three rounds is judged, since a leak grows every round.
        using var compiler = new QueryCompiler(serverExecutable: Path.Combine(AppContext.BaseDirectory, "no-such-compile-server.exe"));
        using (compiler.Compile("1", Token))
        {
            // the first failure loads what failing loads once
        }
        var rounds = new List<(int Handles, int Threads)>();
        for (var round = 0; round < 3; round++)
        {
            var before = Counts();
            for (var i = 0; i < 20; i++)
            {
                using var result = compiler.Compile("1", Token);
                Assert.False(result.Succeeded);
            }
            var after = Counts();
            rounds.Add((after.Handles - before.Handles, after.Threads - before.Threads));
        }
        Assert.True(rounds.Min(r => r.Handles) < 10,
            "handles more after 20 failed starts, each round: " + string.Join("; ", rounds.Select(r => string.Create(CultureInfo.InvariantCulture, $"{r.Handles} ({r.Threads} threads more)"))));

        static (int Handles, int Threads) Counts()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            using var self = Process.GetCurrentProcess();
            return (self.HandleCount, self.Threads.Count);
        }
    }

    [Fact]
    public void A_program_that_is_not_the_compile_server_is_a_compile_error()
    {
        // The reviewer's reproduction: cmd.exe as the "server" (it ignores the pipes and exits).
        using var compiler = new QueryCompiler(serverExecutable: Path.Combine(Environment.SystemDirectory, "cmd.exe"));
        using var result = compiler.Compile("1 + 1", Token);
        Assert.False(result.Succeeded);
        Assert.Contains("the query could not be compiled: the compiler failed", result.Error.Message, StringComparison.Ordinal);
        Assert.Null(compiler.Server.ServerProcessId);
    }

    [Fact]
    public void A_server_that_cannot_start_is_a_compile_error()
    {
        using var compiler = new QueryCompiler(serverExecutable: Path.Combine(AppContext.BaseDirectory, "no-such-compile-server.exe"));
        using var result = compiler.Compile("1 + 1", Token);
        Assert.False(result.Succeeded);
        Assert.Contains("the query could not be compiled: the compiler failed: it could not be started", result.Error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Waiting_behind_another_compilation_observes_cancellation()
    {
        using var compiler = new QueryCompiler(new QueryLimits
        {
            MaxLambdaNesting = 10,
            MaxBindingCost = QueryLimits.MaxBindingCostCeiling,
            CompileBudget = TimeSpan.FromSeconds(1),
            ServerWallClockLimit = TimeSpan.FromSeconds(15),
        });
        compiler.Warm();
        var slow = Task.Run(() =>
        {
            using var result = compiler.Compile(NestedSums(7), Token);
            return result.Error?.Message;
        }, Token);
        // Wait until the slow compilation holds the server, rather than for a fixed time a busy machine may not honour.
        var waiting = Stopwatch.StartNew();
        while (!compiler.Server.Busy)
        {
            Assert.True(waiting.Elapsed < TimeSpan.FromSeconds(30), "the slow compilation never took the server");
            await Task.Delay(10, Token);
        }
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        Assert.ThrowsAny<OperationCanceledException>(() => compiler.Compile("1 + 1", cancel.Token));
        // The waiter gave up while the slow compilation still held the server: it did not wait for it (it runs to its 15 s limit).
        Assert.False(slow.IsCompleted, "the cancelled wait lasted until the slow compilation ended");
        Assert.Contains("took longer than 15 s", await slow, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Servers_started_at_once_inherit_only_their_own_pipes()
    {
        // The reviewer's repro: 8 clients at once, each server dying inside a frame. With inheritable
        // pipe ends, one server could inherit another's and keep its pipe open, so a death looked
        // like a compilation running to the wall clock ("too costly").
        Assert.SkipUnless(WorkerOptions.TestSwitchesAllowed, "Fault injection exists in Debug builds only.");
        var limits = new QueryLimits { ServerWallClockLimit = TimeSpan.FromSeconds(15) };
        var messages = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(
            () =>
            {
                using var compiler = new QueryCompiler(limits, serverArguments: [CompileServer.FaultSwitch, nameof(CompileServer.Fault.DieMidFrame)]);
                using var result = compiler.Compile(string.Create(CultureInfo.InvariantCulture, $"{i} + 1"), Token);
                return result.Error?.Message ?? "compiled";
            },
            Token)));
        Assert.All(messages, m => Assert.Contains("the query could not be compiled: the compiler failed: it stopped with exit code 0x00000005", m, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Disposing_the_compiler_during_a_compilation_is_a_compile_error()
    {
        var compiler = new QueryCompiler(new QueryLimits
        {
            MaxLambdaNesting = 10,
            MaxBindingCost = QueryLimits.MaxBindingCostCeiling,
            CompileBudget = TimeSpan.FromSeconds(5),
            ServerWallClockLimit = TimeSpan.FromSeconds(20),
        });
        compiler.Warm();
        var pid = compiler.Server.ServerProcessId!.Value;
        var slow = Task.Run(() =>
        {
            using var result = compiler.Compile(NestedSums(7), Token);
            return result.Error?.Message;
        }, Token);
        var waiting = Stopwatch.StartNew();
        while (!compiler.Server.Busy) // the slow compilation holds the server, however long its start takes on a busy machine
        {
            Assert.True(waiting.Elapsed < TimeSpan.FromSeconds(30), "the slow compilation never took the server");
            await Task.Delay(10, Token);
        }
        compiler.Dispose();
        var message = await slow;
        Assert.Contains("the query could not be compiled: the compiler failed: it was shut down", message, StringComparison.Ordinal);
        Assert.True(HasExited(pid));
        Assert.Throws<ObjectDisposedException>(() => compiler.Compile("1 + 1", Token));
    }

    [Theory]
    [InlineData(new[] { "a" }, "x a")]
    [InlineData(new[] { "a b" }, "x \"a b\"")]
    [InlineData(new[] { "" }, "x \"\"")]
    [InlineData(new[] { "say \"hi\"" }, "x \"say \\\"hi\\\"\"")]
    [InlineData(new[] { @"C:\dir with space\" }, @"x ""C:\dir with space\\""")]
    public void The_server_command_line_quotes_as_the_C_runtime_parses(string[] arguments, string expected)
    {
        Assert.Equal(expected, ServerProcess.CommandLine("x", arguments));
    }

    [Fact]
    public void Disposing_the_compiler_ends_its_server()
    {
        var compiler = new QueryCompiler();
        compiler.Warm();
        var pid = compiler.Server.ServerProcessId!.Value;
        compiler.Dispose();
        Assert.True(HasExited(pid));
    }

    [Theory]
    // The reviewer's round-4 probes, refused fast by the cheap checks (coordinator decision B).
    [InlineData(22, "a constant string in the query would be longer than 65,536 characters")]
    [InlineData(13, "a constant string in the query would be longer than 65,536 characters")]
    public void Doubling_constants_are_refused_before_binding(int steps, string expected)
    {
        // The message names the cheap check, so the constant was never bound (a time bound would only measure the machine's load).
        Assert.Contains(expected, AssertFails(Doubling(steps), ErrorCode.CompileError).Message, StringComparison.Ordinal);
        Assert.Equal("4096", Run(Doubling(8)));
    }

    [Fact]
    public void Nested_query_expressions_count_toward_the_binding_cost()
    {
        // Refused by the weighted count before binding, not by the compile budget's clock.
        Assert.Contains("too costly to compile (a weighted count of more than 10,000)", AssertFails(NestedQueries(14), ErrorCode.CompileError).Message, StringComparison.Ordinal);
        var deeper = AssertFails(NestedQueries(20), ErrorCode.CompileError).Message;
        Assert.Contains("too costly to compile", deeper, StringComparison.Ordinal);
        Assert.DoesNotContain("took longer than", deeper, StringComparison.Ordinal);
        AssertCompiles(NestedQueries(8));
    }

    [Fact]
    public void Width_at_lambda_depth_4_counts_toward_the_binding_cost()
    {
        // The reviewer's w4x5: 4 deep with 5 lambdas at each level ran away.
        static string Level(int depth, int width) => depth == 0
            ? "1"
            : "new[] { 1 }.Sum(x" + depth.ToString(CultureInfo.InvariantCulture) + " => "
                + string.Join(" + ", Enumerable.Repeat(Level(depth - 1, width), width)) + ")";
        Assert.Contains("too costly to compile", AssertFails(Level(4, 5), ErrorCode.CompileError).Message, StringComparison.Ordinal);
        AssertCompiles(Level(3, 2));
    }

    [Fact]
    public void Latency_of_a_warm_compile_through_the_server_is_close_to_in_process()
    {
        // Not asserted tightly: logged for the report (target: warm compile and transfer within
        // about 50 ms of compiling in-process).
        var output = TestContext.Current.TestOutputHelper;
        var cold = Stopwatch.StartNew();
        using (var compiler = new QueryCompiler())
        {
            using (var first = compiler.Compile("OpenDocuments().Select(d => d.Title).ToList()", Token))
                Assert.True(first.Succeeded, first.Error?.Message);
            cold.Stop();

            var emitter = new QueryEmitter();
            _ = emitter.Emit(QueryEmitter.WarmUpCode, "warm", QueryLimits.Default, Token);
            var server = new List<double>();
            var inProcess = new List<double>();
            for (var i = 0; i < 20; i++)
            {
                var code = string.Create(CultureInfo.InvariantCulture, $"OpenDocuments().Where(d => d.Title.Length > {i}).Select(d => new {{ d.Title, d.Type, N = {i} }}).ToList()");
                var sw = Stopwatch.StartNew();
                using (var result = compiler.Compile(code, Token))
                    Assert.True(result.Succeeded, result.Error?.Message);
                server.Add(sw.Elapsed.TotalMilliseconds);
                sw.Restart();
                var outcome = emitter.Emit(code + " ", "inproc" + i, QueryLimits.Default, Token);
                Assert.Null(outcome.Error);
                inProcess.Add(sw.Elapsed.TotalMilliseconds);
            }
            server.Sort();
            inProcess.Sort();
            var serverMedian = server[server.Count / 2];
            var inProcessMedian = inProcess[inProcess.Count / 2];
            output?.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"first compile (server start, warm-up, compile, transfer, load): {cold.Elapsed.TotalMilliseconds:F0} ms; warm compile through the server (median of 20, load included): {serverMedian:F1} ms; in-process emit: {inProcessMedian:F1} ms; overhead {serverMedian - inProcessMedian:F1} ms"));
            Assert.True(serverMedian < inProcessMedian + 500, $"server {serverMedian} ms vs in-process {inProcessMedian} ms");
        }
    }

    private static bool HasExited(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.WaitForExit(TimeSpan.FromSeconds(10));
        }
        catch (ArgumentException)
        {
            return true; // gone
        }
    }
}
