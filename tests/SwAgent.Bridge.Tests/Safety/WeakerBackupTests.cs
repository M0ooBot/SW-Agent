using System.Text.Json.Nodes;
using SwAgent.Core.Safety;
using Xunit;
using static SwAgent.Bridge.Tests.SafetyRefusalTests;

namespace SwAgent.Bridge.Tests.Safety;

/// <summary>
/// SPEC/11 §6.5 through the real bridge with a fake worker: a live edit whose checkpoint precondition was waived keeps only the
/// saved file's backup. The bridge accepts the level the plan declared and only its receipt shape, records it on the change, and
/// offers an undo that restores the saved file while the part is closed. A weaker level without a waived backup rule is refused.
/// </summary>
public sealed class WeakerBackupTests
{
    private const string Plate = @"C:\Work\plate.SLDPRT";

    private static object DiskBackupEdit(string key) => new
    {
        code = "ctx.SetResult(1);",
        purpose = "Edit a part whose checkpoint cannot be taken.",
        effects = "edits-open-document",
        targets = new[] { Plate },
        writeContract = "agent-v1",
        recoveryPolicy = "agent-managed",
        requestKey = key,
    };

    [Fact]
    public async Task A_live_edit_at_disk_backup_records_its_level_and_its_undo_restores_the_saved_file()
    {
        await using var bridge = await Ready(AgentSetup("disk-backup-edit", SafetyMode.Auto));
        await using var client = await bridge.ConnectAsync();
        var edit = await Final(client, await client.CallAsync("sw_run_snippet", DiskBackupEdit("disk-backup")));

        Assert.True(edit["ok"]!.GetValue<bool>(), edit.ToJsonString());
        Assert.Equal(RecoveryLevels.DiskBackup, edit["policy"]!["recoveryLevel"]!.GetValue<string>());
        Assert.Equal(RecoveryLevels.VerificationFull, edit["policy"]!["verificationLevel"]!.GetValue<string>());
        Assert.Equal(SafetyRules.BackupCheckpointPreconditions, Assert.Single(edit["policy"]!["waivers"]!.AsArray())!["ruleId"]!.GetValue<string>());
        Assert.Equal("backup", edit["undo"]!.GetValue<string>());

        var undo = await Final(client, await client.CallAsync("sw_undo_change", new { changeId = edit["changeId"]!.GetValue<string>() }));
        Assert.True(undo["ok"]!.GetValue<bool>(), undo.ToJsonString());
        Assert.Equal("restored", undo["outcome"]!.GetValue<string>());
        Assert.Equal("disk-backup-restore", undo["route"]!.GetValue<string>());
        Assert.Equal(Plate, undo["restored"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_disk_backup_receipt_that_claims_a_checkpoint_is_not_accepted()
    {
        await using var bridge = await Ready(AgentSetup("disk-backup-edit-checkpoint", SafetyMode.Auto));
        await using var client = await bridge.ConnectAsync();
        var edit = await Final(client, await client.CallAsync("sw_run_snippet", DiskBackupEdit("claims-checkpoint")));

        Assert.Equal("verify_incomplete", Code(edit));
        Assert.NotEqual("backup", edit["undo"]?.GetValue<string>());
    }

    [Fact]
    public async Task A_weaker_level_without_a_waived_backup_rule_is_refused_as_plan_binding()
    {
        await using var bridge = await Ready(AgentSetup("weaker-without-waiver", SafetyMode.Auto));
        await using var client = await bridge.ConnectAsync();
        var edit = await Final(client, await client.CallAsync("sw_run_snippet", DiskBackupEdit("no-waiver")));

        Assert.Equal("preflight_failed", Code(edit));
        Assert.Equal(SafetyRules.PlumbingPlanBinding, edit["error"]!["ruleId"]!.GetValue<string>());
        Assert.False(edit["actDispatched"]!.GetValue<bool>());
    }
}
