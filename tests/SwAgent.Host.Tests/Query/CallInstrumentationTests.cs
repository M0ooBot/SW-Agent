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
                return results;
            }
        }
        """;

    private static readonly object?[] Expected = ["rl", "a!", 5, 7, true, "yes", 4, null, true, "null"];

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

    private static (byte[] Image, byte[] Symbols) Instrument((byte[] Image, byte[] Symbols) compiled) =>
        CallInstrumentation.Rewrite(compiled.Image, compiled.Symbols, name => name == typeof(ITimedModel).Assembly.GetName().Name);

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
            var result = (List<object?>)Run(Load(image)).Invoke(null, [model, null, new FormatException("x")])!;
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
