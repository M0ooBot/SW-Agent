using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using ISldWorks = SolidWorks.Interop.sldworks.ISldWorks;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;
using SwAgent.Host.Connection;
using SwAgent.Host.Jobs;
using SwAgent.Host.Journal;
using SwAgent.Host.Sta;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>
/// Running a job: the Kit runtime is installed for the job on the STA thread with the job's caller
/// and cancellation, and removed after (SPEC/01 §3, §8.1); failures are classified; long values are
/// cut and written in full to the results folder.
/// </summary>
public sealed class JobRunnerTests : IDisposable
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);
    private static readonly CallerInfo Ubuntu = CallerInfo.Wsl("Ubuntu");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "SwAgent.Host.Tests", Guid.NewGuid().ToString("N"));
    private readonly StaRunner _sta = new("test STA", new ComMessageFilter());
    private readonly FakeFinder _finder = new();
    private readonly TestLog _log = new();
    private readonly List<IpcMessage> _sent = [];
    private readonly SolidWorksConnection _connection;
    private readonly DataRoot _dataRoot;

    public JobRunnerTests()
    {
        _connection = new SolidWorksConnection(_sta, _finder, null, _log, (_, _) => null);
        _dataRoot = new DataRoot(_root);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_job_runs_with_its_own_caller_on_the_sta_and_kit_is_gone_afterwards()
    {
        var result = await Run(Tool("probe", new { path = "/home/me/a.sldprt" }, Ubuntu), Ct);

        Assert.True(result.Ok);
        var value = result.Value!.Value;
        Assert.Equal(@"\\wsl.localhost\Ubuntu\home\me\a.sldprt", value.GetProperty("summary").GetString());
        Assert.Equal("STA", value.GetProperty("apartment").GetString());
        Assert.Contains("only inside a SW-Agent job", value.GetProperty("offThread").GetString(), StringComparison.Ordinal);

        // After the job the STA thread has no runtime: strings are read as a Windows caller's again.
        await _sta.RunAsync(() =>
        {
            Assert.ThrowsAny<ArgumentException>(() => SwPath.FromString("/home/me/a.sldprt"));
            Assert.Throws<InvalidOperationException>(() => Kit.Read.OpenDocuments());
        }).WaitAsync(Generous, Ct);
    }

    [Fact]
    public async Task Each_job_has_its_own_caller()
    {
        Assert.True((await Run(Tool("probe", new { path = "/home/me/a.sldprt" }, Ubuntu), Ct)).Ok);
        var windows = await Run(Tool("probe", new { path = "/home/me/a.sldprt" }, CallerInfo.Windows), Ct);
        Assert.False(windows.Ok);
        Assert.Equal(ErrorCode.InvalidArgument, windows.Error!.Code);
    }

    [Fact]
    public async Task Kit_read_inside_a_job_reaches_the_jobs_solidworks()
    {
        _finder.Next(FakeFinder.Instance());
        await _sta.RunAsync(_connection.TryAttach).WaitAsync(Generous, Ct);

        // The fake instance is no ISldWorks: Kit got as far as asking the job's runtime for it.
        var result = await Run(Tool("open_documents", new { }), Ct);
        Assert.Equal(ErrorCode.SwNotRunning, result.Error?.Code);
    }

    [Fact]
    public async Task A_missing_file_kit_looked_for_is_invalid_argument()
    {
        _finder.Next(FakeFinder.Instance());
        await _sta.RunAsync(_connection.TryAttach).WaitAsync(Generous, Ct);

        var result = await Run(Tool("references", new { path = Path.Combine(_root, "no-such.SLDPRT") }), Ct);

        Assert.Equal(ErrorCode.InvalidArgument, result.Error?.Code);
        Assert.Contains("does not exist", result.Error!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_tool_that_needs_solidworks_fails_at_once_without_it()
    {
        var result = await Run(Tool("open_documents", new { }), Ct);
        Assert.Equal(ErrorCode.SwNotRunning, result.Error?.Code);
        Assert.Equal([JobPhase.Running], _sent.OfType<PhaseMessage>().Select(p => p.Phase));
    }

    [Fact]
    public async Task Cancelling_ends_a_running_job_as_cancelled()
    {
        using var cancel = new CancellationTokenSource();
        var running = Run(Tool("wait_for_cancel", new { }), cancel.Token);
        await Task.Delay(50, Ct);
        await cancel.CancelAsync();
        var result = await running;
        Assert.Equal(ErrorCode.Cancelled, result.Error?.Code);
    }

    [Fact]
    public async Task Unknown_tools_are_refused_and_queries_need_a_compiler()
    {
        Assert.Equal(ErrorCode.InvalidArgument, (await Run(Tool("no_such_tool", new { }), Ct)).Error?.Code);
        var query = new RunMessage(JobId.New(), JobKind.Query, Json(new { code = "1" }), CallerInfo.Windows, new JobDeadlines(30_000, 600_000));
        var refused = await Run(query, Ct); // this runner has no query cache (QueryJobTests has one)
        Assert.Equal(ErrorCode.QueryFailed, refused.Error?.Code);
        Assert.Contains("no query compiler", refused.Error!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_long_value_is_cut_and_written_in_full()
    {
        var run = Tool("big", new { });
        var result = await Run(run, Ct);

        Assert.True(result.Ok);
        Assert.True(result.Truncated);
        Assert.Equal(_dataRoot.ResultPath(run.JobId), result.FullResultPath);
        Assert.True(result.Value!.Value.GetRawText().Length <= ResultShaper.DefaultCapCharacters);
        var full = JsonNode.Parse(await File.ReadAllTextAsync(result.FullResultPath!, Ct))!;
        Assert.Equal(5_000, full["rows"]!.AsArray().Count);
        Assert.Equal(
            [JobPhase.Running, JobPhase.Serialising],
            _sent.OfType<PhaseMessage>().Select(p => p.Phase));
    }

    [Fact]
    public async Task A_disconnect_is_sw_lost_and_the_connection_lets_go()
    {
        var instance = FakeFinder.Instance();
        _finder.Next(instance);
        await _sta.RunAsync(_connection.TryAttach).WaitAsync(Generous, Ct);

        var result = await Run(Tool("disconnect", new { }), Ct);
        await _sta.RunAsync(() => { }).WaitAsync(Generous, Ct);

        Assert.Equal(ErrorCode.SwLost, result.Error?.Code);
        Assert.Equal(ConnectionState.NoSolidWorks, _connection.State);
    }

    [Fact]
    public async Task A_closed_documents_disconnect_fails_the_job_and_keeps_the_connection()
    {
        var app = StandIn.Create<ISldWorks>(("GetProcessID", _ => FakeFinder.Instance().Pid));
        _finder.Next(FakeFinder.Instance() with { App = app });
        await _sta.RunAsync(_connection.TryAttach).WaitAsync(Generous, Ct);

        var result = await Run(Tool("disconnect", new { }), Ct);
        await _sta.RunAsync(() => { }).WaitAsync(Generous, Ct);

        Assert.Equal(ErrorCode.QueryFailed, result.Error?.Code);
        Assert.StartsWith("A document was closed while SW-Agent was working on it.", result.Error?.Message, StringComparison.Ordinal);
        Assert.Contains("0x80010108", result.Error?.Message, StringComparison.Ordinal);
        Assert.Equal("documentClosed", Assert.Single(result.Findings!).Kind);
        Assert.Equal(ConnectionState.Attached, _connection.State);
    }

    // A SolidWorks that is shutting down closes its documents first and still answers: its exit comes after.
    [Fact]
    public async Task A_solidworks_that_exits_after_answering_is_sw_lost()
    {
        var instance = FakeFinder.Instance();
        var app = StandIn.Create<ISldWorks>(("GetProcessID", arguments =>
        {
            _ = Task.Delay(TimeSpan.FromMilliseconds(200), Ct)
                .ContinueWith(_ => _connection.ReportLost(_connection.Instance!, "test exit"), Ct);
            return instance.Pid;
        }));
        _finder.Next(instance with { App = app });
        await _sta.RunAsync(_connection.TryAttach).WaitAsync(Generous, Ct);

        var result = await Run(Tool("disconnect", new { }), Ct);

        Assert.Equal(ErrorCode.SwLost, result.Error?.Code);
        Assert.DoesNotContain("A document was closed", result.Error?.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Findings ?? [], finding => finding.Kind == "documentClosed");
    }

    // Once found lost, the job does not ask again: each ask of a failing SolidWorks costs time.
    [Fact]
    public async Task A_lost_answer_stands_for_the_rest_of_the_job()
    {
        var asked = 0;
        var instance = FakeFinder.Instance();
        var app = StandIn.Create<ISldWorks>(("GetProcessID", _ =>
            ++asked == 1 ? throw Marshal.GetExceptionForHR(unchecked((int)0x800706BA))! : instance.Pid));
        _finder.Next(instance with { App = app });
        await _sta.RunAsync(_connection.TryAttach).WaitAsync(Generous, Ct);
        var runner = new JobRunner(new JobRunnerServices(_sta, _connection, new InstanceStateProvider(_dataRoot, _log, TimeProvider.System).For,
            new Dictionary<string, IToolHandler>(), _log, TimeProvider.System, _dataRoot, _ => { }));

        bool Ask() => runner.Lost(_connection.Instance, Marshal.GetExceptionForHR(unchecked((int)0x80010108))!);
        var answers = await _sta.RunAsync(() => (First: Ask(), Second: Ask())).WaitAsync(Generous, Ct);

        Assert.Equal((true, true), answers);
        Assert.Equal(1, asked);
    }

    [Theory]
    [InlineData(false, false, null, "A document was closed while SW-Agent was working on it. 'mated.SLDASM' is no longer open: anything not saved when it closed is gone. Its file may have been saved with this edit in it, so check it.")]
    [InlineData(false, false, true, "A document was closed while SW-Agent was working on it. 'mated.SLDASM' is no longer open: anything not saved when it closed is gone. Its file was written since the change started, so it may have been saved with this edit in it: check it.")]
    [InlineData(false, false, false, "A document was closed while SW-Agent was working on it. 'mated.SLDASM' is no longer open: anything not saved when it closed is gone. Its file has the size and write time it had when the change started, so nothing was saved to it.")]
    [InlineData(true, true, false, "Most likely a document was closed while SW-Agent was working on it. 'mated.SLDASM' stays open, changed and unsaved.")]
    [InlineData(true, false, false, "Most likely a document was closed while SW-Agent was working on it. 'mated.SLDASM' stays open.")]
    public void What_became_of_a_target_is_said(bool open, bool dirty, bool? written, string said) =>
        Assert.Equal(said, JobRunner.SayClosed([new(@"C:\Work\mated.SLDASM", open, dirty, written)]));

    [Fact]
    public async Task A_fault_inside_solidworks_is_sw_faulted_and_the_connection_stays()
    {
        // Issue #12: RPC_E_SERVERFAULT means SolidWorks failed inside the call and still runs; it must not look lost.
        var instance = FakeFinder.Instance();
        _finder.Next(instance);
        await _sta.RunAsync(_connection.TryAttach).WaitAsync(Generous, Ct);

        var result = await Run(Tool("serverfault", new { }), Ct);
        await _sta.RunAsync(() => { }).WaitAsync(Generous, Ct);

        Assert.Equal(ErrorCode.SwFaulted, result.Error?.Code);
        Assert.Contains("restart SolidWorks", result.Error?.Message, StringComparison.Ordinal);
        Assert.Equal(ConnectionState.Attached, _connection.State);
    }

    [Fact]
    public async Task A_fault_caught_inside_a_job_that_succeeds_reaches_the_bridge_as_a_warning_finding()
    {
        _finder.Next(FakeFinder.Instance());
        await _sta.RunAsync(_connection.TryAttach).WaitAsync(Generous, Ct);

        var result = await Run(Tool("swallowedfault", new { }), Ct);
        var clean = await Run(Tool("probe", new { path = @"C:\Work\a.SLDPRT" }), Ct); // the next job starts clean

        Assert.True(result.Ok);
        var finding = Assert.Single(result.Findings!, f => f.Kind == JobFinding.ServerFaultCaught); // a warning, not a restart
        Assert.Contains("0x80010105", finding.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Findings!, f => f.Kind == JobFinding.ServerFault);
        Assert.DoesNotContain(clean.Findings ?? [], f => f.Kind is JobFinding.ServerFault or JobFinding.ServerFaultCaught);
        Assert.Equal(ConnectionState.Attached, _connection.State);
    }

    [Theory]
    [InlineData(ErrorCode.PreflightFailed, true, true, JobFinding.ServerFault)] // the job failed of it under its own code
    [InlineData(ErrorCode.VerifyFailed, true, true, JobFinding.ServerFault)]
    [InlineData(ErrorCode.VerifyIncomplete, false, true, JobFinding.ServerFaultCaught)] // caught where the failure was not classified
    [InlineData(null, false, true, JobFinding.ServerFaultCaught)] // a job that succeeded
    [InlineData(null, true, true, JobFinding.ServerFaultCaught)]
    [InlineData(ErrorCode.SwFaulted, true, true, null)] // the code already says so
    [InlineData(ErrorCode.SwLost, true, true, null)] // gone, not faulted
    [InlineData(ErrorCode.PreflightFailed, false, false, null)]
    public void A_fault_the_result_does_not_carry_becomes_one_finding(ErrorCode? code, bool failedOfFault, bool sawFault, string? kind)
    {
        var findings = new List<JobFinding>();
        var result = code is { } failed
            ? ResultMessage.Failure(JobId.New(), new JobError(failed, "x"), JobTiming.Zero)
            : ResultMessage.Success(JobId.New(), JsonSerializer.SerializeToElement(1), JobTiming.Zero);
        Assert.Same(result, JobRunner.WithServerFault(result, findings, failedOfFault, sawFault));
        JobRunner.WithServerFault(result, findings, failedOfFault, sawFault);
        Assert.Equal(kind is null ? Array.Empty<string>() : [kind], findings.Select(f => f.Kind)); // once
    }

    [Fact]
    public async Task A_disconnect_in_the_final_stamp_retains_the_read_error_and_releases_the_connection()
    {
        var reads = 0;
        var app = StandIn.Create<ISldWorks>(
            ("GetDocumentCount", _ => ++reads == 1 ? 0 : throw Marshal.GetExceptionForHR(unchecked((int)0x80010108))!),
            ("get_ActiveDoc", _ => null),
            ("GetDocuments", _ => throw new FormatException("primary read failure")));
        _finder.Next(FakeFinder.Instance() with { App = app });
        await _sta.RunAsync(_connection.TryAttach).WaitAsync(Generous, Ct);

        var result = await Run(Tool("open_documents", new { }), Ct);
        await _sta.RunAsync(() => { }).WaitAsync(Generous, Ct);

        Assert.Equal(ErrorCode.QueryFailed, result.Error?.Code);
        Assert.Contains("primary read failure", result.Error?.Message, StringComparison.Ordinal);
        Assert.Equal("readStampUnavailable", Assert.Single(result.Findings!).Kind);
        Assert.Equal(ConnectionState.NoSolidWorks, _connection.State);
    }

    public void Dispose()
    {
        _connection.Dispose();
        _sta.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task A_job_whose_sta_turn_comes_while_a_replay_owns_solidworks_is_refused_busy_without_running()
    {
        var ran = false;
        var tools = new IToolHandler[] { new FakeTool("touch", false, (_, _) => { ran = true; return new JsonObject { ["summary"] = "ran" }; }) }.ToDictionary(t => t.Name);
        var asked = new List<int>();
        var states = new InstanceStateProvider(_dataRoot, _log, TimeProvider.System);
        var runner = new JobRunner(new JobRunnerServices(_sta, _connection, states.For, tools, _log, TimeProvider.System, _dataRoot, _ => { })
        {
            ReplayRunning = () =>
            {
                asked.Add(Environment.CurrentManagedThreadId);
                return true;
            },
        });
        var staThread = await _sta.RunAsync(() => Environment.CurrentManagedThreadId).WaitAsync(Generous, Ct);

        var result = await runner.RunAsync(Tool("touch", new { }), Ct).WaitAsync(Generous, Ct);

        Assert.Equal(ErrorCode.SwBusy, result.Error?.Code);
        Assert.False(ran);
        Assert.Equal([staThread], asked); // asked on the STA, right before the work
    }

    [Fact]
    public async Task A_test_job_runs_on_the_sta_against_the_attached_instance_with_its_journal()
    {
        _finder.Next(FakeFinder.Instance());
        await _sta.RunAsync(_connection.TryAttach).WaitAsync(Generous, Ct);
        var events = new List<string>();
        var settings = new FakeSettings(events);
        var states = new InstanceStateProvider(_dataRoot, _log, TimeProvider.System, (_, _) => true);
        var runner = new JobRunner(new JobRunnerServices(_sta, _connection, states.For, new Dictionary<string, IToolHandler>(), _log, TimeProvider.System, _dataRoot, _ => { })
        {
            TestJobsAllowed = true,
            SettingsFor = _ => settings,
        });

        var result = await runner.RunAsync(TestJob("setCommandInProgress", new { holdMs = 0 }), Ct).WaitAsync(Generous, Ct);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(["commandInProgress True", "commandInProgress False"], events);
        Assert.Empty(new SwAgent.Core.Journal.JournalStore(_dataRoot.JournalPath(SlotId.User)).Load()?.EntriesFor(FakeFinder.Instance().Pid, FakeFinder.Instance().Started) ?? []);

        var bad = await runner.RunAsync(TestJob("nope", new { }), Ct).WaitAsync(Generous, Ct);
        Assert.Equal(ErrorCode.InvalidArgument, bad.Error?.Code);
    }

    [Fact]
    public async Task A_test_job_without_solidworks_is_sw_not_running_and_one_a_release_worker_gets_is_invalid()
    {
        var states = new InstanceStateProvider(_dataRoot, _log, TimeProvider.System);
        var allowed = new JobRunner(new JobRunnerServices(_sta, _connection, states.For, new Dictionary<string, IToolHandler>(), _log, TimeProvider.System, _dataRoot, _ => { }) { TestJobsAllowed = true });
        Assert.Equal(ErrorCode.SwNotRunning, (await allowed.RunAsync(TestJob("messageBox", new { text = "x" }), Ct).WaitAsync(Generous, Ct)).Error?.Code);

        var release = new JobRunner(new JobRunnerServices(_sta, _connection, states.For, new Dictionary<string, IToolHandler>(), _log, TimeProvider.System, _dataRoot, _ => { }));
        var refused = await release.RunAsync(TestJob("messageBox", new { text = "x" }), Ct).WaitAsync(Generous, Ct);
        Assert.Equal(ErrorCode.InvalidArgument, refused.Error?.Code);
        Assert.Contains("Debug builds only", refused.Error?.Message, StringComparison.Ordinal);
    }

    private static RunMessage TestJob(string what, object args) =>
        new(JobId.New(), JobKind.Test, Json(new { what, args }), CallerInfo.Windows, new JobDeadlines(30_000, 600_000));

    private Task<ResultMessage> Run(RunMessage run, CancellationToken cancel)
    {
        var tools = new IToolHandler[]
        {
            new ProbeTool(),
            new FakeTool("open_documents", true, (_, _) => new JsonObject { ["summary"] = Kit.Read.OpenDocuments().Count }),
            new FakeTool("wait_for_cancel", false, (_, c) =>
            {
                c.Cancel.WaitHandle.WaitOne(Generous);
                c.Cancel.ThrowIfCancellationRequested();
                return new JsonObject { ["summary"] = "not cancelled" };
            }),
            new FakeTool("big", false, (_, _) => ReadTools.Table("big", ["name"], Enumerable.Range(0, 5_000).Select(i => new JsonArray("Feature" + i)), 5_000)),
            new FakeTool("references", true, (payload, _) => new JsonObject { ["summary"] = Kit.Read.References(SwPath.FromString(payload.GetProperty("path").GetString()!)).Count }),
            new FakeTool("disconnect", true, (_, _) => throw Marshal.GetExceptionForHR(unchecked((int)0x80010108))!), // RPC_E_DISCONNECTED
            new FakeTool("serverfault", true, (_, _) => throw Marshal.GetExceptionForHR(unchecked((int)0x80010105))!), // RPC_E_SERVERFAULT
            new FakeTool("swallowedfault", true, (_, _) =>
            {
                try
                {
                    throw Marshal.GetExceptionForHR(unchecked((int)0x80010105))!;
                }
                catch (COMException error) when (!ComErrors.IsDisconnect(error)) // as the worker's best-effort cleanups catch
                {
                    return new JsonObject { ["summary"] = "carried on" };
                }
            }),
        }.ToDictionary(t => t.Name);
        var states = new InstanceStateProvider(_dataRoot, _log, TimeProvider.System);
        var runner = new JobRunner(new JobRunnerServices(_sta, _connection, states.For, tools, _log, TimeProvider.System, _dataRoot, m =>
        {
            lock (_sent)
                _sent.Add(m);
        }));
        return runner.RunAsync(run, cancel).WaitAsync(Generous, Ct);
    }

    private static RunMessage Tool(string name, object payload, CallerInfo? caller = null) =>
        new(JobId.New(), JobKind.Tool, Json(payload), caller ?? CallerInfo.Windows, new JobDeadlines(30_000, 600_000), name);

    private static JsonElement Json(object payload) => JsonSerializer.SerializeToElement(payload);

    /// <summary>Reports what the job sees: its caller's reading of a path, its apartment, and Kit from another thread.</summary>
    private sealed class ProbeTool : IToolHandler
    {
        public string Name => "probe";

        public bool NeedsSolidWorks => false;

        public JsonObject Run(JsonElement payload, ToolContext context)
        {
            var path = payload.GetProperty("path").GetString()!;
            var offThread = Task.Run(() =>
            {
                try
                {
                    Kit.Read.OpenDocuments();
                    return "no exception";
                }
                catch (InvalidOperationException ex)
                {
                    return ex.Message;
                }
            }).GetAwaiter().GetResult();
            return new JsonObject
            {
                ["summary"] = SwPath.FromString(path).WindowsPath,
                ["apartment"] = Thread.CurrentThread.GetApartmentState().ToString(),
                ["offThread"] = offThread,
            };
        }
    }

    private sealed class FakeTool(string name, bool needsSolidWorks, Func<JsonElement, ToolContext, JsonObject> run) : IToolHandler
    {
        public string Name => name;

        public bool NeedsSolidWorks => needsSolidWorks;

        public JsonObject Run(JsonElement payload, ToolContext context) => run(payload, context);
    }
}
