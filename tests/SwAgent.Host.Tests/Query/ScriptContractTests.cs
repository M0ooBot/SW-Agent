using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Host.Query;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Query;

public sealed class ScriptContractTests
{
    [Theory]
    [InlineData(ClosedPartEdit.UpgradeCode, """Kit.Docs.UpgradeClosedPart(@"C:\Work\part.SLDPRT");""", "version upgrade grant")]
    [InlineData(ConfigurationSplitInspection.SourceCode, """Kit.Docs.SplitClosedPartConfigurations(@"C:\Work\part.SLDPRT", @"C:\Work\output", "{config}");""", "configuration split grant")]
    [InlineData(ConfigurationSplitInspection.OpenSourceCode, """Kit.Docs.SplitPartConfigurations(@"C:\Work\part.SLDPRT", @"C:\Work\output", "{config}");""", "configuration split grant")]
    [InlineData(PairedStandaloneEdit.Code, """Kit.Docs.EditOpenPart(@"C:\Work\part.SLDPRT", part => { });""", "live-part edit grant")]
    [InlineData(OpenPartVersionUpgrade.Code, """Kit.Docs.UpgradePartVersion(@"C:\Work\part.SLDPRT");""", "native part version upgrade grant")]
    public async Task The_reviewed_write_bodies_compile_and_require_an_exact_worker_grant(string body, string directBody, string grant)
    {
        using var cache = new QueryCache(Queries.Compiler);
        var cancel = TestContext.Current.CancellationToken;
        using var approved = cache.GetOrCompileScript(body, cancel);
        Assert.True(approved.Succeeded, approved.Error?.Message);
        using var direct = cache.GetOrCompileScript(directBody, cancel);
        Assert.True(direct.Succeeded, direct.Error?.Message);
        await InSta(() =>
        {
            var error = Assert.Throws<InvalidOperationException>(() =>
                direct.Query.ExecuteScript(new FakeKitRuntime(cancel: cancel), Context(cancel)));
            Assert.Contains(grant, error.Message, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task The_untitled_first_save_body_requires_the_worker_issued_grant()
    {
        using var cache = new QueryCache(Queries.Compiler);
        var cancel = TestContext.Current.CancellationToken;
        using var approved = cache.GetOrCompileScript(UntitledPartFirstSave.Code, cancel);
        Assert.True(approved.Succeeded, approved.Error?.Message);
        using var direct = cache.GetOrCompileScript("""Kit.Docs.FirstSaveOpenPart("Part2", @"C:\Work\first.SLDPRT");""", cancel);
        Assert.True(direct.Succeeded, direct.Error?.Message);
        await InSta(() =>
        {
            var error = Assert.Throws<InvalidOperationException>(() =>
                direct.Query.ExecuteScript(new FakeKitRuntime(cancel: cancel), Context(cancel)));
            Assert.Contains("no untitled first-save grant", error.Message, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task The_untitled_creation_body_compiles_and_checks_the_scoped_document()
    {
        using var cache = new QueryCache(Queries.Compiler);
        var cancel = TestContext.Current.CancellationToken;
        using var approved = cache.GetOrCompileScript(CreatedPartWriteScope.Code, cancel);
        Assert.True(approved.Succeeded, approved.Error?.Message);
        await InSta(() =>
        {
            var context = Context(cancel);
            approved.Query.ExecuteScript(new FakeKitRuntime(cancel: cancel), context);
            Assert.True(ResultOf(context)(out var result));
            Assert.False(result!.GetValue<bool>());
        });
    }

    [Fact]
    public async Task A_created_part_batch_snippet_compiles_and_requires_the_worker_grant()
    {
        using var cache = new QueryCache(Queries.Compiler);
        var cancel = TestContext.Current.CancellationToken;
        using var script = cache.GetOrCompileScript("using (Kit.Batch(ctx.Document!)) { }", cancel);
        Assert.True(script.Succeeded, script.Error?.Message);
        await InSta(() =>
        {
            var error = Assert.Throws<InvalidOperationException>(() =>
                script.Query.ExecuteScript(new FakeKitRuntime(cancel: cancel), Context(cancel, StandIn.Create<ModelDoc2>())));
            Assert.Contains("no model batch grant", error.Message, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task The_closed_export_snippet_compiles_but_a_read_context_has_no_export_grant()
    {
        using var cache = new QueryCache(Queries.Compiler);
        var cancel = TestContext.Current.CancellationToken;
        using var approved = cache.GetOrCompileScript(ClosedStepPlan.SupportedCode, cancel);
        Assert.True(approved.Succeeded, approved.Error?.Message);

        const string direct = """Kit.Docs.Export(@"C:\Work\part.sldprt", @"C:\Work\part.step");""";
        using var script = cache.GetOrCompileScript(direct, cancel);
        using var query = cache.GetOrCompile(direct + " return 0;", cancel);
        Assert.True(script.Succeeded, script.Error?.Message);
        Assert.False(query.Succeeded);
        Assert.Equal(ErrorCode.RejectedSymbol, query.Error.Code);

        await InSta(() =>
        {
            var error = Assert.Throws<InvalidOperationException>(() =>
                script.Query.ExecuteScript(new FakeKitRuntime(cancel: cancel), Context(cancel)));
            Assert.Contains("no document export grant", error.Message, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task The_reviewed_preference_export_compiles_and_requires_the_preference_grant()
    {
        using var cache = new QueryCache(Queries.Compiler);
        var cancel = TestContext.Current.CancellationToken;
        using var approved = cache.GetOrCompileScript(ClosedStepPlan.PreferenceCode, cancel);
        Assert.True(approved.Succeeded, approved.Error?.Message);
        const string direct = "Kit.Prefs.With(swUserPreferenceIntegerValue_e.swStepAP, 214, () => { });";
        using var script = cache.GetOrCompileScript(direct, cancel);
        Assert.True(script.Succeeded, script.Error?.Message);
        await InSta(() =>
        {
            var error = Assert.Throws<InvalidOperationException>(() =>
                script.Query.ExecuteScript(new FakeKitRuntime(cancel: cancel), Context(cancel)));
            Assert.Contains("no application preference grant", error.Message, StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData("""Kit.Features.SetDrivingDimension(part, ctx.Params.GetString("dimension"), ctx.Params.GetNumber("metres"));""")]
    [InlineData("""Kit.Features.Rename(part, ctx.Params.GetString("feature"), ctx.Params.GetString("newName"));""")]
    [InlineData("""Kit.Features.GroupInFolder(part, ctx.Params.GetString("feature"), ctx.Params.GetString("folder"));""")]
    public async Task The_native_edit_facade_compiles_but_a_read_context_has_no_grant(string operation)
    {
        var body = """Kit.Docs.EditClosedPart(ctx.Params.GetFiles("targets")[0], part => { using (Kit.Batch(part)) { """
            + operation + " } Kit.Docs.Save(part); });";
        using var cache = new QueryCache(Queries.Compiler);
        var cancel = TestContext.Current.CancellationToken;
        using var approved = cache.GetOrCompileScript(body, cancel);
        Assert.True(approved.Succeeded, approved.Error?.Message);
        using var direct = cache.GetOrCompileScript("""Kit.Docs.EditClosedPart(@"C:\Work\part.sldprt", _ => { });""", cancel);
        Assert.True(direct.Succeeded, direct.Error?.Message);
        await InSta(() =>
        {
            var error = Assert.Throws<InvalidOperationException>(() =>
                direct.Query.ExecuteScript(new FakeKitRuntime(cancel: cancel), Context(cancel)));
            Assert.Contains("no closed-part edit grant", error.Message, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task The_live_part_facade_compiles_without_exposing_save_or_a_read_context_grant()
    {
        using var cache = new QueryCache(Queries.Compiler);
        var cancel = TestContext.Current.CancellationToken;
        using var approved = cache.GetOrCompileScript(LivePartDimensionEdit.Code, cancel);
        Assert.True(approved.Succeeded, approved.Error?.Message);
        using var save = cache.GetOrCompileScript("""Kit.Docs.EditOpenPart(@"C:\Work\part.sldprt", part => Kit.Docs.Save(part));""", cancel);
        Assert.False(save.Succeeded);
        using var direct = cache.GetOrCompileScript("""Kit.Docs.EditOpenPart(@"C:\Work\part.sldprt", _ => { });""", cancel);
        Assert.True(direct.Succeeded, direct.Error?.Message);
        using var explicitSave = cache.GetOrCompileScript("""Kit.Docs.SaveOpenPart(@"C:\Work\part.sldprt");""", cancel);
        Assert.True(explicitSave.Succeeded, explicitSave.Error?.Message);
        await InSta(() =>
        {
            var error = Assert.Throws<InvalidOperationException>(() =>
                direct.Query.ExecuteScript(new FakeKitRuntime(cancel: cancel), Context(cancel)));
            Assert.Contains("no live-part edit grant", error.Message, StringComparison.Ordinal);
            var refusedSave = Assert.Throws<InvalidOperationException>(() =>
                explicitSave.Query.ExecuteScript(new FakeKitRuntime(cancel: cancel), Context(cancel)));
            Assert.Contains("no explicit open-part save grant", refusedSave.Message, StringComparison.Ordinal);
        });
    }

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

    [Theory]
    [InlineData("""Kit.Docs.FindOpenDocument("Part");""")]
    [InlineData("""Kit.Features.FindByName(null!, "Front Plane");""")]
    [InlineData("""Kit.Docs.WithActiveDocument(null!, () => { });""")]
    [InlineData("""Kit.Select.WithFeature(null!, null!, 0, () => { });""")]
    public void Kit_operations_with_handles_are_only_available_in_the_full_API_contract(string code)
    {
        using var compiler = new QueryCompiler();
        using var cache = new QueryCache(compiler);
        var cancel = TestContext.Current.CancellationToken;

        using var script = cache.GetOrCompileScript(code, cancel);
        Assert.True(script.Succeeded, script.Error?.Message);

        using var query = cache.GetOrCompile(code + " return 0;", cancel);
        Assert.False(query.Succeeded);
        Assert.Equal(ErrorCode.CompileError, query.Error.Code);
        Assert.Contains("SolidWorks.Interop.sldworks", query.Error.Message, StringComparison.Ordinal);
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
    [InlineData("new System.Threading.CancellationTokenSource(50);", "new CancellationTokenSource")]
    [InlineData("new System.Threading.CancellationTokenSource(TimeSpan.FromMilliseconds(50));", "new CancellationTokenSource")]
    [InlineData("using var source = new System.Threading.CancellationTokenSource(); source.CancelAfter(50);", "CancellationTokenSource.CancelAfter")]
    [InlineData("using var source = new System.Threading.CancellationTokenSource(); source.CancelAsync();", "CancellationTokenSource.CancelAsync")]
    [InlineData("new System.Threading.Tasks.Task(() => ctx.Sw.RevisionNumber()).RunSynchronously();", "Task.RunSynchronously")]
    [InlineData("new System.Threading.Tasks.Task<string>(() => ctx.Sw.RevisionNumber()).RunSynchronously(System.Threading.Tasks.TaskScheduler.Default);", "Task.RunSynchronously")]
    public void Explicit_background_dispatch_is_refused(string code, string member)
    {
        using var cache = new QueryCache(Queries.Compiler);
        using var script = cache.GetOrCompileScript(code, TestContext.Current.CancellationToken);
        Assert.False(script.Succeeded);
        Assert.Equal(ErrorCode.CompileError, script.Error.Code);
        Assert.Contains(script.Error.Problems, problem => problem.Name == member && problem.Line == 1);
    }

    [Theory]
    [InlineData("var doc = (ModelDoc2)ctx.Sw.ActiveDoc;\nctx.SetResult(doc is DPartDocEvents_Event);", "DPartDocEvents_Event", 2)]
    [InlineData("var doc = (ModelDoc2)ctx.Sw.ActiveDoc;\nvar events = doc as DAssemblyDocEvents_Event;", "DAssemblyDocEvents_Event", 2)]
    [InlineData("var doc = (ModelDoc2)ctx.Sw.ActiveDoc;\n((DPartDocEvents_Event)doc).ModifyNotify += () => 0;", "DPartDocEvents_Event", 2)]
    [InlineData("var doc = (ModelDoc2)ctx.Sw.ActiveDoc;\nswitch (doc) { case DDrawingDocEvents_Event drawing: break; }", "DDrawingDocEvents_Event", 2)]
    [InlineData("object app = ctx.Sw;\nctx.SetResult(app is DSldWorksEvents_Event { } events);", "DSldWorksEvents_Event", 2)]
    [InlineData("var doc = (ModelDoc2)ctx.Sw.ActiveDoc;\nctx.SetResult(typeof(DPartDocEvents_Event).Name);", "DPartDocEvents_Event", 2)]
    public void Event_interface_type_tests_and_casts_are_refused(string code, string type, int line)
    {
        using var cache = new QueryCache(Queries.Compiler);
        using var script = cache.GetOrCompileScript(code, TestContext.Current.CancellationToken);
        Assert.False(script.Succeeded);
        Assert.Equal(ErrorCode.CompileError, script.Error.Code);
        Assert.Contains(script.Error.Problems, problem => problem.Name == type && problem.Line == line && problem.Description.Contains("#51", StringComparison.Ordinal));
        Assert.Contains("IAssemblyDoc", script.Error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Document_interfaces_and_coclass_subscriptions_are_allowed()
    {
        using var cache = new QueryCache(Queries.Compiler);
        using var script = cache.GetOrCompileScript("""
            var doc = (ModelDoc2)ctx.Sw.ActiveDoc;
            if (doc is IAssemblyDoc)
            {
                var assembly = (AssemblyDoc)doc;
                AssemblyDoc again = assembly as AssemblyDoc;
                DAssemblyDocEvents_ModifyNotifyEventHandler modified = () => 0;
                assembly.ModifyNotify += modified;
                assembly.ModifyNotify -= modified;
            }
            """, TestContext.Current.CancellationToken);
        Assert.True(script.Succeeded, script.Error?.Message);
    }

    [Fact]
    public void Cancellation_without_a_timer_can_run_synchronously()
    {
        using var cache = new QueryCache(Queries.Compiler);
        using var script = cache.GetOrCompileScript("""
            using var source = new System.Threading.CancellationTokenSource();
            using var registration = source.Token.Register(() => ctx.Log("cancelled"));
            source.Cancel();
            """, TestContext.Current.CancellationToken);
        Assert.True(script.Succeeded, script.Error?.Message);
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

    [Fact]
    public async Task Unsupported_dom_and_dictionary_shapes_fail_explicitly()
    {
        var cancel = TestContext.Current.CancellationToken;
        await InSta(() =>
        {
            using var document = JsonDocument.Parse("""{"Count": 5}""");
            Assert.Contains("JSON DOM value", Reject(new { Data = document.RootElement }, cancel));
            Assert.Contains("JSON DOM value", Reject(JsonNode.Parse("""{"Count": 5}""")!, cancel));
            Assert.Contains("JSON DOM value", Reject(new JsonArray(1, 2), cancel));
            Assert.Contains("JSON DOM value", Reject(JsonValue.Create(12)!, cancel));

            var dictionary = new ReadOnlyMap(new Dictionary<string, int> { ["Count"] = 5 });
            Assert.Contains("generic-only dictionary", Reject(new { Data = dictionary }, cancel));

            var context = Context(cancel);
            context.SetResult(new Dictionary<string, int>(dictionary));
            Assert.True(ResultOf(context)(out var value));
            Assert.Equal("""{"Count":5}""", value?.ToJsonString());
        });
    }

    private sealed class ReadOnlyMap(Dictionary<string, int> entries) : IReadOnlyDictionary<string, int>
    {
        public int this[string key] => entries[key];
        public IEnumerable<string> Keys => entries.Keys;
        public IEnumerable<int> Values => entries.Values;
        public int Count => entries.Count;
        public bool ContainsKey(string key) => entries.ContainsKey(key);
        public bool TryGetValue(string key, out int value) => entries.TryGetValue(key, out value);
        public IEnumerator<KeyValuePair<string, int>> GetEnumerator() => entries.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static string Reject(object value, CancellationToken cancel)
    {
        var context = Context(cancel);
        var failure = Assert.Throws<QueryValueException>(() => context.SetResult(value));
        Assert.Throws<InvalidOperationException>(() => ResultOf(context)(out _));
        return failure.Message;
    }

    private sealed record Measurement(SwPath Path, double MassKg);

    internal static ScriptContext Context(CancellationToken cancel, ModelDoc2? document = null, ISldWorks? sw = null)
    {
        // Kit keeps its construction ABI internal to the worker.
        var ctor = typeof(ScriptContext).GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance).Single();
        var scriptParams = Activator.CreateInstance(typeof(ScriptParams),
            BindingFlags.NonPublic | BindingFlags.Instance, binder: null,
            args: [new Dictionary<string, object?>()], culture: null);
        var reporter = DispatchProxy.Create(ctor.GetParameters()[4].ParameterType, typeof(StandIn));
        Func<object?, JsonNode?> capture = value => QueryResultWalker.CaptureScriptResult(value, CallerContext.Wsl("Ubuntu"), cancel);
        return (ScriptContext)ctor.Invoke([sw ?? StandIn.Create<ISldWorks>(), scriptParams, false, document, reporter, capture, cancel]);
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
