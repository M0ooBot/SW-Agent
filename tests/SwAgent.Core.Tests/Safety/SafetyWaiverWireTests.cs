using System.Text.Json.Nodes;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Safety;
using Xunit;

namespace SwAgent.Core.Tests.Safety;

/// <summary>
/// SPEC/11 §2.3 and §5.2 item 2 on the wire: the waivable set and the preflight waivers are bound by the plan hash, act waivers
/// are not, and a dispatch whose waivers its request does not allow is refused.
/// </summary>
public sealed class SafetyWaiverWireTests
{
    private const string ChangeId = "c_00000000000000000000000001";
    private static readonly SafetyWaiver Equations = new(SafetyRules.ScopeStepEquations, [@"C:partsgear.SLDPRT"], "The part has 3 equations.");

    private static AgentWriteRequest Request(string[]? waivable = null) => new(new InstanceRef(123, DateTimeOffset.UnixEpoch),
        "Kit.Docs.Export(ctx.Params.GetFiles(\"targets\")[0], \"out.step\");", "writes-new-files", [@"C:partsgear.SLDPRT"],
        @"C:out", new JsonObject { ["fileName"] = "gear.step" }, null, null, "agent-managed", "Export", "generation", Waivable: waivable);

    private static AgentWritePlan Plan(AgentWriteRequest request, SafetyWaiver[]? waivers = null) =>
        new(request, AgentWritePlan.Export, "34.1.1", true, "backup-restore", @"C:partsgear.SLDPRT", @"C:outgear.step", null,
            new JsonObject(), waivers);

    private static AgentWriteActRequest Act(AgentWritePlan plan, string[]? actWaivable = null) =>
        new(ChangeId, "session", Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan, ActWaivable: actWaivable);

    [Fact]
    public void Guarded_sends_no_waivable_set_and_Ask_and_Auto_send_proof_scope_and_backup()
    {
        Assert.Null(SafetyWaivers.For(SafetyMode.Guarded));
        Assert.Equal(["backup", "proof", "scope"], SafetyWaivers.For(SafetyMode.Ask)!);
        Assert.Equal(["backup", "proof", "scope"], SafetyWaivers.For(SafetyMode.Auto)!);
        // A Guarded request serializes exactly as before SPEC/11: no waivable field, so its plan hash is unchanged.
        Assert.False(Request().ToPayload().TryGetProperty("waivable", out _));
        Assert.False(Plan(Request()).ToJson().AsObject().ContainsKey("waivers"));
    }

    [Theory]
    [InlineData("scope,proof")]
    [InlineData("proof,proof")]
    [InlineData("floor")]
    [InlineData("approval")]
    [InlineData("")]
    public void A_malformed_waivable_set_is_refused(string waivable) =>
        Assert.Throws<ArgumentException>(() => AgentWriteRequest.Parse(
            Request(waivable.Split(',', StringSplitOptions.RemoveEmptyEntries)).ToPayload()));

    [Fact]
    public void Only_registered_relaxable_rules_with_a_relaxed_path_are_waivable()
    {
        string[] all = ["backup", "proof", "scope"];
        Assert.True(SafetyWaivers.Allows(all, SafetyRules.ScopeStepEquations));
        Assert.False(SafetyWaivers.Allows(["proof"], SafetyRules.ScopeStepEquations));
        Assert.False(SafetyWaivers.Allows(null, SafetyRules.ScopeStepEquations));
        Assert.False(SafetyWaivers.Allows(all, SafetyRules.ScopeLiveTargetReadOnly)); // no relaxed path
        Assert.False(SafetyWaivers.Allows(all, SafetyRules.FloorPathIdentity));
        Assert.False(SafetyWaivers.Allows(all, SafetyRules.ApprovalWriteConfirmation));
        Assert.False(SafetyWaivers.Allows(all, "scope.not-a-rule"));
        // A read rule relaxes through the observed read, never as a write waiver.
        Assert.False(SafetyWaivers.Allows(all, SafetyRules.ProofReadEmbeddedOwnership));
    }

    [Fact]
    public void The_plan_hash_binds_the_waivable_set_and_the_preflight_waivers()
    {
        var waivable = SafetyWaivers.For(SafetyMode.Auto);
        var plain = Plan(Request(waivable));
        var waived = Plan(Request(waivable), [Equations]);
        Assert.NotEqual(Plan(Request()).ComputeHash(), plain.ComputeHash());
        Assert.NotEqual(plain.ComputeHash(), waived.ComputeHash());
        Assert.NotEqual(waived.ComputeHash(), Plan(Request(waivable), [Equations with { Message = "Another count." }]).ComputeHash());

        var act = Act(waived, waivable);
        var parsed = AgentWriteActRequest.Parse(act.ToPayload());
        Assert.True(parsed.Plan.Waives(SafetyRules.ScopeStepEquations));
        Assert.Equal(waivable, parsed.ActWaivable);
        // A waiver added after approval breaks the hash binding.
        Assert.Throws<ArgumentException>(() => AgentWriteActRequest.Parse((act with { Plan = plain with { Waivers = [Equations] } } with
            { PlanHash = plain.ComputeHash() }).ToPayload()));
        // Act waivers are outside the plan: the act waivable set does not change the hash.
        Assert.Equal(Act(waived).PlanHash, act.PlanHash);
    }

    [Fact]
    public void A_dispatch_whose_waivers_or_act_waivable_set_its_request_does_not_allow_is_refused()
    {
        // A Guarded request cannot carry a waiver, even one its hash binds.
        Assert.Throws<ArgumentException>(() => AgentWriteActRequest.Parse(Act(Plan(Request(), [Equations])).ToPayload()));
        // Ask's request with a set that does not name the rule's class.
        Assert.Throws<ArgumentException>(() => AgentWriteActRequest.Parse(Act(Plan(Request(["proof"]), [Equations])).ToPayload()));
        // An act waivable set wider than the request's.
        Assert.Throws<ArgumentException>(() => AgentWriteActRequest.Parse(Act(Plan(Request(["scope"])), ["proof", "scope"]).ToPayload()));
        // Two waivers of one rule: the worker merges them.
        Assert.Throws<ArgumentException>(() => AgentWriteActRequest.Parse(
            Act(Plan(Request(["scope"]), [Equations, Equations with { Message = "Again." }])).ToPayload()));
    }

    [Fact]
    public void A_plan_waiver_covers_an_act_only_for_the_targets_it_names()
    {
        var plan = Plan(Request(["backup", "proof", "scope"]),
            [new SafetyWaiver(SafetyRules.ProofWriteDiskObservation, [@"E:\usb\a.SLDPRT"], "Not observable.")]);
        Assert.True(plan.Waives(SafetyRules.ProofWriteDiskObservation, [@"e:\USB\a.sldprt"]));
        Assert.False(plan.Waives(SafetyRules.ProofWriteDiskObservation, [@"E:\usb\a.SLDPRT", @"E:\usb\b.SLDPRT"]));
        Assert.False(plan.Waives(SafetyRules.ProofPathReparse, [@"E:\usb\a.SLDPRT"]));
        Assert.True(plan.Waives(SafetyRules.ProofWriteDiskObservation));
    }

    [Fact]
    public void Carried_waivers_need_a_waivable_set_that_allows_them()
    {
        var carried = new SafetyWaiver(SafetyRules.ProofWriteDiskObservation, ["E:\\usb\\part.SLDPRT"], "Not observable.");
        Assert.NotNull(AgentWriteRequest.Parse((Request(["backup", "proof", "scope"]) with { CarriedWaivers = [carried] }).ToPayload()).CarriedWaivers);
        Assert.Throws<ArgumentException>(() => AgentWriteRequest.Parse((Request() with { CarriedWaivers = [carried] }).ToPayload()));
        Assert.Throws<ArgumentException>(() => AgentWriteRequest.Parse((Request(["scope"]) with { CarriedWaivers = [carried] }).ToPayload()));
    }

    [Fact]
    public void Merge_joins_one_rule_met_on_many_targets_deterministically()
    {
        SafetyWaiver[] met =
        [
            new(SafetyRules.ScopeStepEquations, ["b.SLDPRT"], "b has 2 equations."),
            new(SafetyRules.ProofExportOwnership, [], "An assembly was not inspected."),
            new(SafetyRules.ScopeStepEquations, ["a.SLDPRT", "b.SLDPRT"], "a has 1 equation."),
        ];
        var merged = SafetyWaivers.Merge(met)!;
        Assert.Equal([SafetyRules.ProofExportOwnership, SafetyRules.ScopeStepEquations], merged.Select(waiver => waiver.RuleId));
        Assert.Equal(["b.SLDPRT", "a.SLDPRT"], merged[1].Targets);
        Assert.Equal("b has 2 equations. a has 1 equation.", merged[1].Message);
        Assert.True(SafetyWaivers.SameAs(merged, SafetyWaivers.Merge(met)));
        Assert.Null(SafetyWaivers.Merge([]));
        var many = Enumerable.Range(0, 40).Select(index => new SafetyWaiver(SafetyRules.ScopeStepEquations, [$"p{index}.SLDPRT"],
            new string('x', 100))).ToArray();
        var bounded = Assert.Single(SafetyWaivers.Merge(many)!);
        Assert.Equal(SafetyWaiver.MaxTargets, bounded.Targets.Count);
        Assert.True(bounded.IsValid());
    }

    [Fact]
    public void A_refusal_carries_its_waivers_and_its_missing_relaxed_path_across_IPC()
    {
        var stop = SafetyRules.Attach(new IOException("stopped"), SafetyRules.ProofWriteDiskObservation);
        stop.Data[SafetyRules.WaiversKey] = new[] { Equations };
        var error = JobError.From(ErrorCode.NotConfirmed, stop);
        Assert.Equal(SafetyRules.ProofWriteDiskObservation, error.RuleId);
        Assert.Equal(Equations, Assert.Single(error.Waivers!));
        Assert.Null(error.NoRelaxedPath);

        var fixedSite = SafetyRules.MarkNoRelaxedPath(SafetyRules.Attach(new IOException("hidden"), SafetyRules.ScopeLiveTargetHidden));
        var wrapped = new InvalidOperationException("outer", fixedSite);
        Assert.True(SafetyRules.HasNoRelaxedPath(wrapped));
        var marked = JobError.From(ErrorCode.PreflightFailed, wrapped);
        Assert.True(marked.NoRelaxedPath);
        var job = JobId.Create(new DateTimeOffset(2026, 12, 6, 8, 0, 0, TimeSpan.Zero), new byte[10]);
        var bytes = IpcSerializer.Serialize(ResultMessage.Failure(job, marked, JobTiming.Zero));
        Assert.Contains("\"noRelaxedPath\":true", System.Text.Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
        Assert.True(Assert.IsType<ResultMessage>(IpcSerializer.Deserialize(bytes)).Error!.NoRelaxedPath);
        // A marker without a rule is malformed.
        Assert.ThrowsAny<Exception>(() => ResultMessage.Failure(job, new JobError(ErrorCode.PreflightFailed, "x") { NoRelaxedPath = true },
            JobTiming.Zero).Validate());
    }
}
