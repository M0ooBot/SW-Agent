using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text;
using Basic.Reference.Assemblies;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Timing;
using SwAgent.Host.Query;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Query;

/// <summary>What the instrumented members stand for in <see cref="CallInstrumentationTests"/>.</summary>
public interface ITimedModel
{
    int Count { get; set; }
    object? this[int index] { get; }
    int this[string key] { get; set; }
    ITimedModel Self();
    void Swap(ref string left, ref string right);
    bool TryRead(string name, out object? value);
    T Echo<T>(T value);
    void Fail(Exception failure);
    void Nap(int milliseconds);
    void Run(Action body);
    event EventHandler Changed;
}

public sealed class TimedModel : ITimedModel
{
    public int Count { get; set; }
    public object? this[int index] => index;
    private readonly Dictionary<string, int> _named = [];
    public int this[string key]
    {
        get => _named.GetValueOrDefault(key);
        set => _named[key] = value;
    }
    public ITimedModel Self() => this;
    public void Swap(ref string left, ref string right) => (left, right) = (right, left);
    public bool TryRead(string name, out object? value)
    {
        value = name + "!";
        return true;
    }
    public T Echo<T>(T value) => value;
    public void Fail(Exception failure) => throw failure;
    public void Nap(int milliseconds) => Thread.Sleep(milliseconds);
    public void Run(Action body) => body();
    public event EventHandler? Changed;
    public int Subscribers => Changed?.GetInvocationList().Length ?? 0;
}

public sealed class CallInstrumentationTests
{
    private const string Body = """
        using System;
        using System.Collections.Generic;
        using SwAgent.Host.Tests.Query;
        public static class Script
        {
            public static List<object?> Run(ITimedModel model, ITimedModel? missing, Exception error)
            {
                var results = new List<object?>();
                string left = "l", right = "r";
                model.Swap(ref left, ref right);
                results.Add(left + right);
                results.Add(model.TryRead("a", out var read) ? read : null);
                model.Count = 3;
                model.Count += 2;
                results.Add(model.Count);
                results.Add(model[7]);
                results.Add(ReferenceEquals(model.Self().Self(), model));
                results.Add(model.Echo(model.Count > 1 ? "yes" : "no"));
                results.Add(model.Echo(model.Echo(4)));
                results.Add(missing?.Count);
                model.Changed += (_, _) => { };
                try { model.Fail(error); }
                catch (Exception caught) { results.Add(ReferenceEquals(caught, error)); }
                try { results.Add(missing!.Count); }
                catch (NullReferenceException) { results.Add("null"); }
                model.Run(() => model.Run(() => model.Nap(30)));
                model["k"] = 4;
                model["k"] += 3;
                results.Add(model["k"]);
                IEnumerable<int> Counts()
                {
                    for (var i = 0; i < 3; i++)
                        yield return model.Echo(model.Count + i);
                }
                results.Add(string.Join(",", Counts()));
                try { model.Fail(error); }
                catch (Exception caught) when (model.TryRead("f", out var seen) && (string?)seen == "f!") { results.Add(ReferenceEquals(caught, error)); }
                // Generic code that passes its own type parameter to a generic member.
                T Same<T>(T value) => model.Echo(model.Echo(new List<T> { value })[0]);
                results.Add(Same(9) + Same("s"));
                return results;
            }
        }
        """;

    private static readonly object?[] Expected = ["rl", "a!", 5, 7, true, "yes", 4, null, true, "null", 7, "5,6,7", true, "9s"];

    private static (byte[] Image, byte[] Symbols) Compile(string code)
    {
        var tree = CSharpSyntaxTree.ParseText(SourceText.From(code, Encoding.UTF8), path: "script",
            cancellationToken: TestContext.Current.CancellationToken);
        var compilation = CSharpCompilation.Create("Timed" + Guid.NewGuid().ToString("N"), [tree],
            [.. Net100.References.All, MetadataReference.CreateFromFile(typeof(ITimedModel).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Debug,
                nullableContextOptions: NullableContextOptions.Enable));
        using var image = new MemoryStream();
        using var symbols = new MemoryStream();
        var emitted = compilation.Emit(image, symbols, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(emitted.Success, string.Join("; ", emitted.Diagnostics));
        return (image.ToArray(), symbols.ToArray());
    }

    private static (byte[] Image, byte[] Symbols) Instrument((byte[] Image, byte[] Symbols) compiled)
    {
        var (image, symbols, mode) = CallInstrumentation.Rewrite(compiled.Image, compiled.Symbols,
            name => name == typeof(ITimedModel).Assembly.GetName().Name);
        Assert.Equal(CallTimingMode.Timed, mode);
        return (image, symbols);
    }

    private static Assembly Load((byte[] Image, byte[] Symbols) compiled)
    {
        using var image = new MemoryStream(compiled.Image);
        using var symbols = new MemoryStream(compiled.Symbols);
        return new AssemblyLoadContext(null, isCollectible: true).LoadFromStream(image, symbols);
    }

    private static MethodInfo Run(Assembly assembly) => assembly.GetType("Script")!.GetMethod("Run")!;

    [Fact]
    public void Instrumented_calls_give_the_same_results_refs_identity_and_exceptions()
    {
        var compiled = Compile(Body);
        var instrumented = Instrument(compiled);
        Assert.NotEqual(compiled.Image, instrumented.Image);
        foreach (var image in new[] { compiled, instrumented })
        {
            var model = new TimedModel();
            var assembly = Load(image);
            ScriptPreparation.Prepare(assembly);
            var result = (List<object?>)Run(assembly).Invoke(null, [model, null, new FormatException("x")])!;
            Assert.Equal(Expected, result);
            Assert.Equal(1, model.Subscribers);
        }
    }

    [Fact]
    public void Calls_are_counted_by_member_with_self_time_also_when_they_throw()
    {
        var run = Run(Load(Instrument(Compile(Body))));
        using var job = JobMeasurements.Start();
        run.Invoke(null, [new TimedModel(), null, new FormatException("x")]);
        var calls = job.Calls();
        var nap = calls[0];
        Assert.Equal(("ITimedModel.Nap", 1L), (nap.Member, nap.Count));
        Assert.True(nap.Ms >= 20, nap.Ms.ToString(CultureInfo.InvariantCulture));
        var byName = calls.ToDictionary(call => call.Member);
        // The two nested Run calls spent their time in Nap.
        Assert.Equal(2, byName["ITimedModel.Run"].Count);
        Assert.True(byName["ITimedModel.Run"].Ms < 20);
    }

    [Fact]
    public void A_rewrite_that_fails_gives_back_the_original_image()
    {
        byte[] image = [1, 2, 3], symbols = [4];
        var result = CallInstrumentation.Rewrite(image, symbols);
        Assert.Same(image, result.Image);
        Assert.Same(symbols, result.Symbols);
        Assert.Equal(CallTimingMode.RewriteFailed, result.Mode);
    }

    [Fact]
    public void A_rewrite_past_the_size_limit_is_dropped()
    {
        var emitter = new QueryEmitter();
        var cancel = TestContext.Current.CancellationToken;
        var plain = emitter.Emit(QueryEmitter.WarmUpScript, "a", QueryLimits.Default, CompileContract.Script, cancel, timeCalls: false);
        Assert.Equal(CallTimingMode.Off, plain.Calls);
        var timed = emitter.Emit(QueryEmitter.WarmUpScript, "a", QueryLimits.Default, CompileContract.Script, cancel);
        Assert.Equal(CallTimingMode.Timed, timed.Calls);
        var limit = plain.Image!.Length + plain.Symbols!.Length;
        Assert.True(timed.Image!.Length + timed.Symbols!.Length > limit);

        var capped = emitter.Emit(QueryEmitter.WarmUpScript, "a", QueryLimits.Default with { MaxImageBytes = limit },
            CompileContract.Script, cancel);

        Assert.Equal(CallTimingMode.TooLarge, capped.Calls);
        Assert.Equal(plain.Image, capped.Image);
    }

    [Fact]
    public void An_image_the_runtime_rejects_fails_when_it_is_prepared_not_when_it_runs()
    {
        var compiled = Compile("public static class Script { public static int Run() => 1; }");
        using var input = new MemoryStream(compiled.Image);
        using var module = Mono.Cecil.ModuleDefinition.ReadModule(input);
        var body = module.GetType("Script").Methods.Single(method => method.Name == "Run").Body;
        body.Instructions.Clear();
        body.Instructions.Add(Mono.Cecil.Cil.Instruction.Create(Mono.Cecil.Cil.OpCodes.Add));
        body.Instructions.Add(Mono.Cecil.Cil.Instruction.Create(Mono.Cecil.Cil.OpCodes.Ret));
        using var output = new MemoryStream();
        module.Write(output);
        var assembly = new AssemblyLoadContext(null, isCollectible: true).LoadFromStream(new MemoryStream(output.ToArray()));

        Assert.Throws<InvalidProgramException>(() => ScriptPreparation.Prepare(assembly));
    }

    [Fact]
    public void Preparing_runs_no_static_constructor()
    {
        var compiled = Compile("""
            public static class Script
            {
                static Script() => throw new System.InvalidOperationException("ran");
                public static int Value = 1;
                public static int Run() => Value;
            }
            """);
        ScriptPreparation.Prepare(Load(compiled));
    }

    [Fact]
    public void A_script_whose_rewrite_is_rejected_runs_as_compiled()
    {
        using var compiler = new QueryCompiler { Prepare = _ => throw new InvalidProgramException() };
        var lines = new List<string>();
        using var cache = new QueryCache(compiler) { ScriptCallsLog = lines.Add };

        using var script = cache.GetOrCompileScript("ctx.Log(\"x\");", TestContext.Current.CancellationToken);

        Assert.True(script.Succeeded, script.Error?.Message);
        Assert.Equal(CallTimingMode.Rejected, script.Query.Calls);
        Assert.DoesNotContain(AssemblyOf(script.Query).GetTypes(), type => type.Name == "<SwAgent>Calls");
        Assert.Contains("Rejected", Assert.Single(lines), StringComparison.Ordinal);
    }

    [Fact]
    public void Switching_timing_off_takes_effect_at_the_next_compile_and_keeps_the_modes_apart()
    {
        var on = true;
        using var cache = new QueryCache(Queries.Compiler) { TimeScriptCalls = () => on };
        var cancel = TestContext.Current.CancellationToken;
        CallTimingMode Mode()
        {
            using var script = cache.GetOrCompileScript("ctx.Log(\"switch\");", cancel);
            Assert.True(script.Succeeded, script.Error?.Message);
            return script.Query.Calls;
        }

        Assert.Equal(CallTimingMode.Timed, Mode());
        on = false;
        Assert.Equal(CallTimingMode.Off, Mode());
        on = true;
        Assert.Equal(CallTimingMode.Timed, Mode());
        Assert.Equal(2, cache.Count);
    }

    // What preparing and the warm-up cost, for the record; SWAGENT_PREPARE_OUT names a file for the figures.
    [Fact]
    public void Preparing_a_snippet_costs_little_beside_compiling_it()
    {
        using var compiler = new QueryCompiler();
        var warmed = compiler.Warm();
        compiler.WarmScripts(TestContext.Current.CancellationToken);
        using var cache = new QueryCache(compiler);
        var cancel = TestContext.Current.CancellationToken;
        var figures = new List<string> { string.Create(CultureInfo.InvariantCulture, $"warm-up {warmed.TotalMilliseconds:0} ms") };
        var prepares = new List<double>();
        for (var run = 0; run < 7; run++)
        {
            var code = "var part = (SolidWorks.Interop.sldworks.IPartDoc)ctx.Document!;\n" + string.Concat(Enumerable.Range(0, 40)
                .Select(i => $"var n{i} = ctx.Document!.GetTitle() + ctx.Sw.RevisionNumber(); ctx.Log(n{i}); ctx.Document.ClearSelection2(true);\n")) +
                $"ctx.Log(\"{run}\");";
            var clock = Stopwatch.StartNew();
            using var first = cache.GetOrCompileScript(code, cancel);
            var firstMs = clock.Elapsed.TotalMilliseconds;
            Assert.True(first.Succeeded, first.Error?.Message);
            Assert.Equal(CallTimingMode.Timed, first.Query.Calls);
            clock.Restart();
            using var again = cache.GetOrCompileScript(code, cancel);
            figures.Add(string.Create(CultureInfo.InvariantCulture,
                $"compile {firstMs:0} ms of which prepare {first.Query.PrepareTime.TotalMilliseconds:0.0} ms, cached {clock.Elapsed.TotalMilliseconds:0.0} ms"));
            prepares.Add(first.Query.PrepareTime.TotalMilliseconds);
        }
        var line = string.Join(System.Environment.NewLine, figures);
        TestContext.Current.TestOutputHelper!.WriteLine(line);
        if (System.Environment.GetEnvironmentVariable("SWAGENT_PREPARE_OUT") is { Length: > 0 } path)
            File.WriteAllText(path, line);
        // Loosely bounded, so a busy machine does not fail it.
        Assert.True(prepares.Order().ElementAt(3) < 500, line);
    }

    [Fact]
    public void A_thrown_call_keeps_the_scripts_line_in_the_stack_trace()
    {
        const string code = """
            public static class Script
            {
                public static void Run(SwAgent.Host.Tests.Query.ITimedModel model, System.Exception error)
                {
                    model.Count = 1;
                    model.Fail(error);
                }
            }
            """;
        var run = Run(Load(Instrument(Compile(code))));
        var thrown = Assert.Throws<TargetInvocationException>(() => run.Invoke(null, [new TimedModel(), new IOException("x")]));
        var frame = new StackTrace(thrown.InnerException!, fNeedFileInfo: true).GetFrames()
            .Single(item => item.GetFileName() == "script");
        Assert.Equal(6, frame.GetFileLineNumber());
    }

    [Fact]
    public void A_compiled_script_times_the_interop_members_and_still_runs()
    {
        using var cache = new QueryCache(Queries.Compiler);
        var cancel = TestContext.Current.CancellationToken;
        using var script = cache.GetOrCompileScript("""
            int errors = 0, warnings = 0;
            var model = ctx.Sw.OpenDoc6("a", 1, 0, "", ref errors, ref warnings);
            ctx.SetResult(new[] { errors, warnings, ctx.Sw.RevisionNumber().Length });
            """, cancel);
        Assert.True(script.Succeeded, script.Error?.Message);
        var sw = StandIn.Create<ISldWorks>(
            ("OpenDoc6", args => { args[4] = 2; args[5] = 3; return null; }),
            ("RevisionNumber", _ => "34.0.0"));
        Exception? failure = null;
        IReadOnlyList<(string Member, long Count, long Ms)> calls = [];
        IReadOnlyList<(string Name, long Ms)> phases = [];
        var thread = new Thread(() =>
        {
            try
            {
                using var job = JobMeasurements.Start();
                var context = ScriptContractTests.Context(cancel, sw: sw);
                script.Query.ExecuteScript(new FakeKitRuntime(cancel: cancel), context);
                calls = job.Calls();
                phases = job.Phases();
            }
#pragma warning disable CA1031 // Carried to the test's thread.
            catch (Exception error)
#pragma warning restore CA1031
            {
                failure = error;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.Null(failure);
        Assert.Equal(["ISldWorks.OpenDoc6", "ISldWorks.RevisionNumber", "ScriptContext.SetResult"],
            calls.Select(call => call.Member).Order(StringComparer.Ordinal));
        Assert.Equal(["snippet", "snippet/kit"], phases.Select(phase => phase.Name));
    }

    [Fact]
    public void Every_instrumented_method_of_a_varied_script_compiles_to_machine_code()
    {
        using var cache = new QueryCache(Queries.Compiler);
        using var script = cache.GetOrCompileScript("""
            var part = (IPartDoc)ctx.Document!;
            var names = (string[])ctx.Document!.GetConfigurationNames();
            double[] box = (double[])part.GetPartBox(true);
            ctx.Document.Extension.SelectByID2("a", "FACE", 0, 0, 0, false, 0, null, 0);
            ctx.Sw.Visible = !ctx.Sw.Visible;
            var feature = ctx.Document.FirstFeature() as Feature;
            while (feature != null) { _ = feature.Name; feature = (Feature)feature.GetNextFeature(); }
            using (Kit.Batch(ctx.Document!)) { }
            Kit.Prefs.With(swUserPreferenceToggle_e.swInputDimValOnCreate, false, () => ctx.Document.ClearSelection2(true));
            ctx.Log(Kit.Read.OpenDocuments().Count.ToString());
            """, TestContext.Current.CancellationToken);
        Assert.True(script.Succeeded, script.Error?.Message);
        var assembly = AssemblyOf(script.Query);
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance |
            BindingFlags.DeclaredOnly;
        var methods = assembly.GetTypes().SelectMany(type => type.GetMethods(all)).ToArray();
        Assert.Contains(methods, method => method.DeclaringType!.Name == "<SwAgent>Calls");
        foreach (var method in methods.Where(method => !method.ContainsGenericParameters))
            RuntimeHelpers.PrepareMethod(method.MethodHandle);
    }

    private static Assembly AssemblyOf(CompiledQuery query)
    {
        var run = (Delegate)typeof(CompiledQuery).GetField("_run", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(query)!;
        return run.Method.Module.Assembly;
    }

    // Measured, and bounded loosely so a busy machine does not fail it.
    [Fact]
    public void The_overhead_of_a_timed_call_is_under_a_few_microseconds()
    {
        const int Calls = 1_000_000;
        var code = """
            public static class Script
            {
                public static void Run(SwAgent.Host.Tests.Query.ITimedModel model, int calls)
                {
                    for (var i = 0; i < calls; i++)
                        model.Self();
                }
            }
            """;
        var compiled = Compile(code);
        var plain = Run(Load(compiled)).CreateDelegate<Action<ITimedModel, int>>();
        var timed = Run(Load(Instrument(compiled))).CreateDelegate<Action<ITimedModel, int>>();
        var model = new TimedModel();
        double Nanoseconds(Action<ITimedModel, int> run)
        {
            run(model, Calls); // warm
            return Enumerable.Range(0, 5).Min(_ =>
            {
                var clock = Stopwatch.StartNew();
                run(model, Calls);
                return clock.Elapsed.TotalNanoseconds / Calls;
            });
        }
        var baseline = Nanoseconds(plain);
        var outsideAJob = Nanoseconds(timed);
        double inAJob;
        using (JobMeasurements.Start())
            inAJob = Nanoseconds(timed);
        var line = string.Create(CultureInfo.InvariantCulture,
            $"ns per call: plain {baseline:0.0}, instrumented outside a job {outsideAJob:0.0}, in a job {inAJob:0.0}");
        TestContext.Current.TestOutputHelper!.WriteLine(line);
        if (System.Environment.GetEnvironmentVariable("SWAGENT_OVERHEAD_OUT") is { Length: > 0 } path)
            File.WriteAllText(path, line);
        Assert.True(inAJob - baseline < 5000, line);
    }
}
