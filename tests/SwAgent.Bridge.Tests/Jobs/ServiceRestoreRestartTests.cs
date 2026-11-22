using System.Text.Json;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Worker;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using Xunit;

namespace SwAgent.Bridge.Tests.Jobs;

public sealed class ServiceRestoreRestartTests
{
    private const string Revision = "34.1.1";
    private const string RestoreId = "c_00000000000000000000000002";
    private const string Output = @"C:\Work\export";
    private const string Leaf = "model.step";
    private static readonly InstanceRef Instance = new(4242, new DateTimeOffset(2026, 11, 18, 8, 0, 0, TimeSpan.Zero));
    private static readonly ChangeInstance Process = new(Instance.Pid, Instance.Start);
    private static readonly WriteFileIdentity OutputId = new(1, 4, 5);
#if EXPECT_SP11_RECOVERY
    private static bool ExpectProbeRecovery => true;
#else
    private static bool ExpectProbeRecovery => false;
#endif

    [Theory]
    [InlineData("matching")]
    [InlineData("changed path")]
    [InlineData("changed identity")]
    public async Task Interrupted_service_restore_recovers_only_when_the_original_approval_agrees(string originalOutput)
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InstallPackage = false,
            WorkerArgs = ["--fake-attached", "4242", "--fake-revision", Revision, "--fake-step-recover", "restored"],
            OpenStepProbeTarget = Instance,
            BeforeStart = data => Seed(data, originalOutput),
        });
        await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot() is
            { State: BridgeState.Ready, Connection.Revision: Revision, Attached.Pid: 4242 },
            TimeSpan.FromSeconds(10), "the exact worker to attach");
        await using var observer = await bridge.ConnectAsync();

        if (ExpectProbeRecovery && originalOutput == "matching")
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

    private static void Seed(DataRoot root, string originalOutput)
    {
        var changes = new ChangeHistory(root.ChangesDir, TimeProvider.System);
        var serviceJob = JobId.Parse("j_00000000000000000000000001");
        var sourceId = "c_" + serviceJob.Value[2..];
        var proof = new ServiceOpenStepProvenance(serviceJob, Revision);
        var sourceOwner = new ChangeOwner("service:" + serviceJob.Value, "Sim",
            new ServiceJobAttribution("Sim", null, "study", serviceJob.Value), serviceJob);
        var priorOutput = new WriteFileState(new(1, 8, 9), 100, new string('c', 64));
        var archived = priorOutput with { Identity = new(1, 12, 13) };
        var published = new WriteFileState(new(1, 10, 11), 140, new string('d', 64));
        var originalPlan = new ClosedStepPlan(Instance, ClosedStepPlan.SupportedCode, @"C:\Work\source.sldprt",
            new(new(1, 2, 3), 100, new string('a', 64)),
            originalOutput == "changed path" ? @"C:\Work\different-output" : Output,
            originalOutput == "changed identity" ? new WriteFileIdentity(1, 6, 7) : OutputId,
            Leaf, priorOutput, "Default", OutputTree: [TreeEntry(priorOutput)], LiveSourceToken: new string('b', 64),
            ServiceOpenStep: proof);
        var rootApproval = new WriteActRequest(sourceId, sourceOwner.SessionId, Guid.NewGuid().ToString("N"),
            originalPlan.ComputeHash(), originalPlan);
        Assert.True(changes.TryAdmit(sourceOwner, Process, SnippetRequest.Tool, "Original service export",
            JsonElement.Parse("{}"), out _, reservedId: sourceId));
        StartAct(changes, sourceId, rootApproval.ToPayload());
        changes.Advance(sourceId, ChangeStage.Acting, ChangeStage.Verifying);
        changes.Finish(sourceId, ChangeStage.Verifying, "ok", undoAvailable: true, ToolResult.Success("Verified original export."));

        var restoreOwner = new ChangeOwner("agent", "agent");
        var restorePlan = new StepRestorePlan(Instance, sourceId, Output, OutputId, Leaf,
            Current: published, Archived: archived, OutputTree: [TreeEntry(published)], ServiceOpenStep: proof);
        var restore = new WriteRestoreRequest(RestoreId, restoreOwner.SessionId, Guid.NewGuid().ToString("N"),
            restorePlan.ComputeHash(), restorePlan);
        Assert.True(changes.TryAdmit(restoreOwner, Process, WriteAdmission.UndoTool, "Interrupted derived restore",
            JsonElement.Parse("{}"), out _, reservedId: RestoreId));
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
