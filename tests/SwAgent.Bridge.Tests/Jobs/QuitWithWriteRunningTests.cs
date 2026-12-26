using System.Text.Json.Nodes;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Worker;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Journal;
using SwAgent.Tests.Shared;
using Xunit;

namespace SwAgent.Bridge.Tests.Jobs;

/// <summary>Quit while a write's job will not finish, on the real clock: the quit ends and the change says only what is known.</summary>
public sealed class QuitWithWriteRunningTests
{
    private static readonly string[] Targets = [@"C:\Work\fixture.SLDPRT"];
    private static readonly string[] PairedTargets = [@"C:\models\first.SLDPRT", @"C:\models\second.SLDPRT"];
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("acting", true, "needs_recovery")]
    [InlineData("acting", false, "needs_recovery")]
    [InlineData("exit-on-cancel", true, "needs_recovery")]
    [InlineData("verifying", true, "partial")]
    [InlineData("backup", true, "cancelled")]
    public async Task Quit_reports_an_unfinished_write_as_unknown_and_ends(string hang, bool killEnabled, string expected)
    {
        using var folder = new TempFolder();
        var data = new DataRoot(folder.Path);
        string[] args = hang == "exit-on-cancel" ? ["--fake-hang-write", hang] : ["--fake-hang-write", hang, "--fake-ignore-cancel"];
        // With the kill switched off, a worker that ignores shutdown too is left running by the quit.
        var setup = Setup(data, killEnabled, killEnabled ? args : [.. args, "--fake-ignore-shutdown"]);
        var stage = hang is "verifying" or "backup" ? hang : "acting";
        string id;
        await using (var bridge = await Ready(setup))
        {
            await using (var client = await bridge.ConnectAsync())
                await client.CallAsync("sw_run_snippet", Edit());
            await FakeWorkers.Until(() => bridge.Host.Changes.SlotStatus?.Stage == stage, TimeSpan.FromSeconds(15), stage);
            id = bridge.Host.Changes.SlotStatus!.ChangeId;
            // A SolidWorks that runs, with something left off in it, for the quit report.
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            var started = new DateTimeOffset(self.StartTime.ToUniversalTime(), TimeSpan.Zero);
            new JournalStore(data.JournalPath(SlotId.User)).Save(JournalDocument.Empty
                .WithEntry(self.Id, started, new DocumentVisibleEntry("v2", started, 2, true)));

            await bridge.Host.StopAsync().WaitAsync(TimeSpan.FromSeconds(40), Ct);

            var record = bridge.Host.Changes.Find(id)!;
            var report = record.ToResult().ToJsonString();
            if (expected == "needs_recovery")
                Assert.Equal(ChangeStage.NeedsRecovery, record.Stage);
            else
                Assert.Equal(expected, record.Outcome);
            var said = hang switch
            {
                "backup" => "nothing was written",
                "verifying" => "worker ended during verification",
                _ => "outcome is unknown",
            };
            Assert.Contains(said, report, StringComparison.Ordinal);
            if (hang == "backup")
                Assert.DoesNotContain("outcome is unknown", report, StringComparison.Ordinal);
            Assert.DoesNotContain("starting a new", report, StringComparison.Ordinal);
            if (!killEnabled)
                Assert.True(bridge.Log.Has("worker.killGated"));
            Assert.Equal("stopped", StatusJsonFile.Read(data.StatusJsonPath)!["solidWorks"]!["state"]!.GetValue<string>());
            // However the worker ended, the quit lost the job, so what it may have left behind is reported.
            Assert.True(File.Exists(QuitReport.PathIn(data)));
        }

        if (expected != "needs_recovery")
            return;
        await using var next = await Ready(Setup(data, killEnabled: true, []));
        await FakeWorkers.Until(() => next.Host.Changes.Find(id)!.Stage == ChangeStage.Done, TimeSpan.FromSeconds(15), "recovery");
        Assert.Equal("restored", next.Host.Changes.Find(id)!.Outcome);
    }

    [Fact]
    public async Task A_recovery_cut_short_by_a_quit_is_taken_up_by_the_next_start()
    {
        using var folder = new TempFolder();
        var data = new DataRoot(folder.Path);
        string id;
        await using (var bridge = await Ready(Setup(data, killEnabled: true, ["--fake-hang-write", "acting", "--fake-ignore-cancel"])))
        {
            await using (var client = await bridge.ConnectAsync())
                await client.CallAsync("sw_run_snippet", Edit());
            await FakeWorkers.Until(() => bridge.Host.Changes.SlotStatus?.Stage == "acting", TimeSpan.FromSeconds(15), "acting");
            id = bridge.Host.Changes.SlotStatus!.ChangeId;
            await bridge.Host.StopAsync().WaitAsync(TimeSpan.FromSeconds(40), Ct);
        }

        // This recovery obeys the quit's cancel.
        await using (var bridge = await Ready(Setup(data, killEnabled: true, ["--fake-hang-write", "recovery"])))
        {
            await FakeWorkers.Until(() => bridge.Host.Changes.Find(id)!.Stage == ChangeStage.RestorePending &&
                bridge.Host.Supervisor.Snapshot().RunningJob is not null, TimeSpan.FromSeconds(15), "the recovery");
            await bridge.Host.StopAsync().WaitAsync(TimeSpan.FromSeconds(40), Ct);
            Assert.Equal(ChangeStage.RestorePending, bridge.Host.Changes.Find(id)!.Stage);
        }

        await using var next = await Ready(Setup(data, killEnabled: true, []));
        await FakeWorkers.Until(() => next.Host.Changes.Find(id)!.Stage == ChangeStage.Done, TimeSpan.FromSeconds(15), "recovery");
        Assert.Equal("restored", next.Host.Changes.Find(id)!.Outcome);
    }

    [Theory]
    [InlineData("preflight")]
    [InlineData("acting")]
    public async Task A_quit_that_kills_an_owned_cleanup_lists_the_documents_that_may_still_be_open(string stage)
    {
        using var folder = new TempFolder();
        var data = new DataRoot(folder.Path);
        using var attached = System.Diagnostics.Process.GetCurrentProcess();
        var started = new DateTimeOffset(attached.StartTime.ToUniversalTime(), TimeSpan.Zero);
        var setup = new BridgeSetup
        {
            ExistingDataRoot = data,
            WorkerArgs = ["--fake-attached", attached.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--fake-attached-started", started.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                "--fake-agent-write", "owned-budget", "--fake-revision", "32.5.0", "--fake-hang-write", "acting", "--fake-ignore-cancel"],
            // "Pause setup" below stalls that part's cleanup preflight instead.
            InlineWindow = TimeSpan.FromMilliseconds(200),
            KillEnabled = true,
            Supervisor = options => options with { StopJobWait = TimeSpan.FromSeconds(1), ShutdownWait = TimeSpan.FromSeconds(2) },
            WriteApprovalPresenter = new Approves(),
        };
        await using var bridge = await Ready(setup);
        await using var client = await bridge.ConnectAsync();
        var (created, _) = await client.CallAsync("sw_run_snippet", new
        {
            code = "ctx.SetResult(1);", purpose = "Create an isolated study part.", effects = "edits-open-document",
            newDocument = "part", writeContract = "agent-v1", recoveryPolicy = "agent-managed",
            @params = new { fixtureTitle = stage == "preflight" ? "Pause setup" : "Left open by the quit" },
        });
        for (var poll = 0; poll < 10 && created["pending"] is not null; poll++)
            (created, _) = await client.CallAsync("sw_change", new { id = created["id"]!.GetValue<string>(), waitSeconds = 5 });
        Assert.True(created["artifacts"] is not null, created.ToJsonString());
        var artifact = created["artifacts"]![0]!;
        var artifactRef = artifact["artifactRef"]!.GetValue<string>();
        await client.CallAsync("sw_cleanup_change",
            new { changeId = artifact["changeId"]!.GetValue<string>(), artifactRefs = new[] { artifactRef } });
        await FakeWorkers.Until(() => bridge.Host.Changes.SlotStatus?.Stage == stage &&
            bridge.Host.Supervisor.Snapshot().RunningJob is not null, TimeSpan.FromSeconds(15), "the cleanup " + stage);
        var id = bridge.Host.Changes.SlotStatus!.ChangeId;

        await bridge.Host.StopAsync().WaitAsync(TimeSpan.FromSeconds(40), Ct);

        var record = bridge.Host.Changes.Find(id)!;
        var report = record.ToResult().ToJson();
        if (stage == "preflight")
        {
            Assert.Equal(("cancelled", ErrorCode.Cancelled), (record.Outcome, record.ReportError));
            Assert.Contains("nothing was written", report.ToJsonString(), StringComparison.Ordinal);
            Assert.DoesNotContain("outcome is unknown", report.ToJsonString(), StringComparison.Ordinal);
        }
        Assert.True(report["workerTerminated"]!.GetValue<bool>(), report.ToJsonString());
        Assert.Contains(report["ownedArtifactReconciliation"]!["ownershipProofLost"]!.AsArray(),
            row => row!["artifactRef"]!.GetValue<string>() == artifactRef);
    }

#if DEBUG
    // Process.Kill of a whole tree throws when a child cannot be ended. The first row is that failure, which the kill takes
    // itself; the second stands for anything else that escapes it, which ends the serving of that worker.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_stop_now_whose_kill_throws_is_answered_and_lists_what_may_be_open(bool childSurvived)
    {
        using var folder = new TempFolder();
        var data = new DataRoot(folder.Path);
        using var attached = System.Diagnostics.Process.GetCurrentProcess();
        var started = new DateTimeOffset(attached.StartTime.ToUniversalTime(), TimeSpan.Zero);
        var thrown = 0;
        await using var bridge = await Ready(new BridgeSetup
        {
            ExistingDataRoot = data,
            WorkerArgs = ["--fake-attached", attached.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--fake-attached-started", started.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                "--fake-agent-write", "owned-budget", "--fake-revision", "32.5.0", "--fake-hang-write", "acting", "--fake-ignore-cancel"],
            InlineWindow = TimeSpan.FromMilliseconds(200),
            KillEnabled = true,
            Supervisor = options => options with
            {
                StopJobWait = TimeSpan.FromSeconds(1),
                AfterKill = () =>
                {
                    if (Interlocked.Exchange(ref thrown, 1) == 0)
                        throw childSurvived ? new AggregateException("A child could not be ended.")
                            : new NotSupportedException("The kill failed.");
                },
            },
            WriteApprovalPresenter = new Approves(),
        });
        await using var client = await bridge.ConnectAsync();
        var artifact = await CreatedPart(client, "Left open by the stop");
        var artifactRef = artifact["artifactRef"]!.GetValue<string>();
        await client.CallAsync("sw_cleanup_change",
            new { changeId = artifact["changeId"]!.GetValue<string>(), artifactRefs = new[] { artifactRef } });
        var supervisor = bridge.Host.Supervisor;
        await FakeWorkers.Until(() => bridge.Host.Changes.SlotStatus?.Stage == "acting" && supervisor.Snapshot().RunningJob is not null,
            TimeSpan.FromSeconds(15), "the cleanup act");
        var id = bridge.Host.Changes.SlotStatus!.ChangeId;
        var snapshot = supervisor.Snapshot();

        await supervisor.StopNowAsync(snapshot.RunningJob!.Value, snapshot.WorkerGeneration).WaitAsync(TimeSpan.FromSeconds(30), Ct);
        await FakeWorkers.Until(() => bridge.Host.Changes.Find(id)!.Stage == ChangeStage.Done, TimeSpan.FromSeconds(15), "the change to end");

        Assert.Equal(1, thrown);
        var record = bridge.Host.Changes.Find(id)!;
        var report = record.ToResult().ToJson();
        Assert.Equal(ErrorCode.Cancelled, record.ReportError);
        Assert.True(report["workerTerminated"]!.GetValue<bool>(), report.ToJsonString());
        Assert.Contains(report["ownedArtifactReconciliation"]!["ownershipProofLost"]!.AsArray(),
            row => row!["artifactRef"]!.GetValue<string>() == artifactRef);
        await FakeWorkers.Until(() => bridge.Log.Lines.Count(line => line.StartsWith("worker.started ", StringComparison.Ordinal)) == 2,
            TimeSpan.FromSeconds(15), "the next worker");
        Assert.Contains("recovering=True", bridge.Log.Lines.Last(line => line.StartsWith("worker.started ", StringComparison.Ordinal)),
            StringComparison.Ordinal);
    }
#endif

    // A part the session owns, as a creation reports it.
    private static async Task<JsonNode> CreatedPart(BridgeUnderTest.Client client, string title)
    {
        var (created, _) = await client.CallAsync("sw_run_snippet", new
        {
            code = "ctx.SetResult(1);", purpose = "Create an isolated study part.", effects = "edits-open-document",
            newDocument = "part", writeContract = "agent-v1", recoveryPolicy = "agent-managed",
            @params = new { fixtureTitle = title },
        });
        for (var poll = 0; poll < 10 && created["pending"] is not null; poll++)
            (created, _) = await client.CallAsync("sw_change", new { id = created["id"]!.GetValue<string>(), waitSeconds = 5 });
        Assert.True(created["artifacts"] is not null, created.ToJsonString());
        return created["artifacts"]![0]!;
    }

    [Fact]
    public async Task A_paired_edit_a_quit_interrupted_after_its_first_part_can_still_be_recovered_after_restart()
    {
        using var folder = new TempFolder();
        var data = new DataRoot(folder.Path);
        const string session = "paired-owner";
        var presenter = new Asks();
        BridgeSetup Paired(string[] args) => new()
        {
            ExistingDataRoot = data,
            WorkerArgs = ["--fake-attached", "4242", "--fake-paired-edit", .. args],
            InlineWindow = TimeSpan.FromMilliseconds(200),
            KillEnabled = true,
            Supervisor = options => options with { StopJobWait = TimeSpan.FromSeconds(1), ShutdownWait = TimeSpan.FromSeconds(2) },
            WriteApprovalPresenter = presenter,
        };
        string id;
        await using (var bridge = await Ready(Paired(["--fake-hang-write", "acting", "--fake-ignore-cancel"])))
        {
            await using var client = await bridge.ConnectAsync(session);
            await client.CallAsync("sw_run_snippet", new
            {
                code = PairedStandaloneEdit.Code, purpose = "Change two live parts", effects = "edits-open-document",
                targets = PairedTargets,
                @params = new { dimension = "D1@Boss-Extrude1", firstMetres = 0.022, secondMetres = 0.023 },
            });
            (await presenter.Next()).Answer.SetResult(true);
            await FakeWorkers.Until(() => bridge.Host.Changes.SlotStatus is { Stage: "acting" } held &&
                File.Exists(Path.Combine(data.BackupsDir, held.ChangeId, "paired-standalone-progress.json")),
                TimeSpan.FromSeconds(15), "the paired act");
            id = bridge.Host.Changes.SlotStatus!.ChangeId;

            await bridge.Host.StopAsync().WaitAsync(TimeSpan.FromSeconds(40), Ct);

            var record = bridge.Host.Changes.Find(id)!;
            Assert.Equal(("partial", ErrorCode.BridgeRestarted), (record.Outcome, record.ReportError));
        }

        await using var next = await Ready(Paired([]));
        await using var owner = await next.ConnectAsync(session);
        var (undo, isError) = await owner.CallAsync("sw_undo_change", new { changeId = id });
        Assert.False(isError, undo.ToJsonString());
        var (review, answer) = await presenter.Next();
        Assert.Equal("Recover first open part", review.Action);
        answer.SetResult(false);
    }

    [Fact]
    public async Task Quit_during_a_checkpoint_that_ignores_cancel_ends_cancelled()
    {
        using var folder = new TempFolder();
        var data = new DataRoot(folder.Path);
        await using var bridge = await Ready(Setup(data, killEnabled: true, ["--fake-hang-write", "checkpoint", "--fake-ignore-cancel"]));
        await using var client = await bridge.ConnectAsync();
        var call = client.CallAsync("sw_checkpoint_document", new { documentRef = "document:" + Guid.NewGuid().ToString("N") });
        await FakeWorkers.Until(() => bridge.Host.Changes.SlotStatus is not null &&
            bridge.Host.Supervisor.Snapshot().RunningJob is not null, TimeSpan.FromSeconds(15), "the checkpoint");
        var id = bridge.Host.Changes.SlotStatus!.ChangeId;
        await call;

        await bridge.Host.StopAsync().WaitAsync(TimeSpan.FromSeconds(40), Ct);

        var record = bridge.Host.Changes.Find(id)!;
        Assert.Equal("cancelled", record.Outcome);
        Assert.Contains("nothing was written", record.ToResult().ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Quit_during_a_preflight_that_ignores_cancel_ends_with_nothing_written()
    {
        using var folder = new TempFolder();
        var data = new DataRoot(folder.Path);
        await using var bridge = await Ready(Setup(data, killEnabled: true, ["--fake-ignore-cancel"]));
        await using (var client = await bridge.ConnectAsync())
            await client.CallAsync("sw_run_snippet", new
            {
                code = "throw new InvalidOperationException();", purpose = "Inspect the declared export scope",
                effects = "writes-new-files", targets = Array.Empty<string>(), outputFolder = @"C:\Work\output-slow",
            });
        await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot().RunningJob is not null, TimeSpan.FromSeconds(10), "the preflight");
        var id = bridge.Host.Changes.SlotStatus!.ChangeId;

        await bridge.Host.StopAsync().WaitAsync(TimeSpan.FromSeconds(40), Ct);

        var record = bridge.Host.Changes.Find(id)!;
        Assert.Equal((ChangeStage.Done, "cancelled"), (record.Stage, record.Outcome));
        Assert.DoesNotContain(record.Stages, step => step.Stage == ChangeStage.Acting);
    }

    internal static object Edit() => new
    {
        code = "ctx.SetResult(42);", purpose = "Edit an independent closed part.", effects = "modifies-models",
        targets = Targets, writeContract = "agent-v1", recoveryPolicy = "agent-managed", activeConfiguration = "Default",
    };

    internal static BridgeSetup Setup(DataRoot data, bool killEnabled, string[] args) => new()
    {
        ExistingDataRoot = data,
        WorkerArgs = ["--fake-attached", "4242", "--fake-agent-write", "closed-ok", "--fake-revision", "34.1.1",
            "--fake-step-restore", "--fake-step-recover", "restored", .. args],
        InlineWindow = TimeSpan.FromMilliseconds(200),
        KillEnabled = killEnabled,
        Supervisor = options => options with { StopJobWait = TimeSpan.FromSeconds(1), ShutdownWait = TimeSpan.FromSeconds(2) },
        WriteApprovalPresenter = new Approves(),
    };

    private static async Task<BridgeUnderTest> Ready(BridgeSetup setup)
    {
        var bridge = await BridgeUnderTest.StartAsync(setup);
        await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot() is { State: BridgeState.Ready, Attached: not null },
            TimeSpan.FromSeconds(15), "the fake instance");
        return bridge;
    }

    internal sealed class Asks : IWriteApprovalPresenter
    {
        private readonly System.Threading.Channels.Channel<(WriteApproval, TaskCompletionSource<bool>)> _asked =
            System.Threading.Channels.Channel.CreateUnbounded<(WriteApproval, TaskCompletionSource<bool>)>();

        public Task<bool> PresentAsync(WriteApproval approval, CancellationToken cancellationToken)
        {
            var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _asked.Writer.TryWrite((approval, answer));
            return answer.Task.WaitAsync(cancellationToken);
        }

        public async Task<(WriteApproval Review, TaskCompletionSource<bool> Answer)> Next()
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            limit.CancelAfter(TimeSpan.FromSeconds(15));
            return await _asked.Reader.ReadAsync(limit.Token);
        }
    }

    private sealed class Approves : IWriteApprovalPresenter
    {
        public Task<bool> PresentAsync(WriteApproval approval, CancellationToken cancellationToken) => Task.FromResult(true);
    }
}
