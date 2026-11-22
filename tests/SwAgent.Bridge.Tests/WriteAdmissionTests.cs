using System.Text.Json.Nodes;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Worker;
using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Bridge.Tests;

public sealed class WriteAdmissionTests
{
    private static BridgeSetup Setup() => new()
    {
        WorkerArgs = ["--fake-attached", "4242"],
        InlineWindow = TimeSpan.FromMilliseconds(200),
        SessionGrace = TimeSpan.FromSeconds(1),
    };

    [Fact]
    public async Task Held_export_preflight_is_visible_refuses_competitors_and_only_owner_can_cancel()
    {
        await using var bridge = await Ready(Setup());
        await using var owner = await bridge.ConnectAsync();
        await using var other = await bridge.ConnectAsync();
        var (admitted, isError) = await owner.CallAsync("sw_run_snippet", Export(slow: true));
        Assert.False(isError);
        Assert.True(admitted["pending"]!.GetValue<bool>());
        var id = admitted["id"]!.GetValue<string>();
        Assert.StartsWith("c_", id);

        var (busy, busyError) = await other.CallAsync("sw_run_snippet", Export(slow: false));
        Assert.True(busyError);
        Assert.Equal("write_busy", Code(busy));
        Assert.Equal(id, busy["busy"]!["changeId"]!.GetValue<string>());
        Assert.NotNull(busy["busy"]!["session"]);
        Assert.NotNull(busy["busy"]!["agent"]);
        Assert.NotNull(busy["busy"]!["since"]);
        var (liveBusy, liveBusyError) = await other.CallAsync("sw_run_snippet", LiveEdit());
        Assert.True(liveBusyError);
        Assert.Equal("write_busy", Code(liveBusy));
        Assert.Equal(id, liveBusy["busy"]!["changeId"]!.GetValue<string>());
        var (status, _) = await other.CallAsync("sw_status");
        Assert.Equal(id, status["writeChange"]!["changeId"]!.GetValue<string>());
        var reason = await bridge.Host.PinAsync(null);
        Assert.Contains(id, reason, StringComparison.Ordinal);

        var (denied, deniedError) = await other.CallAsync("sw_cancel", new { id });
        Assert.True(deniedError);
        Assert.Equal("not_owner", Code(denied));
        var (_, cancelError) = await owner.CallAsync("sw_cancel", new { id });
        Assert.False(cancelError);

        var final = await PollFinal(other, id);
        Assert.Equal("cancelled", Code(final));
        Assert.Equal(id, final["changeId"]!.GetValue<string>());
        Assert.Equal(ChangeStage.Done, bridge.Host.Changes.Find(id)!.Stage);
        Assert.Null(bridge.Host.Changes.Active());
    }

    [Fact]
    public async Task Owner_dropping_the_pipe_cancels_its_preflight_after_grace()
    {
        await using var bridge = await Ready(Setup());
        string id;
        await using (var owner = await bridge.ConnectAsync())
        {
            var (pending, _) = await owner.CallAsync("sw_run_snippet", Export(slow: true));
            id = pending["id"]!.GetValue<string>();
        }

        Assert.NotNull(bridge.Host.Changes.Active());
        await using var other = await bridge.ConnectAsync();
        var final = await PollFinal(other, id);
        Assert.Equal("cancelled", Code(final));
        Assert.Equal(ChangeStage.Done, bridge.Host.Changes.Find(id)!.Stage);
    }

    [Fact]
    public async Task Declared_live_edit_reaches_only_the_worker_ownership_inspection()
    {
        await using var bridge = await Ready(Setup());
        await using var client = await bridge.ConnectAsync();
        var (answer, _) = await client.CallAsync("sw_run_snippet", LiveEdit());
        if (answer["pending"] is not null)
            answer = await PollFinal(client, answer["id"]!.GetValue<string>());

        Assert.Equal("preflight_failed", Code(answer));
        Assert.Contains("Inspected edits-open-document targets: doc:Part1.", answer.ToJsonString(), StringComparison.Ordinal);
        var change = bridge.Host.Changes.Find(answer["changeId"]!.GetValue<string>())!;
        Assert.DoesNotContain(change.Stages, step => step.Stage == ChangeStage.Acting);
        Assert.False(change.UndoAvailable);
        Assert.Null(bridge.Host.Changes.Active());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Raw_Save3_does_not_get_an_act_grant_from_the_live_edit_effect(bool appendToApprovedBody)
    {
        const string target = @"C:\models\active.sldprt";
        const string rawSave = "var other = (ModelDoc2)ctx.Sw.ActiveDoc; int errors = 0, warnings = 0; other.Save3(0, ref errors, ref warnings);";
        var setup = Setup();
        await using var bridge = await Ready(setup with { WorkerArgs = [.. setup.WorkerArgs, "--fake-live-part-edit"] });
        await using var client = await bridge.ConnectAsync();
        var (answer, _) = await client.CallAsync("sw_run_snippet", new
        {
            code = appendToApprovedBody ? LivePartDimensionEdit.Code + " " + rawSave : rawSave,
            purpose = "Refuse an undeclared raw save in an in-memory edit",
            effects = "edits-open-document",
            targets = new[] { target },
            @params = new { dimension = "D1@Boss-Extrude1", metres = 0.022 },
        });
        if (answer["pending"] is not null)
            answer = await PollFinal(client, answer["id"]!.GetValue<string>());

        Assert.Equal("preflight_failed", Code(answer));
        Assert.Contains("Inspected edits-open-document targets", answer.ToJsonString(), StringComparison.Ordinal);
        var change = bridge.Host.Changes.Find(answer["changeId"]!.GetValue<string>())!;
        Assert.Equal([ChangeStage.Queued, ChangeStage.Preflight, ChangeStage.Done], change.Stages.Select(step => step.Stage));
        Assert.Null(change.Approval);
        Assert.False(change.UndoAvailable);
    }

    [Fact]
    public async Task Public_change_replays_the_document_refusal_with_referencing_parent_details()
    {
        const string child = @"C:\models\child.sldprt";
        const string parent = @"C:\models\parent.sldasm";
        const string reason = $"Live write to '{child}' (visible open document) needs a verified backup route that preserves the document's identity, references, save flag, and live edits, plus a restore round trip for distinct live and disk states. Referencing documents outside the declared targets: '{parent}' (save flag set). Their live and disk states must be preserved if a restore would close or reload them.";
        var setup = Setup();
        await using var bridge = await Ready(setup with { WorkerArgs = [.. setup.WorkerArgs, "--fake-document-refusal", reason] });
        await using var client = await bridge.ConnectAsync();
        var (answer, _) = await client.CallAsync("sw_run_snippet", new
        {
            code = "throw new InvalidOperationException();",
            purpose = "Inspect a live document referenced by an open assembly",
            effects = "edits-open-document",
            targets = new[] { child },
        });
        if (answer["pending"] is not null)
            answer = await PollFinal(client, answer["id"]!.GetValue<string>());

        Assert.Equal("preflight_failed", Code(answer));
        Assert.Equal(reason, answer["error"]!["message"]!.GetValue<string>());
        var changeId = answer["changeId"]!.GetValue<string>();
        await using var reader = await bridge.ConnectAsync();
        var replay = await PollFinal(reader, changeId);
        Assert.Equal("preflight_failed", Code(replay));
        Assert.Equal(reason, replay["error"]!["message"]!.GetValue<string>());
        var change = bridge.Host.Changes.Find(changeId)!;
        Assert.DoesNotContain(change.Stages, step => step.Stage == ChangeStage.Acting);
        Assert.False(change.UndoAvailable);
        Assert.Null(bridge.Host.Changes.Active());
    }

    [Fact]
    public async Task Completed_checks_produce_durable_capability_refusal_without_running_snippet()
    {
        await using var bridge = await Ready(Setup());
        await using var client = await bridge.ConnectAsync();
        var (answer, _) = await client.CallAsync("sw_run_snippet", Export(slow: false));
        if (answer["pending"] is not null)
            answer = await PollFinal(client, answer["id"]!.GetValue<string>());
        Assert.Equal("bridge_unavailable", Code(answer));
        Assert.NotNull(answer["preflight"]);
        var saved = bridge.Host.Changes.Find(answer["changeId"]!.GetValue<string>())!;
        Assert.Equal("throw new InvalidOperationException();", saved.Request.GetProperty("original").GetProperty("code").GetString());
        Assert.Equal(4242, saved.Instance.Pid);
        Assert.DoesNotContain(saved.Stages, step => step.Stage == ChangeStage.Acting);
        Assert.False(saved.UndoAvailable);
    }

    private static async Task<BridgeUnderTest> Ready(BridgeSetup setup)
    {
        var bridge = await BridgeUnderTest.StartAsync(setup);
        await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot() is { Attached.Pid: 4242, State: BridgeState.Ready },
            TimeSpan.FromSeconds(10), "the bound fake instance");
        return bridge;
    }

    private static object Export(bool slow) => new
    {
        code = "throw new InvalidOperationException();",
        purpose = "Inspect the declared export scope",
        effects = "writes-new-files",
        targets = Array.Empty<string>(),
        outputFolder = slow ? @"C:\Work\output-slow" : @"C:\Work\output",
    };

    private static readonly string[] LiveTargets = ["doc:Part1"];

    private static object LiveEdit() => new
    {
        code = "throw new InvalidOperationException();",
        purpose = "Inspect a live write target",
        effects = "edits-open-document",
        targets = LiveTargets,
    };

    private static async Task<JsonObject> PollFinal(BridgeUnderTest.Client client, string id)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var (answer, _) = await client.CallAsync("sw_change", new { id, waitSeconds = 1 });
            if (answer["pending"] is null)
                return answer;
        }
        throw new TimeoutException("The write preflight did not finish.");
    }

    private static string Code(JsonObject result) => result["error"]!["code"]!.GetValue<string>();
}
