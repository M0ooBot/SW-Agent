using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Errors;
using SwAgent.Host.Query;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Query;

public sealed class ScriptContractTests
{
    [Fact]
    public void Cache_keeps_full_api_scripts_out_of_the_query_contract()
    {
        using var compiler = new QueryCompiler();
        using var cache = new QueryCache(compiler);
        var cancel = TestContext.Current.CancellationToken;
        // Fully qualified so the query binds the same member and must use its allowlist.
        const string code = "_ = System.IO.Path.GetExtension(\"example.sldprt\");";
        using var script = cache.GetOrCompileScript(code, cancel);
        Assert.True(script.Succeeded, script.Error?.Message);
        using var again = cache.GetOrCompileScript(code, cancel);
        Assert.True(again.FromCache);
        using var query = cache.GetOrCompile(code, cancel);
        Assert.False(query.Succeeded);
        Assert.Equal(ErrorCode.RejectedSymbol, query.Error.Code);
        Assert.Equal(1, compiler.Server.Starts);
        Assert.NotEqual(compiler.KeyFor(code), compiler.KeyFor(code, CompileContract.Script));
    }

    [Fact]
    public void Script_compiles_typed_interop_and_the_exported_wrapper_matches()
    {
        using var cache = new QueryCache(Queries.Compiler);
        using var script = cache.GetOrCompileScript("""
            ISldWorks sw = ctx.Sw;
            ModelDoc2 doc = (ModelDoc2)sw.ActiveDoc;
            if (doc != null && doc.GetType() == (int)swDocumentTypes_e.swDocPART)
                ctx.SetResult(doc.GetTitle());
            """, TestContext.Current.CancellationToken);
        Assert.True(script.Succeeded, script.Error?.Message);

        var template = ScriptContract.Template.Value;
        Assert.Equal(template.Prefix + "// SWAGENT_SCRIPT_BODY" + template.Suffix,
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "ScriptWrapper.cs.template")).ReplaceLineEndings("\n"));
    }

    [Theory]
    [InlineData("ctx.Log(\"starting\");\nasync void Later() { await System.Threading.Tasks.Task.Yield(); }\nLater();", 2)]
    [InlineData("ctx.Log(\"starting\");\nAction later = async () => await System.Threading.Tasks.Task.Yield();", 2)]
    [InlineData("ctx.Log(\"starting\");\nctx.Unknown();", 2)]
    [InlineData("ctx.Log(\"starting\");\n#line 42 \"alternate\"\nctx.Unknown();", 2)]
    [InlineData("ctx.Log(\"starting\");\nctx.SetResult(,);", 2)]
    public void Bad_script_reports_body_line(string code, int line)
    {
        using var cache = new QueryCache(Queries.Compiler);
        using var script = cache.GetOrCompileScript(code, TestContext.Current.CancellationToken);
        Assert.False(script.Succeeded);
        Assert.Equal(ErrorCode.CompileError, script.Error.Code);
        Assert.Contains(script.Error.Problems, problem => problem.Line == line);
    }

    [Theory]
    [InlineData("System.Threading.Tasks.Task.Run(() => ctx.Sw.RevisionNumber());", "Task.Run")]
    [InlineData("new System.Threading.Thread(() => ctx.Sw.RevisionNumber()).Start();", "Thread.Start")]
    [InlineData("System.Threading.ThreadPool.QueueUserWorkItem(_ => ctx.Sw.RevisionNumber());", "ThreadPool.QueueUserWorkItem")]
    [InlineData("System.Threading.Tasks.Parallel.For(0, 5, _ => ctx.Sw.RevisionNumber());", "Parallel.For")]
    [InlineData("Enumerable.Range(0, 5).AsParallel().ForAll(_ => ctx.Sw.RevisionNumber());", "ParallelEnumerable.AsParallel")]
    [InlineData("Func<Action, System.Threading.Tasks.Task> schedule = System.Threading.Tasks.Task.Run;", "Task.Run")]
    public void Explicit_background_dispatch_is_refused(string code, string member)
    {
        using var cache = new QueryCache(Queries.Compiler);
        using var script = cache.GetOrCompileScript(code, TestContext.Current.CancellationToken);
        Assert.False(script.Succeeded);
        Assert.Equal(ErrorCode.CompileError, script.Error.Code);
        Assert.Contains(script.Error.Problems, problem => problem.Name == member && problem.Line == 1);
    }

    [Fact]
    public async Task Script_execution_captures_the_value_before_the_script_mutates_it()
    {
        using var cache = new QueryCache(Queries.Compiler);
        using var script = cache.GetOrCompileScript("""
            var samples = new[] { 13, 21 };
            ctx.SetResult(new { Samples = samples, Title = "part" });
            samples[0] = -1;
            """, TestContext.Current.CancellationToken);
        Assert.True(script.Succeeded, script.Error?.Message);
        var cancel = TestContext.Current.CancellationToken;
        await InSta(() =>
        {
            var context = Context(cancel);
            script.Query.ExecuteScript(new FakeKitRuntime(cancel: cancel), context);
            Assert.True(ResultOf(context)(out var result));
            Assert.Equal("""{"Samples":[13,21],"Title":"part"}""", result?.ToJsonString());
        });
    }

    [Fact]
    public async Task Capture_distinguishes_no_value_from_null_and_refuses_a_second_call()
    {
        var cancel = TestContext.Current.CancellationToken;
        await InSta(() =>
        {
            var context = Context(cancel);
            Assert.False(ResultOf(context)(out _));
            context.SetResult(null);
            Assert.True(ResultOf(context)(out var value));
            Assert.Null(value);
            Assert.Throws<InvalidOperationException>(() => context.SetResult(null));
            Assert.Throws<InvalidOperationException>(() => ResultOf(context)(out _));
        });
    }

    [Fact]
    public async Task Capture_uses_path_style_and_accepts_records_but_refuses_cycles_com_and_nonfinite_numbers()
    {
        var cancel = TestContext.Current.CancellationToken;
        await InSta(() =>
        {
            var context = Context(cancel);
            context.SetResult(new Measurement(@"C:\Work\a.sldprt", 1.5));
            Assert.True(ResultOf(context)(out var value));
            Assert.Equal("""{"Path":"/mnt/c/Work/a.sldprt","MassKg":1.5}""", value?.ToJsonString());

            List<object> cycle = [];
            cycle.Add(cycle);
            Assert.Contains("cycle", Reject(cycle, cancel));
            Assert.Contains("nonfinite", Reject(new Measurement(@"C:\Work\a.sldprt", double.NaN), cancel));
            Assert.Contains("nonfinite", Reject(new Dictionary<double, int> { [double.PositiveInfinity] = 1 }, cancel));
            Assert.Contains("cannot be returned", Reject(new object(), cancel));

            // The system dictionary supplies an unrelated COM object without attaching to SolidWorks.
            var type = Type.GetTypeFromProgID("Scripting.Dictionary", throwOnError: true)!;
            var com = Activator.CreateInstance(type)!;
            try
            {
                Assert.Contains("COM object", Reject(new { Value = com }, cancel));
            }
            finally
            {
                _ = Marshal.FinalReleaseComObject(com);
            }
        });
    }

    private static string Reject(object value, CancellationToken cancel)
    {
        var context = Context(cancel);
        var failure = Assert.Throws<QueryValueException>(() => context.SetResult(value));
        Assert.Throws<InvalidOperationException>(() => ResultOf(context)(out _));
        return failure.Message;
    }

    private sealed record Measurement(SwPath Path, double MassKg);

    private static ScriptContext Context(CancellationToken cancel)
    {
        // Kit keeps its construction ABI internal to the worker.
        var ctor = typeof(ScriptContext).GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance).Single();
        var scriptParams = Activator.CreateInstance(typeof(ScriptParams),
            BindingFlags.NonPublic | BindingFlags.Instance, binder: null,
            args: [new Dictionary<string, object?>()], culture: null);
        var reporter = DispatchProxy.Create(ctor.GetParameters()[4].ParameterType, typeof(StandIn));
        Func<object?, JsonNode?> capture = value => QueryResultWalker.CaptureScriptResult(value, CallerContext.Wsl("Ubuntu"), cancel);
        return (ScriptContext)ctor.Invoke([StandIn.Create<ISldWorks>(), scriptParams, false, null, reporter, capture, cancel]);
    }

    private delegate bool TryGetResult(out JsonNode? value);

    private static TryGetResult ResultOf(ScriptContext context) =>
        typeof(ScriptContext).GetMethod("TryGetResult", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<TryGetResult>(context);

    private static Task InSta(Action test)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                test();
                completion.SetResult();
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task.WaitAsync(TestContext.Current.CancellationToken);
    }
}
