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

/// <summary>Restoring a native batch in place under a loaded assembly, whole and cut short by a quit.</summary>
public sealed class LoadedAssemblyRestoreTests
{
    private const string Session = "loaded-owner";
    private static readonly string[] Leaves = ["first.SLDPRT", "second.SLDPRT"];
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_batch_under_a_loaded_assembly_is_restored_in_place()
    {
        using var folder = new TempFolder();
        var data = new DataRoot(folder.Path);
        var presenter = new QuitWithWriteRunningTests.Asks();
        var earlier = "c_" + JobId.New().Value[2..];
        await using var bridge = await Ready(data, presenter, [], () => SeedBatchEdit(data, earlier));
        await using var owner = await bridge.ConnectAsync(Session);

        var id = await Restore(bridge, owner, presenter, earlier);
        await Finished(bridge, id);

        var record = bridge.Host.Changes.Find(id)!;
        Assert.Equal(("restored", true), (record.Outcome, record.UndoAvailable));
    }

    [Fact]
    public async Task A_restore_a_quit_cut_short_is_taken_up_again_after_restart()
    {
        using var folder = new TempFolder();
        var data = new DataRoot(folder.Path);
        var presenter = new QuitWithWriteRunningTests.Asks();
        var earlier = "c_" + JobId.New().Value[2..];
        string id;
        await using (var bridge = await Ready(data, presenter, ["--fake-hang-write", "acting", "--fake-ignore-cancel"],
            () => SeedBatchEdit(data, earlier)))
        {
            await using var owner = await bridge.ConnectAsync(Session);
            id = await Restore(bridge, owner, presenter, earlier);
            await FakeWorkers.Until(() => File.Exists(Path.Combine(data.BackupsDir, id, "in-place-intent.json")),
                TimeSpan.FromSeconds(15), "the restore's act");

            await bridge.Host.StopAsync().WaitAsync(TimeSpan.FromSeconds(40), Ct);

            var record = bridge.Host.Changes.Find(id)!;
            Assert.Equal(("partial", true), (record.Outcome, record.UndoAvailable));
        }

        await using var next = await Ready(data, presenter, [], seed: null);
        await using var again = await next.ConnectAsync(Session);
        var retry = await Restore(next, again, presenter, id);
        await Finished(next, retry);

        Assert.Equal("restored", next.Host.Changes.Find(retry)!.Outcome);
    }

    // Asks to restore a change and accepts the confirmation; the new change's id.
    private static async Task<string> Restore(BridgeUnderTest bridge, BridgeUnderTest.Client client,
        QuitWithWriteRunningTests.Asks presenter, string changeId)
    {
        var (reply, isError) = await client.CallAsync("sw_undo_change", new { changeId });
        Assert.False(isError, reply.ToJsonString());
        var (review, answer) = await presenter.Next();
        Assert.Equal("Restore", review.Action);
        Assert.True(review.LoadedParts);
        var id = bridge.Host.Changes.SlotStatus!.ChangeId;
        answer.SetResult(true);
        return id;
    }

    private static Task Finished(BridgeUnderTest bridge, string id) => FakeWorkers.Until(
        () => bridge.Host.Changes.Find(id)!.Stage == ChangeStage.Done, TimeSpan.FromSeconds(15), "the restore");

    private static async Task<BridgeUnderTest> Ready(DataRoot data, IWriteApprovalPresenter presenter, string[] args, Action? seed)
    {
        var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            ExistingDataRoot = data,
            BeforeStart = seed is null ? null : _ => seed(),
            WorkerArgs = ["--fake-attached", "4242", "--fake-loaded-restore", .. args],
            InlineWindow = TimeSpan.FromMilliseconds(200),
            KillEnabled = true,
            Supervisor = options => options with { StopJobWait = TimeSpan.FromSeconds(1), ShutdownWait = TimeSpan.FromSeconds(2) },
            WriteApprovalPresenter = presenter,
        });
        await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot() is { State: BridgeState.Ready, Attached: not null },
            TimeSpan.FromSeconds(15), "the fake instance");
        return bridge;
    }

    // A finished, verified edit of two closed parts, as the change history keeps it.
    private static void SeedBatchEdit(DataRoot data, string changeId)
    {
        var changes = new ChangeHistory(data.ChangesDir, TimeProvider.System);
        var instance = new InstanceRef(4242, new DateTimeOffset(2026, 11, 18, 8, 0, 0, TimeSpan.Zero));
        var parts = Leaves.Select((leaf, index) =>
        {
            var state = new WriteFileState(new WriteFileIdentity(1, 2 + (ulong)index, 0), 500, new string('a', 64));
            var path = Path.Combine(@"C:\Work\parts", leaf);
            return new ClosedStepInputs(path, state, @"C:\Work\parts", new WriteFileIdentity(1, 10, 0), leaf, state, null);
        }).ToArray();
        var first = parts[0];
        var plan = new ClosedStepPlan(instance, ClosedPartEdit.BatchCode, first.Source, first.SourceState, first.OutputFolder,
            first.OutputIdentity, first.FileName, first.ExistingOutput, "Default",
            NativeEdit: new ClosedPartEdit("D1@Boss-Extrude1", .022), NativeBatch: parts);
        var approval = new WriteActRequest(changeId, Session, Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan);
        _ = WriteActRequest.Parse(approval.ToPayload()); // a fixture the bridge would refuse must fail here, not at the restore
        Assert.True(changes.TryAdmit(new ChangeOwner(Session, "fixture"), new ChangeInstance(instance.Pid, instance.Start),
            SnippetRequest.Tool, "Edit two closed parts", JsonElement.Parse("{}"), out _, ChangePolicy.Admitted(SafetyMode.Guarded),
            reservedId: changeId));
        changes.Advance(changeId, ChangeStage.Queued, ChangeStage.Preflight);
        changes.Advance(changeId, ChangeStage.Preflight, ChangeStage.Confirming, approval.ToPayload());
        changes.Advance(changeId, ChangeStage.Confirming, ChangeStage.Backup);
        changes.Advance(changeId, ChangeStage.Backup, ChangeStage.Acting);
        changes.Advance(changeId, ChangeStage.Acting, ChangeStage.Verifying);
        changes.Finish(changeId, ChangeStage.Verifying, "ok", undoAvailable: true, ToolResult.Success("Edited two closed parts."));
    }
}
