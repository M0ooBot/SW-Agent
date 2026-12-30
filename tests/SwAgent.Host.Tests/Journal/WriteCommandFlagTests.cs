using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Journal;
using SwAgent.Core.Paths;
using SwAgent.Core.Timing;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using SwAgent.Host.Journal;
using SwAgent.Host.Query;
using SwAgent.Host.Sta;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Journal;

/// <summary>
/// SPEC/12 "CommandInProgress": what the flag reads at each point of a write, against a stand-in SolidWorks that records it at
/// every call the test cares about.
/// </summary>
[Collection(Jobs.CheckedActRecheckTests.TestFrame)]
public sealed class WriteCommandFlagTests : IDisposable
{
    private static readonly string[] Grants = ["SaveNative", "ExportPart", "SaveOwned", "FirstSavePart", "SaveLive"];
    private static readonly string[] ConfigurationNames = ["Default"];
    private const CommandInProgressMode Off = CommandInProgressMode.Off;
    private const CommandInProgressMode Reads = CommandInProgressMode.Reads;
    private const CommandInProgressMode Both = CommandInProgressMode.ReadsAndSnippet;
    private readonly string _root = Directory.CreateTempSubdirectory("swagent-command-").FullName;
    private readonly TestLog _log = new();
    private readonly FakeSolidWorks _sw = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public interface IPartModel : ModelDoc2, PartDoc;

    public interface IApp : ISldWorks, DSldWorksEvents_Event;

    [Theory]
    [InlineData((int)Off)]
    [InlineData((int)Reads)]
    [InlineData((int)Both)]
    public async Task A_write_preflight_job_holds_the_flag_over_its_reads_and_not_over_the_busy_check(int number)
    {
        var mode = (CommandInProgressMode)number;
        var data = TestInstance(mode switch { Reads => "READS", Both => "Reads+Snippet", _ => "off" });
        _sw.Part("Part1");
        using var sta = new StaRunner("flag STA", new ComMessageFilter());
        using var frame = new Frame();
        var finder = new FakeFinder();
        var instance = new AttachedInstance(System.Environment.ProcessId, DateTimeOffset.UnixEpoch.AddDays(1), "34.0.0", _sw.App);
        finder.Next(instance);
        var connection = new SolidWorksConnection(sta, finder, null, _log, (_, _) => null);
        await sta.RunAsync(connection.TryAttach).WaitAsync(Ct);
        var states = new InstanceStateProvider(data, _log, TimeProvider.System);
        var runner = new JobRunner(new JobRunnerServices(sta, connection, states.For, new Dictionary<string, IToolHandler>(), _log,
            TimeProvider.System, data, _ => { })
        {
            Queries = new QueryCache(Query.Queries.Compiler),
            AgentWriteGeneration = "test-worker",
            AcknowledgeWriteBoundary = (_, _, _, _) => Task.CompletedTask,
        });
        var request = new UnrestrictedSnippetRequest(new(instance.Pid, instance.Started), "test-worker", "ctx.SetResult(1);", "Fixture.",
            [], null, [], 10, "session-1");
        _sw.Events.Clear();

        var result = await runner.RunAsync(new RunMessage(JobId.New(), JobKind.Tool,
            JsonSerializer.SerializeToElement(request, JsonSerializerOptions.Web), CallerInfo.Windows,
            new JobDeadlines(30_000, 600_000), UnrestrictedSnippetRequest.Tool), Ct).WaitAsync(Ct);

        Assert.True(result.Ok, result.Error?.Message);
        _sw.Expect("busy", false);
        _sw.Expect("inventory", mode != Off);
        Assert.False(_sw.CommandInProgress);
        Assert.Empty(states.For(instance).Journal.Entries);
    }

    [Fact]
    public void The_write_jobs_are_the_preflights_acts_cleanup_and_checkpoint()
    {
        string[] writes = [UnrestrictedSnippetRequest.Tool, UnrestrictedSnippetActRequest.Tool, AgentWriteRequest.Tool,
            AgentWriteActRequest.Tool, AgentDocumentTools.CleanupPreflight, AgentDocumentTools.CleanupAct, AgentDocumentTools.Checkpoint];
        Assert.All(writes, tool => Assert.True(JobRunner.IsWriteTool(tool), tool));
        Assert.False(JobRunner.IsWriteTool("sw_query"));
        Assert.False(JobRunner.IsWriteTool(AgentDocumentTools.Describe));
    }

    [Theory]
    [InlineData((int)Off)]
    [InlineData((int)Reads)]
    [InlineData((int)Both)]
    public Task An_unrestricted_act_reads_with_the_flag_and_writes_without_it(int number) => OnSta(() =>
    {
        var mode = (CommandInProgressMode)number;
        var file = Path.Combine(_root, "part.SLDPRT");
        File.WriteAllText(file, "saved");
        var output = Directory.CreateDirectory(Path.Combine(_root, "out")).FullName;
        var part = _sw.Part("part", file, dirty: true);
        var data = new DataRoot(Directory.CreateDirectory(Path.Combine(_root, "data")).FullName);
        var instance = new AttachedInstance(42, DateTimeOffset.UnixEpoch, "34.0.0", _sw.App);
        var state = AgentDocuments.Observe(_sw.App, part);
        var request = new UnrestrictedSnippetRequest(new(42, DateTimeOffset.UnixEpoch), "test-worker", "-", "Fixture.", [file], output, [],
            10, "session-1");
        var plan = new UnrestrictedSnippetPlan(request, "34.0.0", [state], [], [state]);
        var act = new UnrestrictedSnippetActRequest("c_01M94WR4QPB5WRQMK53ZA9QY14", "session-1", Guid.NewGuid().ToString("N"),
            plan.ComputeHash(), plan);
        var journal = OpenJournal();
        using var job = JobCommandScope.Begin(new SldWorksSettings(_sw.App), journal, mode);
        var kit = new UnrestrictedKitRuntime(null!, _sw.App, plan, journal, () => true, _ => { }, Ct);
        _sw.Events.Clear();

        var receipt = new UnrestrictedSnippetAct(act, instance, data, new HeldInput(), _ => { }, (_, _) =>
        {
            _sw.Record("snippet");
            part.ForceRebuild3(true);
            kit.Save(part);
            kit.Export(SwPath.From(file, CallerContext.Windows),
                SwPath.From(Path.Combine(output, "part.step"), CallerContext.Windows));
            _sw.Record("snippetAfterKit");
            _sw.VisibleDefault = false;
            _sw.WorkingDirectory = @"C:\Elsewhere";
            _sw.Record("snippetEnd");
            return null;
        }, _ => false, _ => { }, Ct).Run();

        Assert.Null(receipt["scriptError"]);
        _sw.Expect("inventory", mode != Off);
        _sw.Expect("SaveAs3 copy", false);
        _sw.Expect("snippet", mode == Both);
        _sw.Expect("Save3", false);
        _sw.Expect("SaveAs3 step", false);
        _sw.Expect("snippetAfterKit", mode == Both);
        _sw.Expect("snippetEnd", mode == Both);
        _sw.Expect("inventory", mode != Off, after: "snippetEnd");
        _sw.Expect("health", mode != Off); // before and after the snippet
        _sw.Expect("DocumentVisible", false);
        _sw.Expect("SetCurrentWorkingDirectory", false);
        Assert.False(_sw.CommandInProgress);
        Assert.Empty(journal.Entries);
    });

    [Theory]
    [InlineData((int)Off)]
    [InlineData((int)Reads)]
    [InlineData((int)Both)]
    public Task A_checkpoint_reads_with_the_flag_and_saves_reopens_and_closes_without_it(int number) => OnSta(() =>
    {
        var mode = (CommandInProgressMode)number;
        var part = _sw.Part("Bevel", dirty: true);
        var copy = _sw.Part("copy", listed: false);
        var host = new CopyHost(_sw, copy);
        var hidden = new HiddenDoc<ModelDoc2>(host, new RecordingJournal([]), new LeftoverDocuments(), new UnrestoredVisibility(),
            _log, TimeProvider.System);
        var state = AgentDocuments.Observe(_sw.App, part);
        var journal = OpenJournal();
        using var job = JobCommandScope.Begin(new SldWorksSettings(_sw.App), journal, mode);
        _sw.Events.Clear();

        var checkpoint = AgentDocuments.CaptureCheckpoint(_sw.App, state, _root, hidden, Ct);

        _sw.Expect("content Bevel", mode != Off);
        _sw.Expect("SaveAs3 copy", false);
        _sw.Expect("DocumentVisible", false);
        _sw.Expect("OpenDoc", false);
        _sw.Expect("content copy", mode != Off, after: "OpenDoc");
        _sw.Expect("QuitDoc", false);
        _sw.Expect("content Bevel", mode != Off, after: "QuitDoc");

        _sw.Events.Clear();
        AgentDocuments.ValidateCheckpoint(_sw.App, checkpoint, Ct);
        _sw.Expect("content Bevel", mode != Off);
        Assert.False(_sw.CommandInProgress);
        Assert.Empty(journal.Entries);
    });

    [Theory]
    [InlineData((int)Off)]
    [InlineData((int)Reads)]
    [InlineData((int)Both)]
    public Task A_new_part_act_reads_with_the_flag_and_creates_without_it(int number) => OnSta(() =>
    {
        using var frame = new Frame();
        var mode = (CommandInProgressMode)number;
        var template = Path.Combine(_root, "Part.prtdot");
        File.WriteAllText(template, "template");
        _sw.Template = template;
        var data = new DataRoot(Directory.CreateDirectory(Path.Combine(_root, "data")).FullName);
        var instance = new AttachedInstance(System.Environment.ProcessId, DateTimeOffset.UnixEpoch, "34.0.0", _sw.App);
        var request = new AgentWriteRequest(new(instance.Pid, instance.Started), "test-worker", "edits-open-document", [], null, [], "part",
            null, "agent-managed", "Fixture part", "fixture-worker", OwnerSessionId: "session-1");
        var journal = OpenJournal();
        using var job = JobCommandScope.Begin(new SldWorksSettings(_sw.App), journal, mode);
        var plan = AgentWritePreflight.Inspect(request, instance, data, Ct);
        _sw.Events.Clear();
        AgentWriteAct act = new(new("c_01M94WR4QPB5WRQMK53ZA9QY14", "session-1", Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan),
            instance, data, CallerContext.Windows, null!, journal, new HeldInput(),
            boundary => _sw.Record(boundary.ToString()), (_, _, _) =>
            {
                _sw.Record("snippet");
                return null;
            }, _ => { }, Ct);

        act.Run();

        _sw.Expect("busy", false);
        _sw.Expect("NewDocument", false);
        _sw.Expect("snippet", mode == Both);
        // Off, only the open-session capture of #60 holds it; the new part's ownership proof does not.
        if (mode == Off)
            Assert.Contains(("content Part2", false), _sw.Events);
        else
            _sw.Expect("content Part2", true, after: "snippet");
        Assert.False(_sw.CommandInProgress);
        Assert.Empty(journal.Entries);
    });

    [Theory]
    [InlineData((int)Off)]
    [InlineData((int)Reads)]
    [InlineData((int)Both)]
    public void The_agent_snippets_write_grants_run_without_the_flag(int number) 
    {
        var mode = (CommandInProgressMode)number;
        var runtime = new AgentWriteAct.Runtime(_sw.App, CallerContext.Windows, Ct);
        runtime.SaveNative = _ => _sw.Record("SaveNative");
        runtime.ExportPart = (_, _) => _sw.Record("ExportPart");
        runtime.SaveOwned = (_, _) => _sw.Record("SaveOwned");
        runtime.FirstSavePart = (_, _) => _sw.Record("FirstSavePart");
        runtime.SaveLive = _ => _sw.Record("SaveLive");
        var path = SwPath.From(@"C:\Work\a.SLDPRT", CallerContext.Windows);
        var journal = OpenJournal();
        using var job = JobCommandScope.Begin(new SldWorksSettings(_sw.App), journal, mode);

        JobCommandScope.Snippet(() =>
        {
            runtime.Save(_sw.Part("a"));
            runtime.Export(path, path);
            runtime.FirstSaveOwned("document:a", path);
            runtime.FirstSaveOpenPart("a", path);
            runtime.SaveOpenPart(path);
            _sw.Record("snippet");
            return 0;
        });

        Assert.All(Grants, name => _sw.Expect(name, false));
        _sw.Expect("snippet", mode == Both);
        Assert.False(_sw.CommandInProgress);
        Assert.Empty(journal.Entries);
    }

    [Theory]
    [InlineData((int)Reads)]
    [InlineData((int)Both)]
    public Task Rebuilding_the_referencing_documents_runs_without_the_flag(int number) => OnSta(() =>
    {
        var parent = _sw.Part("Assembly1");
        var edit = new LoadedPartEdit([AgentDocuments.Observe(_sw.App, parent)]);
        var journal = OpenJournal();
        using var job = JobCommandScope.Begin(new SldWorksSettings(_sw.App), journal, (CommandInProgressMode)number);
        _sw.Events.Clear();

        Assert.Empty(edit.RebuildParents(_sw.App, () => { }));

        _sw.Expect("inventory", true);
        _sw.Expect("EditRebuild3", false);
    });

    [Theory]
    [InlineData((int)Off)]
    [InlineData((int)Reads)]
    [InlineData((int)Both)]
    public void A_nested_part_batch_is_refused_and_a_later_one_is_not_in_every_mode(int number)
    {
        var journal = OpenJournal();
        var settings = new FakeSettings([]);
        using (JobCommandScope.Begin(settings, journal, (CommandInProgressMode)number))
        {
            JobCommandScope.Snippet(() =>
            {
                using (Batch(settings, journal))
                    Assert.Throws<IOException>(() => Batch(settings, journal));
                using (Batch(settings, journal))
                    Assert.True(settings.CommandInProgress);
                Assert.Equal((CommandInProgressMode)number == Both, settings.CommandInProgress);
                return 0;
            });
        }

        Assert.False(settings.CommandInProgress);
        Assert.Empty(journal.Entries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_batch_the_snippet_left_open_is_restored_to_off_after_the_hold_ended(bool snippetThrows)
    {
        var journal = OpenJournal();
        var settings = new FakeSettings([]);
        using var job = JobCommandScope.Begin(settings, journal, Both);
        JournaledPartBatch batch = null!;

        var error = Record.Exception(() => JobCommandScope.Snippet(() =>
        {
            batch = Batch(settings, journal);
            return snippetThrows ? throw new IOException("The snippet failed.") : 0;
        }));
        var primary = error ?? new IOException("The Kit.Batch scope must finish inside the snippet.");
        Assert.Same(primary, Record.Exception(() => batch.Abort(primary))); // Abort restores, then rethrows
        Assert.False(settings.CommandInProgress);
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public void A_write_lifted_inside_a_batch_is_outside_the_flag_and_the_hold_comes_back()
    {
        var journal = OpenJournal();
        var settings = new FakeSettings([]);
        using var job = JobCommandScope.Begin(settings, journal, Both);

        JobCommandScope.Snippet(() =>
        {
            using (Batch(settings, journal))
            {
                using (JobCommandScope.Write())
                    Assert.False(settings.CommandInProgress);
                Assert.Equal(1, settings.Holds);
                Assert.Throws<IOException>(() => Batch(settings, journal));
            }
            Assert.Equal(1, settings.Holds);
            return 0;
        });

        Assert.Equal(0, settings.Holds);
        Assert.Empty(journal.Entries);
    }

    [Theory]
    [InlineData((int)Reads)]
    [InlineData((int)Both)]
    public Task A_hidden_read_from_inside_the_snippet_opens_and_closes_without_the_flag(int number) => OnSta(() =>
    {
        var mode = (CommandInProgressMode)number;
        var file = Path.Combine(_root, "closed.SLDPRT");
        File.WriteAllText(file, "saved");
        var copy = _sw.Part("closed", listed: false);
        var hidden = new HiddenDoc<ModelDoc2>(new CopyHost(_sw, copy), new RecordingJournal([]), new LeftoverDocuments(),
            new UnrestoredVisibility(), _log, TimeProvider.System);
        var request = new UnrestrictedSnippetRequest(new(42, DateTimeOffset.UnixEpoch), "test-worker", "-", "Fixture.", [file], null, [],
            10, "session-1");
        var journal = OpenJournal();
        var read = new JobKitRuntime(() => _sw.App, CallerContext.Windows, _ => hidden, Ct);
        var kit = new UnrestrictedKitRuntime(read, _sw.App, new(request, "34.0.0", [], [file], []), journal, () => true, _ => { }, Ct);
        using var job = JobCommandScope.Begin(new SldWorksSettings(_sw.App), journal, mode);
        _sw.Events.Clear();

        JobCommandScope.Snippet(() =>
        {
            _ = kit.WithHidden(SwPath.From(file, CallerContext.Windows), _ => 0);
            _sw.Record("afterRead");
            return 0;
        });

        _sw.Expect("OpenDoc", false);
        _sw.Expect("QuitDoc", false);
        _sw.Expect("afterRead", mode == Both);
        Assert.False(_sw.CommandInProgress);
        Assert.Empty(journal.Entries);
    });

    [Theory]
    [InlineData("holders", "inventory")]
    [InlineData("lightweight", "inventory")]
    [InlineData("assemblyFeatures", "content Part1")]
    [InlineData("protectedSettings", "preference")]
    [InlineData("assemblyCompare", "extension")]
    public Task The_smaller_reads_around_a_write_hold_the_flag(string read, string call) => OnSta(() =>
    {
        var part = _sw.Part("Part1");
        var host = new SldWorksHiddenDocHost(_sw.App, 42, DateTimeOffset.UnixEpoch);
        var snapshot = new AgentAssemblySnapshot("Default", [], [], []);
        var journal = OpenJournal();
        using var job = JobCommandScope.Begin(new SldWorksSettings(_sw.App), journal, Reads);
        _sw.Events.Clear();

        object? result = read switch
        {
            "holders" => host.ReferencedByVisibleDocuments(),
            "lightweight" => host.LightweightHolder([@"C:\Work\child.SLDPRT"]),
            "assemblyFeatures" => AgentAssemblyCheckpoint.Features(part, Ct),
            "protectedSettings" => ProtectedPartSettings.Read(part),
            _ => snapshot.Compare(part, snapshot, AgentAssemblySnapshot.DefaultTolerance),
        };

        _sw.Expect(call, true);
        Assert.False(_sw.CommandInProgress);
        Assert.Empty(journal.Entries);
    });

    [Fact]
    public async Task A_preflight_says_nothing_about_a_flag_that_is_on()
    {
        const int holds = 1;
        var data = TestInstance("off");
        _sw.Part("Part1");
        _sw.Holds = holds;
        using var sta = new StaRunner("receipt STA", new ComMessageFilter());
        using var frame = new Frame();
        var finder = new FakeFinder();
        var instance = new AttachedInstance(System.Environment.ProcessId, DateTimeOffset.UnixEpoch.AddDays(1), "34.0.0", _sw.App);
        finder.Next(instance);
        var connection = new SolidWorksConnection(sta, finder, null, _log, (_, _) => null);
        await sta.RunAsync(connection.TryAttach).WaitAsync(Ct);
        var states = new InstanceStateProvider(data, _log, TimeProvider.System);
        var runner = new JobRunner(new JobRunnerServices(sta, connection, states.For, new Dictionary<string, IToolHandler>(), _log,
            TimeProvider.System, data, _ => { })
        {
            Queries = new QueryCache(Query.Queries.Compiler),
            AgentWriteGeneration = "test-worker",
            AcknowledgeWriteBoundary = (_, _, _, _) => Task.CompletedTask,
        });
        var request = new UnrestrictedSnippetRequest(new(instance.Pid, instance.Started), "test-worker", "ctx.SetResult(1);", "Fixture.",
            [], null, [], 10, "session-1");

        var result = await runner.RunAsync(new RunMessage(JobId.New(), JobKind.Tool,
            JsonSerializer.SerializeToElement(request, JsonSerializerOptions.Web), CallerInfo.Windows,
            new JobDeadlines(30_000, 600_000), UnrestrictedSnippetRequest.Tool), Ct).WaitAsync(Ct);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.DoesNotContain(result.Findings ?? [], item => item.Kind == JobFinding.CommandInProgressOn);
        Assert.Equal(holds, _sw.Holds); // somebody else's is never touched
    }

    [Theory]
    [InlineData(false, false, true, "came on during this write")]
    [InlineData(false, true, true, "already on before this write")]
    [InlineData(true, false, true, "could not switch it off yet")]
    [InlineData(true, false, null, "could not switch it off yet")]
    [InlineData(true, false, false, null)]
    [InlineData(false, false, false, null)]
    [InlineData(false, false, null, null)]
    public void An_acts_result_says_what_the_flag_is(bool owed, bool before, bool? after, string? said)
    {
        var finding = JobRunner.DescribeCommandFlag(owed, before, after);

        if (said is null)
            Assert.Null(finding);
        else
            Assert.Contains(said, finding!.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_the_jobs_that_change_documents_report_the_flag()
    {
        string[] acts = [UnrestrictedSnippetActRequest.Tool, AgentWriteActRequest.Tool, AgentDocumentTools.CleanupAct];
        Assert.All(acts, tool => Assert.True(JobRunner.IsActTool(tool), tool));
        Assert.False(JobRunner.IsActTool(UnrestrictedSnippetRequest.Tool));
        Assert.False(JobRunner.IsActTool(AgentWriteRequest.Tool));
        Assert.False(JobRunner.IsActTool(AgentDocumentTools.Checkpoint));
    }

    [Fact]
    public Task A_batch_an_unrestricted_snippet_never_disposed_is_restored() => OnSta(() =>
    {
        var part = _sw.Part("part");
        var state = AgentDocuments.Observe(_sw.App, part);
        var request = new UnrestrictedSnippetRequest(new(42, DateTimeOffset.UnixEpoch), "test-worker", "-", "Fixture.", [], null, [],
            10, "session-1");
        var journal = OpenJournal();
        var findings = new List<JobFinding>();
        var kit = new UnrestrictedKitRuntime(null!, _sw.App, new(request, "34.0.0", [state], [], [state]), journal, () => true,
            findings.Add, Ct);

        _ = kit.BeginBatch(part);
        Assert.Equal(1, _sw.Holds);
        kit.CloseBatches();

        Assert.Equal(0, _sw.Holds);
        Assert.Empty(journal.Entries);
        Assert.Equal("batchLeftOpen", Assert.Single(findings).Kind);
    });

    [Fact]
    public async Task A_job_first_retries_a_restore_that_did_not_take()
    {
        var data = new DataRoot(_root);
        using var sta = new StaRunner("retry STA", new ComMessageFilter());
        var finder = new FakeFinder();
        var instance = new AttachedInstance(42, DateTimeOffset.UnixEpoch, "34.0.0", _sw.App);
        finder.Next(instance);
        var connection = new SolidWorksConnection(sta, finder, null, _log, (_, _) => null);
        await sta.RunAsync(connection.TryAttach).WaitAsync(Ct);
        var states = new InstanceStateProvider(data, _log, TimeProvider.System, (_, _) => true);
        var settings = new FakeSettings([]);
        await sta.RunAsync(() => Abandon(settings, states.For(instance).Journal)).WaitAsync(Ct);
        var runner = new JobRunner(new JobRunnerServices(sta, connection, states.For, new Dictionary<string, IToolHandler>(), _log,
            TimeProvider.System, data, _ => { })
        {
            SettingsFor = _ => settings,
        });

        // Any job, also one that is no write: here a tool the worker does not have.
        _ = await runner.RunAsync(new RunMessage(JobId.New(), JobKind.Tool, JsonSerializer.SerializeToElement(new { }),
            CallerInfo.Windows, new JobDeadlines(30_000, 600_000), "status"), Ct).WaitAsync(Ct);

        Assert.False(settings.CommandInProgress);
        Assert.Empty(states.For(instance).Journal.Entries);
    }

    /// <summary>Leaves the flag on with its journal entry, as a restore SolidWorks rejected does.</summary>
    private static void Abandon(FakeSettings settings, WorkerJournal journal)
    {
        var scope = CommandInProgressScope.Enter(settings, journal)!;
        settings.ThrowNext = Marshal.GetExceptionForHR(unchecked((int)0x80010001));
        settings.FailCalls = 2;
        scope.Dispose();
        Assert.True(settings.CommandInProgress);
        Assert.Single(journal.Entries);
    }

    [Fact]
    public void Switching_the_flag_is_timed_as_its_own_phase()
    {
        var journal = OpenJournal();
        var settings = new FakeSettings([]) { OnCall = () => Thread.Sleep(5) };
        using var timing = JobMeasurements.Start();
        using (JobMeasurements.Phase("save"))
        using (CommandInProgressScope.Enter(settings, journal))
        {
        }

        var phases = timing.Phases().ToDictionary(phase => phase.Name, phase => phase.Ms);
        Assert.True(phases[CommandInProgressScope.PhaseName] >= 20, string.Join(", ", phases));
        Assert.True(phases["save"] < phases[CommandInProgressScope.PhaseName], string.Join(", ", phases));
    }

    [Fact]
    public void A_worker_killed_inside_the_snippet_and_its_batch_is_replayed_to_off()
    {
        var data = new DataRoot(_root);
        var started = new DateTimeOffset(2026, 11, 18, 8, 0, 0, TimeSpan.Zero);
        var instance = new AttachedInstance(42, started, "34.0.0", new object());
        var settings = new FakeSettings([]);
        var killed = new InstanceStateProvider(data, _log, TimeProvider.System, (_, _) => true).For(instance).Journal;
        var job = JobCommandScope.Begin(settings, killed, Both);
        JournalDocument atDeath = null!;
        var store = new JournalStore(data.JournalPath(SlotId.User));
        JobCommandScope.Snippet(() =>
        {
            using (Batch(settings, killed))
                atDeath = store.Load()!;
            return 0;
        });
        job.Dispose();
        // The process died inside the batch: the journal on disk and SolidWorks' flag are as they were then.
        store.Save(atDeath);
        settings.CommandInProgress = true;
        var states = new InstanceStateProvider(data, _log, TimeProvider.System, (_, _) => true);
        var replayer = new JournalReplayer<FakeDoc>(states, _ => new FakeHiddenDocHost([]), _log, TimeProvider.System, settingsFor: _ => settings);

        Assert.Equal(ReplayOutcome.Done, replayer.Replay(instance).Outcome);

        Assert.False(settings.CommandInProgress);
        Assert.Empty(states.For(instance).Journal.Entries);
    }

    [Theory]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(OperationCanceledException))]
    [InlineData(typeof(COMException))]
    public void A_snippet_that_fails_is_rethrown_and_the_flag_is_off_after_it(Type type)
    {
        var settings = new FakeSettings([]);
        var journal = OpenJournal();
        var failure = type == typeof(COMException) ? Marshal.GetExceptionForHR(unchecked((int)0x80004005))! : (Exception)Activator.CreateInstance(type)!;
        using var job = JobCommandScope.Begin(settings, journal, Both);

        Assert.Same(failure, Record.Exception(() => JobCommandScope.Snippet<int>(() => throw failure)));

        Assert.False(settings.CommandInProgress);
        Assert.Empty(journal.Entries);
    }

    [Theory]
    [InlineData((int)Reads, 1)]
    [InlineData((int)Both, 1)]
    public void A_true_the_snippet_sets_and_leaves_is_not_cleared(int number, int left)
    {
        var settings = new FakeSettings([]);
        var journal = OpenJournal();
        using var job = JobCommandScope.Begin(settings, journal, (CommandInProgressMode)number);

        JobCommandScope.Snippet(() => settings.CommandInProgress = true);

        // Only SW-Agent's own hold is given back: what is left belongs to whoever set it, and the job's result says so.
        Assert.Equal(left, settings.Holds);
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public void A_flag_that_was_already_on_stays_on()
    {
        var settings = new FakeSettings([]) { CommandInProgress = true };
        var journal = OpenJournal();
        using var job = JobCommandScope.Begin(settings, journal, Both);

        JobCommandScope.Snippet(() => 0);

        Assert.True(settings.CommandInProgress);
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public void A_slow_rejected_restore_is_not_retried_at_once_and_is_set_back_by_the_next_retry()
    {
        var events = new List<string>();
        var settings = new FakeSettings(events);
        var journal = OpenJournal();
        var scope = CommandInProgressScope.Enter(settings, journal)!;
        var calls = 0;
        settings.OnCall = () =>
        {
            calls++;
            Thread.Sleep(TimeSpan.FromSeconds(2.1));
            throw Marshal.GetExceptionForHR(unchecked((int)0x80010001))!;
        };

        scope.Dispose();

        Assert.Equal(1, calls);
        Assert.True(CommandInProgressScope.HasAbandoned(journal));
        settings.OnCall = null;
        CommandInProgressScope.RetryAbandoned(_ => new InstanceState(journal, null!, null!),
            new AttachedInstance(42, DateTimeOffset.UnixEpoch, "34.0.0", _sw.App), _ => settings);
        Assert.False(settings.CommandInProgress);
        Assert.Empty(journal.Entries);
    }

    [Theory]
    [InlineData(null, (int)Reads)]
    [InlineData("", (int)Off)]
    [InlineData("on", (int)Off)]
    [InlineData("OFF", (int)Off)]
    [InlineData("Reads\r\n", (int)Reads)]
    public void The_setting_is_reads_unless_the_file_says_otherwise(string? content, int expected)
    {
        var data = TestInstance(content);

        Assert.Equal((CommandInProgressMode)expected, CommandInProgressSetting.For(data, _log.Event));
        // A normal install has the same setting.
        Assert.Equal((CommandInProgressMode)expected, CommandInProgressSetting.For(new DataRoot(data.Root), _log.Event));
    }

    [Fact]
    public void Reads_and_snippet_is_accepted_in_a_test_instance_only()
    {
        var data = TestInstance("READS+SNIPPET");

        Assert.Equal(Reads, CommandInProgressSetting.For(new DataRoot(data.Root), _log.Event));
        Assert.True(_log.Has("job.commandInProgressSetting"));
        Assert.Equal(Both, CommandInProgressSetting.For(data, _log.Event));
    }

    [Fact]
    public void The_setting_is_read_once_per_worker()
    {
        var data = TestInstance("reads");
        Assert.Equal(Reads, CommandInProgressSetting.For(data, _log.Event));
        File.WriteAllText(Path.Combine(data.Root, CommandInProgressSetting.FileName), "off");

        Assert.Equal(Reads, CommandInProgressSetting.For(data, _log.Event));
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData("off", null, false)] // the writes' switch turns the reads off too
    [InlineData(null, "off", false)]
    public async Task A_feature_tree_job_may_hold_the_flag(string? writes, string? reads, bool held)
    {
        var data = TestInstance(writes);
        if (reads is not null)
            File.WriteAllText(Path.Combine(data.Root, ReadCommandFlagSetting.FileName), reads);
        using var sta = new StaRunner("flag STA", new ComMessageFilter());
        using var frame = new Frame();
        var finder = new FakeFinder();
        var instance = new AttachedInstance(System.Environment.ProcessId, DateTimeOffset.UnixEpoch.AddDays(1), "34.0.0", _sw.App);
        finder.Next(instance);
        var connection = new SolidWorksConnection(sta, finder, null, _log, (_, _) => null);
        await sta.RunAsync(connection.TryAttach).WaitAsync(Ct);
        var states = new InstanceStateProvider(data, _log, TimeProvider.System);
        var tool = new Walking(() => _sw.CommandInProgress);
        var runner = new JobRunner(new JobRunnerServices(sta, connection, states.For,
            new Dictionary<string, IToolHandler> { [tool.Name] = tool }, _log, TimeProvider.System, data, _ => { }));

        var result = await runner.RunAsync(new RunMessage(JobId.New(), JobKind.Tool, JsonSerializer.SerializeToElement(new { }),
            CallerInfo.Windows, new JobDeadlines(30_000, 600_000), tool.Name), Ct).WaitAsync(Ct);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(held, tool.Held);
        Assert.False(_sw.CommandInProgress);
        Assert.Empty(states.For(instance).Journal.Entries);
    }

    private sealed class Walking(Func<bool> flag) : IToolHandler
    {
        public string Name => "sw_feature_tree";

        public bool NeedsSolidWorks => true;

        internal bool Held { get; private set; }

        public JsonObject Run(JsonElement payload, ToolContext context)
        {
            using var walk = JobCommandScope.Walk();
            Held = flag();
            return [];
        }
    }

    private DataRoot TestInstance(string? content)
    {
        var root = Directory.CreateDirectory(Path.Combine(_root, "instance")).FullName;
        if (content is not null)
            File.WriteAllText(Path.Combine(root, CommandInProgressSetting.FileName), content);
        return new DataRoot(root, "flag");
    }

    private static JournaledPartBatch Batch(FakeSettings settings, WorkerJournal journal) => JournaledPartBatch.Begin(settings, journal,
        "Part1", () => [], () => true, () => { }, _ => { }, CancellationToken.None, suppressGraphics: false);

    private WorkerJournal OpenJournal(TestLog? log = null) =>
        WorkerJournal.Open(new JournalStore(Path.Combine(_root, Guid.NewGuid().ToString("N") + ".json")), 42,
            DateTimeOffset.UnixEpoch, (_, _) => true, log ?? _log, TimeProvider.System, swMajor: 34);

    private static async Task OnSta(Action action)
    {
        using var sta = new StaRunner("command flag fixture", new ComMessageFilter());
        await sta.RunAsync(action).WaitAsync(Ct);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    /// <summary>
    /// The busy check looks for SolidWorks' frame as the process's main window: this process stands in for SolidWorks, with a
    /// window off the screen that takes no focus.
    /// </summary>
    internal sealed class Frame : IDisposable
    {
        private readonly nint _window;

        internal Frame()
        {
            const uint toolWindowNoActivate = 0x08000080, popupVisible = 0x90000000;
            _window = CreateWindowEx(toolWindowNoActivate, "STATIC", "SW-Agent test frame", popupVisible, -32000, -32000, 1, 1, 0, 0, 0, 0);
            Assert.NotEqual(0, _window);
        }

        public void Dispose() => _ = DestroyWindow(_window);

        [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode)]
        private static extern nint CreateWindowEx(uint exStyle, string className, string title, uint style, int x, int y, int width,
            int height, nint parent, nint menu, nint module, nint parameter);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyWindow(nint window);
    }

    private sealed class HeldInput : IWriteInputHold
    {
        public bool IsHolding => true;
        public bool WasReleasedByUser => false;
    }

    private sealed class CopyHost(FakeSolidWorks sw, ModelDoc2 copy) : IHiddenDocHost<ModelDoc2>
    {
        private string? _open;

        public bool GetDocumentVisible(int type) => true;
        public void SetDocumentVisible(bool visible, int type) => sw.Record("DocumentVisible");
        public IReadOnlyList<OpenDocument> OpenDocuments() => _open is null ? [] : [new(_open, "copy", Visible: false)];
        public IReadOnlyList<(string Held, string Holder)> ReferencedByVisibleDocuments() => [];
        public IReadOnlyList<string> Dependencies(string path) => [];

        public ModelDoc2? Open(string path, int type, out int errors, out int warnings)
        {
            sw.Record("OpenDoc");
            (errors, warnings, _open) = (0, 0, path);
            return copy;
        }

        public string PathOf(ModelDoc2 document) => _open!;
        public void Release(ModelDoc2 document) { }

        public void QuitDoc(string name)
        {
            sw.Record("QuitDoc");
            _open = null;
        }

        public void CollectReleasedWrappers() { }
    }

    /// <summary>A stand-in SolidWorks whose every recorded call notes what <c>CommandInProgress</c> read at that moment.</summary>
    private sealed class FakeSolidWorks
    {
        private readonly List<IPartModel> _open = [];
        private IPartModel? _active;

        internal FakeSolidWorks()
        {
            App = StandIn.Create<IApp>(
                ("get_CommandInProgress", _ => CommandInProgress),
                ("set_CommandInProgress", args => { Holds = (bool)args[0]! ? Holds + 1 : Math.Max(0, Holds - 1); return null; }),
                ("GetDocuments", _ => { Record("inventory"); return _open.Cast<object>().ToArray(); }),
                ("get_ActiveDoc", _ => _active),
                ("RevisionNumber", _ => "34.0.0"),
                ("GetRunningCommandInfo", BusyCheck),
                ("GetDocumentVisible", _ => VisibleDefault),
                ("DocumentVisible", args => { Record("DocumentVisible"); VisibleDefault = (bool)args[0]!; return null; }),
                ("GetCurrentWorkingDirectory", _ => WorkingDirectory),
                ("SetCurrentWorkingDirectory", args => { Record("SetCurrentWorkingDirectory"); WorkingDirectory = (string)args[0]!; return true; }),
                ("GetUserPreferenceStringValue", _ => Template),
                ("GetDocumentTemplate", _ => Template),
                ("GetDocumentCount", _ => _open.Count),
                ("NewDocument", _ =>
                {
                    Record("NewDocument");
                    return Part("Part2");
                }));
        }

        // The test project does not reference the commands interop; the worker's own copy sits next to it.
        private static readonly int NoCommand = Convert.ToInt32(Enum.Parse(System.Reflection.Assembly.Load("SolidWorks.Interop.swcommands")
            .GetType("SolidWorks.Interop.swcommands.swCommands_e", throwOnError: true)!, "swCommands_NoCommand"), CultureInfo.InvariantCulture);

        private object? BusyCheck(object?[] args)
        {
            Record("busy");
            args[0] = NoCommand;
            args[1] = "";
            args[2] = false;
            return null;
        }

        internal ISldWorks App { get; }
        /// <summary>SolidWorks counts the flag: every true set needs its own false.</summary>
        internal int Holds { get; set; }
        internal bool CommandInProgress => Holds > 0;
        internal bool VisibleDefault { get; set; } = true;
        internal string WorkingDirectory { get; set; } = @"C:\Work";
        internal string Template { get; set; } = "";
        internal List<(string Name, bool Flag)> Events { get; } = [];

        internal void Record(string name) => Events.Add((name, CommandInProgress));

        /// <summary>Every <paramref name="name"/> event, from the first <paramref name="after"/> one on, read the flag as given.</summary>
        internal void Expect(string name, bool flag, string? after = null)
        {
            var from = after is null ? 0 : Events.FindIndex(item => item.Name == after) + 1;
            Assert.True(after is null || from > 0, $"No '{after}' event.");
            var found = Events.Skip(from).Where(item => item.Name == name).ToArray();
            var all = string.Join(", ", Events.Select(item => $"{item.Name}={item.Flag}"));
            Assert.True(found.Length > 0, $"No '{name}' event in: {all}");
            Assert.True(found.All(item => item.Flag == flag), $"'{name}' should read {flag} in: {all}");
        }

        internal IPartModel Part(string title, string path = "", bool dirty = false, bool listed = true)
        {
            var properties = StandIn.Create<CustomPropertyManager>(("GetNames", _ => null), ("get_Count", _ => 0));
            var configuration = StandIn.Create<Configuration>(("get_Name", _ => "Default"));
            var extension = StandIn.Create<ModelDocExtension>(
                ("get_NeedsRebuild2", _ => (int)swModelRebuildStatus_e.swModelRebuildStatus_FullyRebuilt),
                ("GetWhatsWrongCount", _ => 0), ("ListExternalFileReferencesCount", _ => 0), ("GetDependencies", _ => null),
                ("get_CustomPropertyManager", _ => properties),
                ("GetUserPreferenceInteger", _ => { Record("preference"); return 0; }),
                ("SaveAs3", args =>
                {
                    var destination = (string)args[0]!;
                    Record(destination.EndsWith(".step", StringComparison.OrdinalIgnoreCase) ? "SaveAs3 step" : "SaveAs3 copy");
                    File.WriteAllText(destination, "native");
                    return true;
                }));
            var manager = StandIn.Create<ConfigurationManager>(("get_ActiveConfiguration", _ => configuration));
            var saved = !dirty;
            var part = StandIn.Create<IPartModel>(
                ("GetType", _ => (int)swDocumentTypes_e.swDocPART), ("GetTitle", _ => title), ("GetPathName", _ => path),
                ("GetSaveFlag", _ => !saved), ("GetUpdateStamp", _ => 1), ("get_Visible", _ => true),
                ("get_ConfigurationManager", _ => manager), ("GetActiveConfiguration", _ => configuration),
                ("GetConfigurationNames", _ => ConfigurationNames), ("get_Extension", _ => { Record("extension"); return extension; }),
                ("get_MaterialPropertyValues", _ => null),
                ("GetMaterialPropertyName2", args => { args[1] = ""; return ""; }),
                ("get_SelectionManager", _ => StandIn.Create<SelectionMgr>(("GetSelectedObjectCount2", _ => 0))),
                ("FirstFeature", _ => { Record("content " + title); return null; }),
                ("GetBodies2", _ => null), ("FeatureByPositionReverse", _ => { Record("health"); return null; }), ("GetActiveSketch2", _ => null), ("IsEditingSelf", _ => true),
                ("ForceRebuild3", _ => true), ("EditRebuild3", _ => { Record("EditRebuild3"); return true; }),
                ("Save3", _ =>
                {
                    Record("Save3");
                    saved = true;
                    if (path.Length != 0)
                        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5));
                    return true;
                }));
            if (listed)
            {
                _open.Add(part);
                _active = part;
            }
            return part;
        }
    }
}
