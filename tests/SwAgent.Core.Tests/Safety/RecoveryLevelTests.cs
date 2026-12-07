using System.Text.Json.Nodes;
using SwAgent.Core.Ipc;
using SwAgent.Core.Safety;
using Xunit;

namespace SwAgent.Core.Tests.Safety;

/// <summary>
/// SPEC/11 §6.5 and §6.6 on the wire: a weaker recovery level is valid only on a route that allows it and with a waived backup rule;
/// reduced verification names what it skipped; a Guarded plan declares nothing; and a cleanup across changes covers each artifact
/// under its own change, with dispositions for the artifacts whose proof was waived.
/// </summary>
public sealed class RecoveryLevelTests
{
    private const string ChangeId = "c_00000000000000000000000001";
    private const string OtherChange = "c_00000000000000000000000002";
    private static readonly InstanceRef Instance = new(123, DateTimeOffset.UnixEpoch);
    private static readonly string[] Waivable = ["backup", "proof", "scope"];
    private static readonly SafetyWaiver Preconditions = new(SafetyRules.BackupCheckpointPreconditions, [@"C:\parts\plate.SLDPRT"], "Not visible.");
    private static readonly SafetyWaiver Hidden = new(SafetyRules.ScopeLiveTargetHidden, [@"C:\parts\plate.SLDPRT"], "Loaded hidden.");

    private static AgentWriteRequest Request(string effect = "edits-open-document", string[]? waivable = null) => new(Instance,
        "ctx.SetResult(1);", effect, [@"C:\parts\plate.SLDPRT"], null, new JsonObject(), null, null, "agent-managed", "Edit", "generation",
        Waivable: waivable);

    private static AgentWritePlan Live(string route, string? source, SafetyWaiver[]? waivers, string? level, string? verification = null,
        string[]? skipped = null) =>
        new(Request(waivable: Waivable), route, "34.1.1", false, level ?? AgentWritePlan.CheckedCopyGuarantee, source, null, null, new JsonObject(),
            waivers, level, verification, skipped);

    [Fact]
    public void A_plan_without_a_level_keeps_the_verified_checkpoint_and_serializes_as_before()
    {
        var plan = new AgentWritePlan(Request(), AgentWritePlan.LiveEdit, "34.1.1", false, "manual-checked-copy", @"C:\parts\plate.SLDPRT",
            null, null, new JsonObject());
        Assert.True(plan.HasValidRecovery());
        Assert.Equal(RecoveryLevels.VerifiedCheckpoint, plan.EffectiveRecoveryLevel);
        Assert.False(plan.VerificationReduced);
        var json = plan.ToJson().AsObject();
        Assert.False(json.ContainsKey("recoveryLevel") || json.ContainsKey("verificationLevel") || json.ContainsKey("skippedComparisons"));
    }

    [Theory]
    [InlineData(AgentWritePlan.LiveEdit, true, RecoveryLevels.DiskBackup, true)]
    [InlineData(AgentWritePlan.LiveEdit, true, RecoveryLevels.UnverifiedCopy, true)]
    [InlineData(AgentWritePlan.LiveEdit, false, RecoveryLevels.None, true)]
    [InlineData(AgentWritePlan.LiveEdit, false, RecoveryLevels.DiskBackup, false)]
    [InlineData(AgentWritePlan.LiveEdit, true, RecoveryLevels.None, false)]
    [InlineData(AgentWritePlan.LiveEdit, true, RecoveryLevels.VerifiedCheckpoint, false)]
    [InlineData(AgentWritePlan.LiveEdit, true, RecoveryLevels.DeleteOutputs, false)]
    [InlineData(AgentWritePlan.LiveSave, true, RecoveryLevels.DiskBackup, true)]
    [InlineData(AgentWritePlan.LiveSave, true, RecoveryLevels.UnverifiedCopy, false)]
    [InlineData(AgentWritePlan.ClosedEdit, true, RecoveryLevels.DiskBackup, false)]
    [InlineData(AgentWritePlan.Export, true, RecoveryLevels.DiskBackup, false)]
    public void Each_route_allows_only_its_levels(string route, bool saved, string level, bool valid) =>
        Assert.Equal(valid, Live(route, saved ? @"C:\parts\plate.SLDPRT" : null, [Preconditions], level).HasValidRecovery());

    [Fact]
    public void A_weaker_level_is_the_plans_stated_guarantee()
    {
        var plan = Live(AgentWritePlan.LiveEdit, @"C:\parts\plate.SLDPRT", [Preconditions], RecoveryLevels.DiskBackup);
        Assert.Equal(RecoveryLevels.DiskBackup, plan.LiveRecoveryGuarantee);
        // A plan that keeps only a disk backup cannot claim a checked copy.
        Assert.False((plan with { RecoveryGuarantee = AgentWritePlan.CheckedCopyGuarantee }).HasValidRecovery());
        Assert.Equal(RecoveryLevels.VerifiedCheckpoint, RecoveryLevels.FromGuarantee("backup-restore"));
        Assert.Equal(RecoveryLevels.VerifiedCheckpoint, RecoveryLevels.FromGuarantee(AgentWritePlan.CheckedCopyGuarantee));
        Assert.Equal(RecoveryLevels.UnverifiedCopy, RecoveryLevels.FromGuarantee("manual-recovery-from-unverified-copy"));
        Assert.Equal(RecoveryLevels.None, RecoveryLevels.FromGuarantee("none"));
        Assert.Null(RecoveryLevels.FromGuarantee(null));
    }

    [Fact]
    public void A_weaker_level_needs_a_waived_backup_rule()
    {
        Assert.False(Live(AgentWritePlan.LiveEdit, @"C:\parts\plate.SLDPRT", null, RecoveryLevels.DiskBackup).HasValidRecovery());
        Assert.False(Live(AgentWritePlan.LiveEdit, @"C:\parts\plate.SLDPRT", [Hidden], RecoveryLevels.DiskBackup).HasValidRecovery());
        Assert.True(Live(AgentWritePlan.LiveEdit, @"C:\parts\plate.SLDPRT", [Hidden, Preconditions], RecoveryLevels.DiskBackup).HasValidRecovery());
    }

    [Fact]
    public void Reduced_verification_belongs_to_first_saves_and_names_what_it_skipped()
    {
        string[] skipped = ["copySketchContent"];
        Assert.True(Live(AgentWritePlan.FirstSave, null, [Preconditions], RecoveryLevels.UnverifiedCopy, RecoveryLevels.VerificationReduced, skipped).HasValidRecovery());
        Assert.True(Live(AgentWritePlan.FirstSaveSet, null, [Preconditions], RecoveryLevels.UnverifiedCopy, RecoveryLevels.VerificationReduced, skipped).HasValidRecovery());
        // A first save from an unverified copy cannot claim full verification, and the skipped list cannot be empty or repeat.
        Assert.False(Live(AgentWritePlan.FirstSave, null, [Preconditions], RecoveryLevels.UnverifiedCopy).HasValidRecovery());
        Assert.False(Live(AgentWritePlan.FirstSave, null, [Preconditions], RecoveryLevels.UnverifiedCopy, RecoveryLevels.VerificationReduced, []).HasValidRecovery());
        Assert.False(Live(AgentWritePlan.FirstSave, null, [Preconditions], RecoveryLevels.UnverifiedCopy, RecoveryLevels.VerificationReduced, ["a", "a"]).HasValidRecovery());
        // A live edit's verification does not come from the checkpoint reader, so it is never reduced.
        Assert.False(Live(AgentWritePlan.LiveEdit, @"C:\parts\plate.SLDPRT", [Preconditions], RecoveryLevels.DiskBackup, RecoveryLevels.VerificationReduced, skipped).HasValidRecovery());
        Assert.False(Live(AgentWritePlan.LiveEdit, @"C:\parts\plate.SLDPRT", null, null, RecoveryLevels.VerificationReduced, skipped).HasValidRecovery());
    }

    [Fact]
    public void A_dispatch_with_an_invalid_recovery_level_is_refused()
    {
        var plan = Live(AgentWritePlan.LiveEdit, @"C:\parts\plate.SLDPRT", null, RecoveryLevels.DiskBackup);
        var act = new AgentWriteActRequest(ChangeId, "session", Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan);
        Assert.Throws<ArgumentException>(() => AgentWriteActRequest.Parse(act.ToPayload()));
        var valid = plan with { Waivers = [Preconditions] };
        Assert.NotNull(AgentWriteActRequest.Parse((act with { Plan = valid, PlanHash = valid.ComputeHash() }).ToPayload()));
    }

    [Fact]
    public void The_weakest_level_wins()
    {
        Assert.Equal(RecoveryLevels.UnverifiedCopy, RecoveryLevels.Weaker(RecoveryLevels.VerifiedCheckpoint, RecoveryLevels.UnverifiedCopy));
        Assert.Equal(RecoveryLevels.None, RecoveryLevels.Weaker(RecoveryLevels.None, RecoveryLevels.DiskBackup));
        Assert.Throws<ArgumentOutOfRangeException>(() => RecoveryLevels.Weaker("full", RecoveryLevels.None));
        Assert.True(RecoveryLevels.IsLevel(RecoveryLevels.DeleteOutputs));
        Assert.False(RecoveryLevels.IsLevel(RecoveryLevels.VerificationReduced));
    }

    private static AgentDocumentArtifact Artifact(string reference, string change, string title, bool dirty = true) =>
        new(reference, change, new AgentDocumentState("document:" + reference[9..], "", title, "Default", dirty, 5, 1, true));

    private static string Ref(int index) => "artifact:" + index.ToString("D32", System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void Cleanup_across_changes_covers_each_artifact_under_its_own_change()
    {
        var request = new AgentCleanupRequest(Instance, null, [Ref(1), Ref(2)]);
        var plan = new AgentCleanupPlan(request, Artifact(Ref(1), ChangeId, "Part1"), [Artifact(Ref(2), OtherChange, "Part2")]);
        Assert.True(plan.CoversRequest());
        Assert.True(plan.HasValidWaivers());
        Assert.Null(plan.RecoveryLevel);
        // Naming one change keeps the old rule: every artifact must come from it.
        Assert.False((plan with { Request = request with { PriorChangeId = ChangeId } }).CoversRequest());
        var parsed = AgentCleanupRequest.Parse(request.ToPayload());
        Assert.Null(parsed.PriorChangeId);
    }

    [Fact]
    public void Waived_cleanup_dispositions_cover_every_artifact_and_set_the_recovery_level()
    {
        var request = new AgentCleanupRequest(Instance, null, [Ref(1), Ref(2)], Waivable: Waivable);
        var waiver = new SafetyWaiver(SafetyRules.ProofCleanupUnproven, ["Part2"], "No originating proof.");
        var plan = new AgentCleanupPlan(request, Artifact(Ref(1), ChangeId, "Part1"), [Artifact(Ref(2), OtherChange, "Part2")],
            Waivers: [waiver],
            Dispositions: [new(Ref(1), AgentCleanupDisposition.Checked), new(Ref(2), AgentCleanupDisposition.Unverified, ["A change no SW-Agent job made."])]);
        Assert.True(plan.HasValidWaivers());
        Assert.Equal(RecoveryLevels.UnverifiedCopy, plan.RecoveryLevel);
        Assert.Equal(Ref(2), Assert.Single(plan.DiscardRisks).ArtifactRef);
        // A disposition out of order, a missing row, or closing without a copy that nobody is asked about is refused.
        Assert.False((plan with { Dispositions = [plan.Dispositions![1], plan.Dispositions[0]] }).HasValidWaivers());
        Assert.False((plan with { Dispositions = [plan.Dispositions![0]] }).HasValidWaivers());
        Assert.False((plan with { Dispositions = [plan.Dispositions![0], new(Ref(2), AgentCleanupDisposition.NoCopy)] }).HasValidWaivers());
        Assert.Equal(RecoveryLevels.None,
            (plan with { Dispositions = [plan.Dispositions![0], new(Ref(2), AgentCleanupDisposition.NoCopy, ["No copy could be saved."])] }).RecoveryLevel);
        // Waivers the request does not allow are refused.
        Assert.False((plan with { Request = request with { Waivable = null } }).HasValidWaivers());
        // A waived proof must say what each artifact gets instead, and at least one gets less than a checked copy.
        Assert.False((plan with { Dispositions = null }).HasValidWaivers());
        Assert.False((plan with { Dispositions = [plan.Dispositions![0], new(Ref(2), AgentCleanupDisposition.Checked)] }).HasValidWaivers());
        Assert.Equal("manual-recovery-from-unverified-copy", plan.RecoveryGuarantee);
        Assert.Equal(AgentCleanupPlan.CheckedCopyGuarantee, (plan with { Waivers = null, Dispositions = null }).RecoveryGuarantee);
    }

    [Fact]
    public void Inherited_artifacts_need_a_waivable_request_and_must_be_requested_untitled_documents()
    {
        var inherited = Artifact(Ref(1), ChangeId, "Part7");
        Assert.NotNull(AgentCleanupRequest.Parse(new AgentCleanupRequest(Instance, null, [Ref(1)], Waivable: Waivable, Inherited: [inherited],
            InheritedOwnerSessionId: "session").ToPayload()));
        // The bridge-checked owner session comes with the inherited artifacts, and only with them.
        Assert.Throws<ArgumentException>(() => AgentCleanupRequest.Parse(new AgentCleanupRequest(Instance, null, [Ref(1)], Waivable: Waivable, Inherited: [inherited]).ToPayload()));
        Assert.Throws<ArgumentException>(() => AgentCleanupRequest.Parse(new AgentCleanupRequest(Instance, null, [Ref(1)], Waivable: Waivable,
            InheritedOwnerSessionId: "session").ToPayload()));
        Assert.Throws<ArgumentException>(() => AgentCleanupRequest.Parse(new AgentCleanupRequest(Instance, null, [Ref(1)], Inherited: [inherited], InheritedOwnerSessionId: "session").ToPayload()));
        Assert.Throws<ArgumentException>(() => AgentCleanupRequest.Parse(new AgentCleanupRequest(Instance, null, [Ref(2)], Waivable: Waivable, Inherited: [inherited], InheritedOwnerSessionId: "session").ToPayload()));
        Assert.Throws<ArgumentException>(() => AgentCleanupRequest.Parse(new AgentCleanupRequest(Instance, OtherChange, [Ref(1)], Waivable: Waivable, Inherited: [inherited], InheritedOwnerSessionId: "session").ToPayload()));
        var saved = inherited with { Document = inherited.Document with { Path = @"C:\parts\saved.SLDPRT" } };
        Assert.Throws<ArgumentException>(() => AgentCleanupRequest.Parse(new AgentCleanupRequest(Instance, null, [Ref(1)], Waivable: Waivable, Inherited: [saved], InheritedOwnerSessionId: "session").ToPayload()));
    }

    [Fact]
    public void A_disk_restore_dispatch_binds_its_plan()
    {
        var request = new AgentDiskRestoreRequest(Instance, ChangeId, @"C:\parts\plate.SLDPRT", @"C:\data\backups\c\backup.SLDPRT", 4, new string('a', 64));
        var plan = new AgentDiskRestorePlan(request, new WriteFileState(new(1, 2, 3), 7, new string('b', 64)), new WriteFileIdentity(1, 2, 9));
        var act = new AgentDiskRestoreActRequest(OtherChange, "session", Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan);
        Assert.Equal(plan, AgentDiskRestoreActRequest.Parse(act.ToPayload()).Plan);
        Assert.Throws<ArgumentException>(() => AgentDiskRestoreActRequest.Parse((act with { PlanHash = new string('0', 64) }).ToPayload()));
        Assert.Throws<ArgumentException>(() => AgentDiskRestoreActRequest.Parse((act with { ChangeId = ChangeId }).ToPayload()));
        Assert.Throws<ArgumentException>(() => AgentDiskRestoreRequest.Parse((request with { Target = "plate.SLDPRT" }).ToPayload()));
    }
}
