using System.Text.Json;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Worker;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Safety;
using Xunit;

namespace SwAgent.Bridge.Tests.Jobs;

public sealed class ServiceRestoreRestartTests
{
    private const string Revision = "34.1.1";
    private const string RestoreId = "c_00000000000000000000000002";
    private const string Output = @"C:\Work\export";
    private const string Leaf = "model.step";
    private static readonly InstanceRef Instance = new(4242, new DateTimeOffset(2026, 11, 18, 8, 0, 0, TimeSpan.Zero));
    private static readonly WriteFileIdentity OutputId = new(1, 4, 5);

    [Theory]
    [InlineData("matching")]
    [InlineData("changed path")]
    [InlineData("changed identity")]
    [InlineData("legacy original")]
    [InlineData("legacy restore")]
    [InlineData("different revision")]
    [InlineData("different generation")]
    // A 2026 SP0 service change: before per-major qualification it was restored by the ordinary backup actor. It now uses
    // the typed service profile, so recovery needs its original SolidWorks process.
    [InlineData("sp0 matching")]
    [InlineData("sp0 different generation")]
    public async Task Interrupted_service_restore_recovers_only_when_the_original_approval_agrees(string scenario)
    {
        var revision = scenario == "different revision" || scenario.StartsWith("sp0", StringComparison.Ordinal) ? "34.0.0" : Revision;
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InstallPackage = false,
            WorkerArgs = ["--fake-attached", "4242", "--fake-revision", revision, "--fake-step-recover", "restored"],
            BeforeStart = data => Seed(data, scenario),
        });
        await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot() is
            { State: BridgeState.Ready, Connection.Revision: var connected, Attached.Pid: 4242 } && connected == revision,
            TimeSpan.FromSeconds(10), "the exact worker to attach");
        await using var observer = await bridge.ConnectAsync();

        if (scenario == "legacy restore")
        {
            // A restore whose own approval carries no service provenance recovers through the standard restore route,
            // which 2026 SP1.1 now runs like every 2026 service pack.
            await FakeWorkers.Until(() => bridge.Host.Changes.Find(RestoreId)?.Stage == ChangeStage.Done,
                TimeSpan.FromSeconds(10), "the standard recovery to finish the restore");
            Assert.Equal("restored", bridge.Host.Changes.Find(RestoreId)!.Outcome);
            Assert.Single(bridge.Log.Lines, IsRecoveryDispatch);
        }
        else if (scenario is "matching" or "sp0 matching")
        {
            await FakeWorkers.Until(() => bridge.Host.Changes.Find(RestoreId)?.Stage == ChangeStage.Done,
                TimeSpan.FromSeconds(10), "the recovery worker to finish the derived restore");
            var (final, _) = await observer.CallAsync("sw_change", new { id = RestoreId });
            Assert.Equal("restored", final["outcome"]?.GetValue<string>());
            var recovered = bridge.Host.Changes.Find(RestoreId)!;
            Assert.Contains(recovered.Stages, step => step.Stage == ChangeStage.RestorePending);
            Assert.Equal(ChangeStage.Done, recovered.Stage);
            Assert.False(recovered.UndoAvailable);
            Assert.Null(final["undo"]);
            Assert.Single(bridge.Log.Lines, IsRecoveryDispatch);
        }
        else
        {
            var (pending, _) = await observer.CallAsync("sw_change", new { id = RestoreId, waitSeconds = 1 });
            Assert.Equal("needs_recovery", pending["stage"]?.GetValue<string>());
            Assert.Equal(ChangeStage.NeedsRecovery, bridge.Host.Changes.Find(RestoreId)!.Stage);
            Assert.DoesNotContain(bridge.Log.Lines, IsRecoveryDispatch);
        }

        static bool IsRecoveryDispatch(string line) =>
            line.StartsWith("job.queued ", StringComparison.Ordinal) &&
            line.Contains(" " + WriteRecoveryRequest.Tool + " ", StringComparison.Ordinal);
    }

    [Fact]
    public async Task Different_attached_generation_releases_recovery_only_after_the_original_is_provably_gone()
    {
        var originalLookup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var originalExited = 0;
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InstallPackage = false,
            WorkerArgs = ["--fake-attached", "4242", "--fake-revision", Revision, "--fake-step-recover", "restored"],
            BeforeStart = data => Seed(data, "different generation"),
            IsRunning = (pid, started) =>
            {
                if (pid != Instance.Pid || started != Instance.Start.AddDays(-1))
                    return true;
                originalLookup.TrySetResult();
                return Volatile.Read(ref originalExited) == 1 ? false : null;
            },
        });
        var cancel = TestContext.Current.CancellationToken;
        await originalLookup.Task.WaitAsync(TimeSpan.FromSeconds(10), cancel);
        Assert.Equal(ChangeStage.NeedsRecovery, bridge.Host.Changes.Find(RestoreId)!.Stage);
        Assert.NotNull(bridge.Host.Changes.SlotStatus);

        Volatile.Write(ref originalExited, 1);
        await FakeWorkers.Until(() => bridge.Host.Changes.Find(RestoreId)?.Stage == ChangeStage.Done,
            TimeSpan.FromSeconds(15), "the unavailable original generation to be recorded");
        await using var observer = await bridge.ConnectAsync();
        var (final, _) = await observer.CallAsync("sw_change", new { id = RestoreId });
        Assert.Equal("partial", final["outcome"]?.GetValue<string>());
        Assert.Equal("sw_lost", final["error"]?["code"]?.GetValue<string>());
        Assert.Equal("conflict", final["recovery"]?["stage"]?.GetValue<string>());
        Assert.Equal(Path.Combine(Output, Leaf), final["recovery"]?["destination"]?.GetValue<string>());
        Assert.Null(bridge.Host.Changes.SlotStatus);
        Assert.Null(final["undo"]);
        Assert.DoesNotContain(bridge.Log.Lines, line => line.StartsWith("job.queued ", StringComparison.Ordinal) &&
            line.Contains(" " + WriteRecoveryRequest.Tool + " ", StringComparison.Ordinal));
    }

    private static void Seed(DataRoot root, string scenario)
    {
        var instance = scenario is "different generation" or "sp0 different generation"
            ? Instance with { Start = Instance.Start.AddDays(-1) } : Instance;
        var process = new ChangeInstance(instance.Pid, instance.Start);
        var changes = new ChangeHistory(root.ChangesDir, TimeProvider.System);
        var serviceJob = JobId.Parse("j_00000000000000000000000001");
        var sourceId = "c_" + serviceJob.Value[2..];
        var proof = new ServiceOpenStepProvenance(serviceJob, scenario.StartsWith("sp0", StringComparison.Ordinal) ? "34.0.0" : Revision);
        var sourceOwner = new ChangeOwner("service:" + serviceJob.Value, "Sim",
            new ServiceJobAttribution("Sim", null, "study", serviceJob.Value), serviceJob);
        var priorOutput = new WriteFileState(new(1, 8, 9), 100, new string('c', 64));
        var archived = priorOutput with { Identity = new(1, 12, 13) };
        var published = new WriteFileState(new(1, 10, 11), 140, new string('d', 64));
        var originalPlan = new ClosedStepPlan(instance, ClosedStepPlan.SupportedCode, @"C:\Work\source.sldprt",
            new(new(1, 2, 3), 100, new string('a', 64)),
            scenario == "changed path" ? @"C:\Work\different-output" : Output,
            scenario == "changed identity" ? new WriteFileIdentity(1, 6, 7) : OutputId,
            Leaf, priorOutput, "Default", OutputTree: [TreeEntry(priorOutput)], LiveSourceToken: new string('b', 64),
            ServiceOpenStep: scenario == "legacy original" ? null : proof);
        var rootApproval = new WriteActRequest(sourceId, sourceOwner.SessionId, Guid.NewGuid().ToString("N"),
            originalPlan.ComputeHash(), originalPlan);
        Assert.True(changes.TryAdmit(sourceOwner, process, SnippetRequest.Tool, "Original service export",
            JsonElement.Parse("{}"), out _, ChangePolicy.Admitted(SafetyMode.Guarded), reservedId: sourceId));
        StartAct(changes, sourceId, rootApproval.ToPayload());
        changes.Advance(sourceId, ChangeStage.Acting, ChangeStage.Verifying);
        changes.Finish(sourceId, ChangeStage.Verifying, "ok", undoAvailable: true, ToolResult.Success("Verified original export."));

        var restoreOwner = new ChangeOwner("agent", "agent");
        var restorePlan = new StepRestorePlan(instance, sourceId, Output, OutputId, Leaf,
            Current: published, Archived: archived, OutputTree: [TreeEntry(published)], ServiceOpenStep: scenario == "legacy restore" ? null : proof);
        var restore = new WriteRestoreRequest(RestoreId, restoreOwner.SessionId, Guid.NewGuid().ToString("N"),
            restorePlan.ComputeHash(), restorePlan);
        Assert.True(changes.TryAdmit(restoreOwner, process, WriteAdmission.UndoTool, "Interrupted derived restore",
            JsonElement.Parse("{}"), out _, ChangePolicy.Admitted(SafetyMode.Guarded), reservedId: RestoreId));
        StartAct(changes, RestoreId, restore.ToPayload());
    }

    private static WriteOutputEntry TreeEntry(WriteFileState state) =>
        new(Leaf, state.Identity, false, state.Length, Instance.Start.UtcDateTime, state.Sha256);

    private static void StartAct(ChangeHistory changes, string id, JsonElement approval)
    {
        changes.Advance(id, ChangeStage.Queued, ChangeStage.Preflight);
        changes.Advance(id, ChangeStage.Preflight, ChangeStage.Confirming, approval);
        changes.Advance(id, ChangeStage.Confirming, ChangeStage.Backup);
        changes.Advance(id, ChangeStage.Backup, ChangeStage.Acting);
    }
}
