using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;
using SwAgent.Host.Connection;
using SwAgent.Host.Jobs;
using SwAgent.Host.Journal;
using SwAgent.Host.Query;
using SwAgent.Host.Sta;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>
/// <c>sw_query</c> jobs through the runner (SPEC/01 §8.2, DESIGN.md §10.5, §11.1), with the real
/// compile server and no SolidWorks: compiled off the STA thread before the run, run and walked
/// into JSON on the STA with the job's runtime, phases <c>compiling</c>, <c>running</c>,
/// <c>serialising</c>; compile errors and refused symbols as such; run-time failures mapped;
/// cancellation honoured while compiling, running and walking; a long list cut and kept in full.
/// </summary>
public sealed class QueryJobTests : IDisposable
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(60);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "SwAgent.Host.Tests", Guid.NewGuid().ToString("N"));
    private readonly StaRunner _sta = new("test STA", new ComMessageFilter());
    private readonly FakeFinder _finder = new();
    private readonly TestLog _log = new();
    private readonly List<IpcMessage> _sent = [];
    private readonly SolidWorksConnection _connection;
    private readonly DataRoot _dataRoot;
    private readonly QueryCache _cache = new(Query.Queries.Compiler);

    public QueryJobTests()
    {
        _connection = new SolidWorksConnection(_sta, _finder, null, _log, (_, _) => null);
        _dataRoot = new DataRoot(_root);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_query_that_touches_no_solidworks_runs_without_it()
    {
        var result = await Run(QueryJob("return 1 + 1;"), Ct);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("2", result.Value!.Value.GetRawText());
        Assert.Equal([JobPhase.Compiling, JobPhase.Running, JobPhase.Serialising], Phases());
        Assert.False(result.Truncated);
    }

    [Fact]
    public async Task Linq_over_constants_returns_objects_in_declaration_order()
    {
        var result = await Run(QueryJob("Enumerable.Range(1, 3).Select(i => new { N = i, Square = i * i, Name = \"x\" + i })"), Ct);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("""[{"N":1,"Square":1,"Name":"x1"},{"N":2,"Square":4,"Name":"x2"},{"N":3,"Square":9,"Name":"x3"}]""", result.Value!.Value.GetRawText());
    }

    [Fact]
    public async Task A_query_returning_null_succeeds_with_null()
    {
        var result = await Run(QueryJob("string? s = null;\nreturn s;"), Ct);
        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(JsonValueKind.Null, result.Value!.Value.ValueKind);
    }

    [Fact]
    public async Task Paths_come_back_in_the_callers_style()
    {
        var result = await Run(QueryJob("(SwPath)\"/mnt/c/Work/a.sldprt\"", CallerInfo.Wsl("Ubuntu")), Ct);
        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("/mnt/c/Work/a.sldprt", result.Value!.Value.GetString());
    }

    [Fact]
    public async Task Kit_read_without_solidworks_is_sw_not_running()
    {
        var result = await Run(QueryJob("Read.OpenDocuments().Count"), Ct);
        Assert.Equal(ErrorCode.SwNotRunning, result.Error?.Code);
    }

    [Fact]
    public async Task An_observed_query_issues_state_only_for_a_completed_read_of_the_bound_part()
    {
        var reads = 0;
        var driftOnRead = false;
        DPartDocEvents_DimensionChangeNotifyEventHandler? dimensionChanged = null;
        DPartDocEvents_FileSavePostNotifyEventHandler? saved = null;
        var configuration = StandIn.Create<Configuration>(("get_Name", _ => "Default"));
        var manager = StandIn.Create<ConfigurationManager>(("get_ActiveConfiguration", _ => configuration));
        var eventMembers = typeof(DPartDocEvents_Event).GetMethods()
            .Select(method => (method.Name, (Func<object?[], object?>)(_ => null)))
            .ToDictionary(entry => entry.Name, entry => entry.Item2, StringComparer.Ordinal);
        eventMembers["add_DimensionChangeNotify"] = args =>
        {
            dimensionChanged += (DPartDocEvents_DimensionChangeNotifyEventHandler)args[0]!;
            return null;
        };
        eventMembers["remove_DimensionChangeNotify"] = args =>
        {
            dimensionChanged -= (DPartDocEvents_DimensionChangeNotifyEventHandler)args[0]!;
            return null;
        };
        eventMembers["add_FileSavePostNotify"] = args =>
        {
            saved += (DPartDocEvents_FileSavePostNotifyEventHandler)args[0]!;
            return null;
        };
        eventMembers["remove_FileSavePostNotify"] = args =>
        {
            saved -= (DPartDocEvents_FileSavePostNotifyEventHandler)args[0]!;
            return null;
        };
        var model = StandIn.Create<MeasuredPart>([.. eventMembers.Select(entry => (entry.Key, entry.Value)),
            ("GetType", _ => 1),
            ("GetUpdateStamp", _ => 5),
            ("GetSaveFlag", _ => true),
            ("get_ConfigurationManager", _ => manager),
            ("get_Visible", _ => true),
            ("GetPathName", _ => ""),
            ("GetTitle", _ => "Measured"),
            ("FirstFeature", _ =>
            {
                reads++;
                if (driftOnRead)
                    dimensionChanged?.Invoke(new object());
                return null;
            })]);
        var bystander = StandIn.Create<ModelDoc2>(("GetTitle", _ => "Bystander"),
            ("GetUpdateStamp", _ => throw new InvalidOperationException("A bystander's state must not be sampled.")));
        object[] documents = [model, bystander];
        var app = StandIn.Create<ISldWorks>(("GetDocuments", _ => documents),
            ("GetDocumentCount", _ => documents.Length), ("get_ActiveDoc", _ => null));
        _finder.Next(FakeFinder.Instance() with { App = app });
        await _sta.RunAsync(_connection.TryAttach).WaitAsync(Generous, Ct);

        const string code = """Read.FeatureTree("doc:Measured").Count""";
        var valid = await Run(ObservedJob(code), Ct);
        Assert.True(valid.Ok, valid.Error?.Message);
        var result = valid.Value!.Value;
        Assert.Equal(0, result.GetProperty("result").GetInt32());
        var observation = result.GetProperty("observation");
        var token = observation.GetProperty("stateToken").GetString();
        var reference = observation.GetProperty("documentRef").GetString()!;
        Assert.Equal("Default", observation.GetProperty("configuration").GetString());
        Assert.Equal(5, observation.GetProperty("stamp").GetInt32());
        Assert.True(observation.GetProperty("dirty").GetBoolean());
        Assert.Equal(1, reads);

        var request = new AgentWriteRequest(new InstanceRef(1, DateTimeOffset.UnixEpoch), "ctx.SetResult(1);",
            "edits-open-document", ["doc:Measured"], null, new JsonObject(), null, "Default", "agent-managed",
            "Update a measured part", "test-worker", token);
        await _sta.RunAsync(() =>
        {
            using var document = AgentDocuments.Resolve(app, reference);
            Assert.Equal(token, AgentDocuments.RequireMeasurement(app, document, request).Token);
            Assert.NotNull(dimensionChanged);
            dimensionChanged.Invoke(new object());
            Assert.Throws<StaleMeasurementException>(() => AgentDocuments.RequireMeasurement(app, document, request));
        }).WaitAsync(Generous, Ct);

        var wrongTarget = await Run(ObservedJob("""Read.FeatureTree("doc:Other").Count"""), Ct);
        Assert.Equal(ErrorCode.QueryFailed, wrongTarget.Error?.Code);
        Assert.Equal(1, reads);
        var noRead = await Run(ObservedJob("1"), Ct);
        Assert.Equal(ErrorCode.QueryFailed, noRead.Error?.Code);

        driftOnRead = true;
        var drifted = await Run(ObservedJob(code), Ct);
        Assert.Equal(ErrorCode.QueryFailed, drifted.Error?.Code);
        Assert.Equal(2, reads);

        driftOnRead = false;
        // Use distinct save names so the full verification log would have exceeded its history limit.
        await _sta.RunAsync(() =>
        {
            Assert.NotNull(saved);
            for (var save = 0; save < 520; save++)
                saved.Invoke(0, "save-" + save);
        }).WaitAsync(Generous, Ct);
        var renewed = await Run(ObservedJob(code), Ct);
        Assert.True(renewed.Ok, renewed.Error?.Message);
        Assert.NotEqual(token, renewed.Value!.Value.GetProperty("observation").GetProperty("stateToken").GetString());

        await _sta.RunAsync(() =>
        {
            documents = [];
            Assert.Empty(AgentDocuments.Inventory(app));
            Assert.Null(dimensionChanged);
            Assert.Null(saved);
        }).WaitAsync(Generous, Ct);
    }

    private static RunMessage ObservedJob(string code) => new(JobId.New(), JobKind.Query,
        JsonSerializer.SerializeToElement(new { code, observeDocument = "doc:Measured" }), CallerInfo.Windows,
        new JobDeadlines(30_000, 600_000));

    [Fact]
    public async Task A_lazy_sequence_calling_kit_while_walked_still_finds_the_jobs_runtime()
    {
        // Materialised inside Execute: outside it, Kit would say "only inside a SW-Agent job" (query_failed).
        var result = await Run(QueryJob("Enumerable.Range(0, 2).Select(i => Read.OpenDocuments().Count)"), Ct);
        Assert.Equal(ErrorCode.SwNotRunning, result.Error?.Code);
        Assert.Contains(JobPhase.Serialising, Phases());
    }

    [Fact]
    public async Task A_disconnect_in_the_final_stamp_retains_the_query_error_and_releases_the_connection()
    {
        var reads = 0;
        var app = StandIn.Create<SolidWorks.Interop.sldworks.ISldWorks>(
            ("GetDocumentCount", _ => ++reads == 1 ? 0 : throw Marshal.GetExceptionForHR(unchecked((int)0x80010108))!),
            ("get_ActiveDoc", _ => null),
            ("GetDocuments", _ => throw new FormatException("primary query failure")));
        _finder.Next(FakeFinder.Instance() with { App = app });
        await _sta.RunAsync(_connection.TryAttach).WaitAsync(Generous, Ct);

        var result = await Run(QueryJob("Read.OpenDocuments().Count"), Ct);
        await _sta.RunAsync(() => { }).WaitAsync(Generous, Ct);

        Assert.Equal(ErrorCode.QueryFailed, result.Error?.Code);
        Assert.Contains("primary query failure", result.Error?.Message, StringComparison.Ordinal);
        Assert.Equal("readStampUnavailable", Assert.Single(result.Findings!).Kind);
        Assert.Equal(ConnectionState.NoSolidWorks, _connection.State);
    }

    [Fact]
    public async Task A_fault_inside_solidworks_during_a_query_is_sw_faulted_and_the_connection_stays()
    {
        // Issue #12: the call Kit made raised RPC_E_SERVERFAULT. Not query_failed, and not a lost SolidWorks.
        var app = StandIn.Create<SolidWorks.Interop.sldworks.ISldWorks>(
            ("GetDocumentCount", _ => 0),
            ("get_ActiveDoc", _ => null),
            ("GetDocuments", _ => throw Marshal.GetExceptionForHR(unchecked((int)0x80010105))!));
        _finder.Next(FakeFinder.Instance() with { App = app });
        await _sta.RunAsync(_connection.TryAttach).WaitAsync(Generous, Ct);

        var result = await Run(QueryJob("Read.OpenDocuments().Count"), Ct);
        await _sta.RunAsync(() => { }).WaitAsync(Generous, Ct);

        Assert.Equal(ErrorCode.SwFaulted, result.Error?.Code);
        Assert.Equal(ConnectionState.Attached, _connection.State);
    }

    [Fact]
    public async Task A_compile_error_is_compile_error_and_nothing_runs()
    {
        var result = await Run(QueryJob("return 1 +;"), Ct);
        Assert.Equal(ErrorCode.CompileError, result.Error?.Code);
        Assert.Equal([JobPhase.Compiling], Phases());
    }

    [Theory]
    [InlineData("relative")]
    [InlineData("doc: ")]
    [InlineData("C:/Temp/sample.txt")]
    public async Task Invalid_snippet_targets_are_refused_before_the_compile_server(string target)
    {
        var result = await Run(SnippetJob(target), Ct);
        Assert.Equal(ErrorCode.InvalidArgument, result.Error?.Code);
        Assert.Empty(Phases());
    }

    [Fact]
    public async Task A_valid_untitled_identifier_leaves_the_code_to_the_compiler()
    {
        var result = await Run(SnippetJob("doc:Part1"), Ct);
        Assert.Equal(ErrorCode.CompileError, result.Error?.Code);
        Assert.Equal([JobPhase.Compiling], Phases());
    }

    private static RunMessage SnippetJob(string target) => new(JobId.New(), JobKind.Snippet,
        JsonSerializer.SerializeToElement(new { code = "ctx.SetResult(,);", purpose = "Inspect a part",
            effects = "read-only", targets = new[] { target } }), CallerInfo.Windows, new JobDeadlines(60_000, 600_000));

    [Fact]
    public async Task A_member_outside_the_allowlist_is_rejected_symbol_naming_it()
    {
        var result = await Run(QueryJob("\"x\".GetType().Name"), Ct);
        Assert.Equal(ErrorCode.RejectedSymbol, result.Error?.Code);
        Assert.Contains("GetType", result.Error!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_query_that_throws_is_query_failed_with_its_own_line()
    {
        var result = await Run(QueryJob("var zero = 0;\nreturn 1 / zero;"), Ct);
        Assert.Equal(ErrorCode.QueryFailed, result.Error?.Code);
        Assert.Equal("System.DivideByZeroException: Attempted to divide by zero. (at query line 2)", result.Error!.Message);
    }

    [Fact]
    public async Task A_value_that_cannot_be_returned_is_query_failed_saying_where()
    {
        var result = await Run(QueryJob("var list = new List<object>();\nlist.Add(list);\nreturn list;"), Ct);
        Assert.Equal(ErrorCode.QueryFailed, result.Error?.Code);
        Assert.Contains("value[0] contains itself", result.Error!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_cancelled_job_ends_cancelled_before_compiling()
    {
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();
        var result = await Run(QueryJob("return 3;"), cancel.Token);
        Assert.Equal(ErrorCode.Cancelled, result.Error?.Code);
    }

    [Fact]
    public async Task Cancelling_a_running_query_ends_it_cancelled_even_if_it_catches_the_cancellation()
    {
        // Each Kit call checks the token; this query catches what Kit throws and stops only when cancelled.
        const string code = """
            var n = 0;
            while (true)
            {
                try { Read.FeatureTree(@"C:\Work\a.sldprt"); }
                catch (Exception e) { if (e.Message.Contains("cancel")) break; }
                n++;
            }
            return n;
            """;
        using var cancel = new CancellationTokenSource();
        var running = Run(QueryJob(code), cancel.Token);
        await WaitForPhase(JobPhase.Running);
        await Task.Delay(100, Ct);
        await cancel.CancelAsync();

        var result = await running;

        Assert.Equal(ErrorCode.Cancelled, result.Error?.Code);
    }

    [Fact]
    public async Task A_long_list_is_cut_to_the_cap_and_written_in_full()
    {
        var run = QueryJob("Enumerable.Range(0, 10_000).Select(i => \"item \" + i)");
        var result = await Run(run, Ct);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.True(result.Truncated);
        Assert.Equal(_dataRoot.ResultPath(run.JobId), result.FullResultPath);
        var shown = result.Value!.Value;
        Assert.True(shown.GetRawText().Length <= ResultShaper.DefaultCapCharacters - ResultShaper.QueryEnvelopeCharacters);
        Assert.Equal("item 0", shown[0].GetString());
        var full = JsonNode.Parse(await File.ReadAllTextAsync(result.FullResultPath!, Ct))!.AsArray();
        Assert.Equal(10_000, full.Count);
        Assert.Equal("item 9999", full[^1]!.GetValue<string>());
    }

    [Fact]
    public async Task Non_ascii_text_is_measured_and_saved_as_written()
    {
        var run = QueryJob("Enumerable.Range(0, 5_000).Select(i => new { Name = \"部品\" + i })");
        var result = await Run(run, Ct);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.True(result.Truncated);
        Assert.True(result.Value!.Value.GetArrayLength() > 600, $"only {result.Value.Value.GetArrayLength()} items kept: measured escaped?");
        var full = await File.ReadAllTextAsync(result.FullResultPath!, Ct);
        Assert.Contains("\"部品4999\"", full, StringComparison.Ordinal); // readable, not \\u escapes
    }

    [Fact]
    public async Task A_large_value_that_is_not_a_list_is_sent_whole_for_the_bridge_to_cut()
    {
        var result = await Run(QueryJob("new { Text = new string('x', 30_000) }"), Ct);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.False(result.Truncated); // the bridge's cut writes the whole result and keeps the summary
        Assert.Equal(30_000, result.Value!.Value.GetProperty("Text").GetString()!.Length);
    }

    [Fact]
    public async Task The_timing_counts_the_compile()
    {
        var result = await Run(QueryJob("Enumerable.Range(0, 5).Sum() + " + Guid.NewGuid().GetHashCode()), Ct);
        Assert.True(result.Ok, result.Error?.Message);
        Assert.True(result.Timing.CompileMs > 0, $"compile {result.Timing.CompileMs} ms");
        Assert.True(result.Timing.TotalMs >= result.Timing.CompileMs + result.Timing.RunMs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Negotiated_write_stages_report_compilation_and_reuse_the_same_script(bool actFirst)
    {
        var request = new AgentWriteRequest(new InstanceRef(42, DateTimeOffset.UnixEpoch), "ctx.SetResult(1);",
            "edits-open-document", [], null, new JsonObject(), "part", null, "agent-managed", "Test timing", "test-worker");
        var plan = new AgentWritePlan(request, AgentWritePlan.CreatePart, "34.0.0", false,
            "retain-artifacts", null, null, null, new JsonObject());
        var act = new AgentWriteActRequest("c_" + JobId.New().ToString()[2..], "test-session",
            Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan);
        RunMessage Stage(bool acting) => new(JobId.New(), JobKind.Tool, acting ? act.ToPayload() : request.ToPayload(),
            CallerInfo.Windows, new JobDeadlines(30_000, 600_000),
            Tool: acting ? AgentWriteActRequest.Tool : AgentWriteRequest.Tool);
        var cold = Stage(actFirst);
        var warm = Stage(!actFirst);

        // Both compile and enter the STA path, which then discovers the fixture has no SolidWorks.
        var first = await Run(cold, Ct);
        var second = await Run(warm, Ct);
        Assert.Equal(ErrorCode.SwLost, first.Error?.Code);
        Assert.Equal(ErrorCode.SwLost, second.Error?.Code);
        Assert.True(first.Timing.CompileMs > 0);
        Assert.True(first.Timing.TotalMs >= first.Timing.CompileMs);
        Assert.True(second.Timing.TotalMs >= second.Timing.CompileMs);
        Assert.Contains($"snippet.compiled {cold.JobId} {cold.Tool} compiled in {first.Timing.CompileMs} ms", _log.Lines);
        Assert.Contains($"snippet.compiled {warm.JobId} {warm.Tool} cached in {second.Timing.CompileMs} ms", _log.Lines);
    }

    [Fact]
    public async Task Unknown_arguments_are_invalid_argument()
    {
        var run = new RunMessage(JobId.New(), JobKind.Query, JsonSerializer.SerializeToElement(new { code = "1", extra = true }), CallerInfo.Windows, new JobDeadlines(30_000, 600_000));
        var result = await Run(run, Ct);
        Assert.Equal(ErrorCode.InvalidArgument, result.Error?.Code);
    }

    public void Dispose()
    {
        _cache.Dispose();
        _connection.Dispose();
        _sta.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private List<JobPhase> Phases()
    {
        lock (_sent)
            return [.. _sent.OfType<PhaseMessage>().Select(p => p.Phase)];
    }

    private async Task WaitForPhase(JobPhase phase)
    {
        var deadline = DateTime.UtcNow + Generous;
        while (!Phases().Contains(phase))
        {
            Assert.True(DateTime.UtcNow < deadline, $"no {phase} phase");
            await Task.Delay(10, Ct);
        }
    }

    // SPEC/12 "CommandInProgress in reads": Kit's walk holds the flag; a read section reached from the script does not.
    [Fact]
    public async Task A_query_script_runs_without_the_flag_and_a_walk_it_asks_for_with_it()
    {
        var flag = false;
        List<bool> script = [], walk = [];
        var feature = StandIn.Create<Feature>(
            ("get_Name", _ => { walk.Add(flag); return "Plane1"; }),
            ("GetTypeName2", _ => "RefPlane"), ("IsSuppressed2", _ => NotSuppressed),
            ("GetErrorCode2", args => { args[0] = false; return 0; }), ("GetNextFeature", _ => null));
        var path = Path.Combine(Directory.CreateDirectory(_root).FullName, "a.SLDPRT");
        File.WriteAllText(path, "");
        var document = StandIn.Create<ModelDoc2>(("GetPathName", _ => path), ("get_Visible", _ => true), ("GetTitle", _ => "a.SLDPRT"),
            ("FirstFeature", _ => feature));
        var app = StandIn.Create<ISldWorks>(
            ("GetDocuments", _ =>
            {
                using (JobCommandScope.Reads())
                    script.Add(flag);
                return new object[] { document };
            }),
            ("GetDocumentCount", _ => 1), ("get_ActiveDoc", _ => null),
            ("get_CommandInProgress", _ => flag), ("set_CommandInProgress", args => flag = (bool)args[0]!),
            ("GetRunningCommandInfo", args =>
            {
                (args[0], args[1], args[2]) = (NoCommand, "", false);
                return (object?)true;
            }));
        using var frame = new Journal.WriteCommandFlagTests.Frame();
        _finder.Next(FakeFinder.Instance() with { Pid = System.Environment.ProcessId, App = app });
        await _sta.RunAsync(_connection.TryAttach).WaitAsync(Generous, Ct);

        var result = await Run(QueryJob($"Read.FeatureTree(@\"{path}\").Count"), Ct);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal([true], walk);
        Assert.NotEmpty(script);
        Assert.All(script, Assert.False);
        Assert.False(flag);
    }

    private static readonly bool[] NotSuppressed = [false];
    private static readonly int NoCommand = Convert.ToInt32(Enum.Parse(System.Reflection.Assembly.Load("SolidWorks.Interop.swcommands")
        .GetType("SolidWorks.Interop.swcommands.swCommands_e")!, "swCommands_NoCommand"), System.Globalization.CultureInfo.InvariantCulture);

    private Task<ResultMessage> Run(RunMessage run, CancellationToken cancel)
    {
        var states = new InstanceStateProvider(_dataRoot, _log, TimeProvider.System);
        var runner = new JobRunner(new JobRunnerServices(_sta, _connection, states.For, new Dictionary<string, IToolHandler>(), _log, TimeProvider.System, _dataRoot, m =>
        {
            lock (_sent)
                _sent.Add(m);
        })
        {
            Queries = _cache,
            AgentWriteGeneration = "test-worker",
            AcknowledgeWriteBoundary = (_, _, _, _) => Task.CompletedTask,
        });
        return runner.RunAsync(run, cancel).WaitAsync(Generous, Ct);
    }

    private static RunMessage QueryJob(string code, CallerInfo? caller = null) =>
        new(JobId.New(), JobKind.Query, JsonSerializer.SerializeToElement(new { code }), caller ?? CallerInfo.Windows, new JobDeadlines(30_000, 600_000));
}

internal interface MeasuredPart : ModelDoc2, PartDoc, DPartDocEvents_Event;
