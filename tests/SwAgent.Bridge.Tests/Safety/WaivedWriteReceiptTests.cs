using System.Text.Json;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Safety;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Tray;
using SwAgent.Core.Safety;
using Xunit;
using static SwAgent.Bridge.Tests.SafetyRefusalTests;

namespace SwAgent.Bridge.Tests.Safety;

/// <summary>
/// SPEC/11 §6.5 and §6.6 through the real bridge with a fake worker: the receipt of a live edit kept at an unverified copy and of a
/// first save at reduced verification; a disk restore refused while the part is open; and a waived cleanup that still asks in Auto
/// when it could discard work SW-Agent cannot attribute, refuses an artifact of another session's change, and refuses in Ask.
/// </summary>
public sealed class WaivedWriteReceiptTests
{
    private static readonly string[] Untitled = ["doc:Part1"];
    private static readonly string[] Plate = [@"C:\Work\plate.SLDPRT"];

    private static object LiveEdit(string key) => new
    {
        code = "ctx.SetResult(1);", purpose = "Edit a dirty part whose checkpoint cannot be taken.", effects = "edits-open-document",
        targets = Untitled, writeContract = "agent-v1", recoveryPolicy = "agent-managed", requestKey = key,
    };

    [Fact]
    public async Task A_live_edit_at_unverified_copy_is_accepted_with_its_copy_and_record()
    {
        await using var bridge = await Ready(AgentSetup("unverified-copy-edit", SafetyMode.Auto));
        await using var client = await bridge.ConnectAsync();
        var edit = await Final(client, await client.CallAsync("sw_run_snippet", LiveEdit("unverified")));

        Assert.True(edit["ok"]!.GetValue<bool>(), edit.ToJsonString());
        Assert.Equal(RecoveryLevels.UnverifiedCopy, edit["policy"]!["recoveryLevel"]!.GetValue<string>());
        Assert.Equal(RecoveryLevels.UnverifiedCopy, edit["recoveryGuarantee"]!.GetValue<string>());
        Assert.NotNull(edit["unverifiedCopy"]);
        Assert.NotEqual("backup", edit["undo"]?.GetValue<string>());
    }

    [Fact]
    public async Task An_unverified_copy_without_its_record_is_not_accepted()
    {
        await using var bridge = await Ready(AgentSetup("unverified-copy-no-record", SafetyMode.Auto));
        await using var client = await bridge.ConnectAsync();
        var edit = await Final(client, await client.CallAsync("sw_run_snippet", LiveEdit("no-record")));
        Assert.Equal("verify_incomplete", Code(edit));
    }

    [Fact]
    public async Task A_single_first_save_at_reduced_verification_names_what_it_skipped()
    {
        await using var bridge = await Ready(AgentSetup("first-save-reduced", SafetyMode.Auto));
        await using var client = await bridge.ConnectAsync();
        var saved = await Final(client, await client.CallAsync("sw_run_snippet", new
        {
            code = "ctx.SetResult(42);", purpose = "Save a gear whose splines the checkpoint cannot verify.", effects = "writes-new-files",
            targets = Untitled, outputFolder = @"C:\Work", @params = new { fileName = "gear.SLDPRT", overwrite = false },
            writeContract = "agent-v1", recoveryPolicy = "agent-managed", activeConfiguration = "Default",
        }));

        Assert.True(saved["ok"]!.GetValue<bool>(), saved.ToJsonString());
        Assert.Equal(RecoveryLevels.UnverifiedCopy, saved["policy"]!["recoveryLevel"]!.GetValue<string>());
        Assert.Equal(RecoveryLevels.VerificationReduced, saved["policy"]!["verificationLevel"]!.GetValue<string>());
        Assert.Equal(SafetyRules.BackupCheckpointUnverifiableGeometry, Assert.Single(saved["policy"]!["waivers"]!.AsArray())!["ruleId"]!.GetValue<string>());
        Assert.True(saved["verification"]!["bodyCountAndSolidMatched"]!.GetValue<bool>());
        Assert.Equal(3, saved["verification"]!["skippedComparisons"]!.AsArray().Count);
    }

    [Fact]
    public async Task A_disk_restore_while_the_part_is_open_refuses_with_a_scope_rule_and_a_next_step()
    {
        await using var bridge = await Ready(AgentSetup("disk-backup-edit-open", SafetyMode.Auto));
        await using var client = await bridge.ConnectAsync();
        var edit = await Final(client, await client.CallAsync("sw_run_snippet", new
        {
            code = "ctx.SetResult(1);", purpose = "Edit a part whose checkpoint cannot be taken.", effects = "edits-open-document",
            targets = Plate, writeContract = "agent-v1", recoveryPolicy = "agent-managed", requestKey = "open-restore",
        }));
        Assert.True(edit["ok"]!.GetValue<bool>(), edit.ToJsonString());

        var undo = await Final(client, await client.CallAsync("sw_undo_change", new { changeId = edit["changeId"]!.GetValue<string>() }));
        Assert.Equal("preflight_failed", Code(undo));
        Assert.Equal(SafetyRules.ScopeRestoreTargetOpen, undo["error"]!["ruleId"]!.GetValue<string>());
        Assert.False(undo["error"]!["overridable"]!.GetValue<bool>());
        Assert.Contains("Next step", undo["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.NotEqual(true, undo["actDispatched"]?.GetValue<bool>());
    }

    // Two finished creation changes on the attached SolidWorks, owned by the given sessions, and the origins file the fake reads.
    private static (string[] Artifacts, string Origins) Origins(BridgeUnderTest bridge, params string[] owners)
    {
        var attached = bridge.Host.Supervisor.Snapshot().Attached!;
        var history = bridge.Host.Changes;
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var owner in owners)
        {
            Assert.True(history.TryAdmit(new ChangeOwner(owner, "test"), new ChangeInstance(attached.Pid, attached.Start), "sw_run_snippet",
                "Created part", JsonSerializer.SerializeToElement(new { }), out var origin, ChangePolicy.Admitted(SafetyMode.Auto)));
            history.Advance(origin.Id, ChangeStage.Queued, ChangeStage.Preflight);
            history.Advance(origin.Id, ChangeStage.Preflight, ChangeStage.Backup);
            history.Advance(origin.Id, ChangeStage.Backup, ChangeStage.Acting);
            history.Advance(origin.Id, ChangeStage.Acting, ChangeStage.Verifying);
            history.Finish(origin.Id, ChangeStage.Verifying, "success", false, ToolResult.Success("Created part."));
            map["artifact:" + Guid.NewGuid().ToString("N")] = origin.Id;
        }
        var path = Path.Combine(Path.GetTempPath(), "swagent-origins-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(map));
        return ([.. map.Keys], path);
    }

    private static async Task<(BridgeUnderTest Bridge, BridgeUnderTest.Client Client, string[] Artifacts, string Origins)> Cleanup(
        SafetyMode mode, IWriteApprovalPresenter presenter, bool foreignSecond = false)
    {
        var session = Guid.NewGuid().ToString();
        var origins = Path.Combine(Path.GetTempPath(), "swagent-origins-" + Guid.NewGuid().ToString("N") + ".json");
        var setup = AgentSetup("waived-cleanup-risk", mode);
        var bridge = await Ready(setup with
        {
            WorkerArgs = [.. setup.WorkerArgs, "--fake-agent-cleanup-origins", origins],
            WriteApprovalPresenter = presenter,
        });
        var (artifacts, written) = Origins(bridge, session, foreignSecond ? Guid.NewGuid().ToString() : session);
        File.Move(written, origins);
        var client = await bridge.ConnectAsync(session);
        return (bridge, client, artifacts, origins);
    }

    [Fact]
    public async Task Auto_still_asks_before_a_waived_cleanup_discards_work_SW_Agent_cannot_attribute()
    {
        var presenter = new RecordingApproval(approve: false);
        var (bridge, client, artifacts, origins) = await Cleanup(SafetyMode.Auto, presenter);
        using var removeOrigins = new DeleteOnDispose(origins);
        await using (bridge)
        await using (client)
        {
            var result = await Final(client, await client.CallAsync("sw_cleanup_change", new { artifactRefs = artifacts }));

            Assert.Equal("not_confirmed", Code(result));
            Assert.Equal(SafetyRules.FloorAskDiscardUnsaved, result["error"]!["ruleId"]!.GetValue<string>());
            var review = Assert.Single(presenter.Reviews);
            Assert.Contains(review.Paths, path => path.Role.Contains("unsaved work at risk", StringComparison.Ordinal));
            Assert.Contains("no SW-Agent job made", review.Purpose, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_cleanup_across_changes_refuses_an_artifact_of_another_sessions_change()
    {
        var presenter = new RecordingApproval(approve: true);
        var (bridge, client, artifacts, origins) = await Cleanup(SafetyMode.Auto, presenter, foreignSecond: true);
        using var removeOrigins = new DeleteOnDispose(origins);
        await using (bridge)
        await using (client)
        {
            var result = await Final(client, await client.CallAsync("sw_cleanup_change", new { artifactRefs = artifacts }));

            Assert.Equal("preflight_failed", Code(result));
            Assert.Equal(SafetyRules.FloorCloseUnowned, result["error"]!["ruleId"]!.GetValue<string>());
            Assert.Empty(presenter.Reviews);
        }
    }

    [Fact]
    public async Task Ask_reviews_a_waived_cleanup_once_and_Allow_once_lets_it_proceed()
    {
        var reviews = new FakeReviews();
        var (bridge, client, artifacts, origins) = await Cleanup(SafetyMode.Ask, reviews);
        using var removeOrigins = new DeleteOnDispose(origins);
        await using (bridge)
        await using (client)
        {
            var result = await Final(client, await client.CallAsync("sw_cleanup_change", new { artifactRefs = artifacts }));

            var review = Assert.Single(reviews.Reviews);
            Assert.Equal(SafetyRules.ProofCleanupUnproven, Assert.Single(review.Waivers).RuleId);
            Assert.Equal((OverrideReviewKind.Write, (string?)null), (review.Kind, review.Code));
            // One window: the write review, with the unsaved work at risk and both documents, is inside the override review.
            Assert.Empty(reviews.Approvals);
            var write = Assert.IsType<WriteApproval>(review.Write);
            Assert.Contains(write.Paths, path => path.Role.Contains("unsaved work at risk", StringComparison.Ordinal));
            Assert.Equal("Close 2 documents", WriteApprovalWindow.Question(write));
            Assert.Contains(review.Targets, target => target.EndsWith("doc:Part1", StringComparison.Ordinal));
            Assert.Contains(review.Targets, target => target.EndsWith("doc:Part2", StringComparison.Ordinal));
            // The plan keeps unverified copies of the waived documents, and Ask does not say the checks are skipped under Auto.
            Assert.StartsWith("Unverified copies:", review.RecoveryLevel, StringComparison.Ordinal);
            Assert.DoesNotContain("under Auto", review.Purpose, StringComparison.Ordinal);
            // Allowed, the change goes on to its backup and act. This fake worker has no close act for the plan, so the bridge
            // rejects its act evidence: the result must be that rejection, not an earlier stop.
            Assert.Equal("verify_incomplete", Code(result));
            var record = bridge.Host.Changes.Find(result["changeId"]!.GetValue<string>())!;
            Assert.Contains(record.Stages, step => step.Stage == ChangeStage.Backup);
            var policy = result["policy"]!;
            Assert.Equal(("ask", ChangePolicy.ConsentUser), (policy["mode"]!.GetValue<string>(), policy["consent"]!.GetValue<string>()));
            var waiver = Assert.Single(policy["waivers"]!.AsArray())!;
            Assert.Equal((SafetyRules.ProofCleanupUnproven, ChangeWaiver.DecisionAsked),
                (waiver["ruleId"]!.GetValue<string>(), waiver["decision"]!.GetValue<string>()));
        }
    }

    [Fact]
    public async Task A_session_allowance_answers_a_waived_cleanup_but_its_write_confirmation_still_asks()
    {
        var reviews = new FakeReviews { Answer = OverrideAnswer.AllowForSession };
        var (bridge, client, artifacts, origins) = await Cleanup(SafetyMode.Ask, reviews);
        using var removeOrigins = new DeleteOnDispose(origins);
        await using (bridge)
        await using (client)
        {
            var first = await Final(client, await client.CallAsync("sw_cleanup_change", new { artifactRefs = artifacts }));
            Assert.Equal("verify_incomplete", Code(first));
            Assert.Single(reviews.Reviews);
            Assert.Equal([SafetyRules.ProofCleanupUnproven], Assert.Single(bridge.Host.Allowances.Current()).RuleIds);

            var second = await Final(client, await client.CallAsync("sw_cleanup_change", new { artifactRefs = artifacts }));

            // No second review: the allowance answers the waiver. Closing work SW-Agent cannot attribute still asks (SPEC/11 §3).
            Assert.Single(reviews.Reviews);
            var confirmation = Assert.Single(reviews.Approvals);
            Assert.Contains("session allowance", confirmation.Purpose, StringComparison.Ordinal);
            Assert.DoesNotContain("under Auto", confirmation.Purpose, StringComparison.Ordinal);
            Assert.Equal("verify_incomplete", Code(second));
            var policy = second["policy"]!;
            Assert.Equal(ChangePolicy.ConsentUser, policy["consent"]!.GetValue<string>());
            var waiver = Assert.Single(policy["waivers"]!.AsArray())!;
            Assert.Equal((SafetyRules.ProofCleanupUnproven, ChangeWaiver.DecisionAllowance),
                (waiver["ruleId"]!.GetValue<string>(), waiver["decision"]!.GetValue<string>()));
        }
    }

    [Fact]
    public async Task Ask_declining_a_waived_cleanup_closes_nothing()
    {
        var reviews = new FakeReviews { Answer = OverrideAnswer.Declined };
        var (bridge, client, artifacts, origins) = await Cleanup(SafetyMode.Ask, reviews);
        using var removeOrigins = new DeleteOnDispose(origins);
        await using (bridge)
        await using (client)
        {
            var result = await Final(client, await client.CallAsync("sw_cleanup_change", new { artifactRefs = artifacts }));

            Assert.Equal("not_confirmed", Code(result));
            Assert.Equal(SafetyRules.ProofCleanupUnproven, Assert.Single(Assert.Single(reviews.Reviews).Waivers).RuleId);
            var record = bridge.Host.Changes.Find(result["changeId"]!.GetValue<string>())!;
            Assert.DoesNotContain(record.Stages, step => step.Stage == ChangeStage.Acting);
        }
    }

    // Deletes the fake worker's origins file once the bridge and its worker are gone.
    private sealed class DeleteOnDispose(string path) : IDisposable
    {
        public void Dispose() => File.Delete(path);
    }

    private sealed class RecordingApproval(bool approve) : IWriteApprovalPresenter
    {
        private readonly List<WriteApproval> _reviews = [];

        public IReadOnlyList<WriteApproval> Reviews { get { lock (_reviews) return [.. _reviews]; } }

        public Task<bool> PresentAsync(WriteApproval approval, CancellationToken cancellationToken)
        {
            lock (_reviews)
                _reviews.Add(approval);
            return Task.FromResult(approve);
        }
    }
}
