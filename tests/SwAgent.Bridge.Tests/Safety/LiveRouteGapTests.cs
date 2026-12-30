using SwAgent.Bridge.Tools;
using SwAgent.Core.Safety;
using Xunit;
using static SwAgent.Bridge.Tests.SafetyRefusalTests;

namespace SwAgent.Bridge.Tests.Safety;

/// <summary>
/// The two live-route gaps the SPEC/11 S6 acceptance found, through the real bridge with a fake worker:
/// <list type="bullet">
/// <item>Issue #64: a live assembly edit that changed a part the assembly loads is restored by the worker and refused with
/// <c>scope.assembly-edit-loaded-part</c>. In Guarded that is overridable (Ask or Auto let the part's own live edit change it) and the next
/// step asks the user about the mode; in Ask and Auto the assembly route has no relaxed path and the next step names the part's own
/// route.</item>
/// <item>S6 finding 2: a loaded-part edit (SPEC/11 §6.4) of a part another open part is derived from lists that part beside the
/// referencing assembly as rebuilt and dirtied, instead of failing; a receipt that leaves it out is not accepted.</item>
/// </list>
/// </summary>
public sealed class LiveRouteGapTests
{
    [Fact]
    public async Task Guarded_refuses_an_assembly_edit_that_changed_a_loaded_part_and_asks_the_user_about_the_mode()
    {
        await using var bridge = await Ready(AgentSetup("assembly-loaded-part", SafetyMode.Guarded));
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("assembly-guarded")));

        Assert.Equal("verify_failed", Code(result));
        var error = result["error"]!;
        Assert.Equal(SafetyRules.ScopeAssemblyEditLoadedPart, error["ruleId"]!.GetValue<string>());
        Assert.Equal("scope", error["ruleClass"]!.GetValue<string>());
        Assert.True(error["overridable"]!.GetValue<bool>());
        Assert.Null(error["reason"]);
        Assert.Equal(SafetyRefusals.AssemblyLoadedPartGuarded, error["nextStep"]!.GetValue<string>());
        Assert.Contains("Restored: 'block.SLDPRT'", error["message"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(SafetyMode.Auto)]
    [InlineData(SafetyMode.Ask)]
    public async Task Ask_and_Auto_refuse_it_too_and_point_to_the_parts_own_live_edit(SafetyMode mode)
    {
        await using var bridge = await Ready(AgentSetup("assembly-loaded-part", mode));
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("assembly-" + mode)));

        Assert.Equal("verify_failed", Code(result));
        var error = result["error"]!;
        Assert.Equal(SafetyRules.ScopeAssemblyEditLoadedPart, error["ruleId"]!.GetValue<string>());
        Assert.False(error["overridable"]!.GetValue<bool>());
        Assert.Equal(SafetyRefusalReasons.NoRelaxedPath, error["reason"]!.GetValue<string>());
        Assert.Equal(SafetyRefusals.AssemblyLoadedPartRelaxed, error["nextStep"]!.GetValue<string>());
        Assert.Contains("edits-open-document", error["nextStep"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(SafetyMode.Guarded)]
    [InlineData(SafetyMode.Auto)]
    public async Task A_failed_live_copy_is_a_backup_refusal_no_mode_overrides_with_its_own_next_step(SafetyMode mode)
    {
        await using var bridge = await Ready(AgentSetup("assembly-copy-failed", mode));
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("copy-failed-" + mode)));

        var error = result["error"]!;
        Assert.Equal(SafetyRules.BackupAssemblyComponentCopy, error["ruleId"]!.GetValue<string>());
        Assert.Equal("backup", error["ruleClass"]!.GetValue<string>());
        Assert.False(error["overridable"]!.GetValue<bool>());
        Assert.Equal(SafetyRefusalReasons.NoRelaxedPath, error["reason"]!.GetValue<string>());
        Assert.Equal(SafetyRefusals.AssemblyComponentCopyStep, error["nextStep"]!.GetValue<string>());
    }

    [Fact]
    public void The_assembly_route_rule_is_a_scope_rule_found_at_act_whose_relaxed_path_is_the_parts_own_route()
    {
        var rule = SafetyRules.Find(SafetyRules.ScopeAssemblyEditLoadedPart)!;
        Assert.Equal(SafetyRuleClass.Scope, rule.Class);
        Assert.Equal(RuleDiscovery.Act, rule.DiscoveredAt);
        Assert.Contains("§6.4", rule.RelaxedPath, StringComparison.Ordinal);
        Assert.True(SafetyPolicy.Overridable(rule));
        Assert.Contains(64, rule.Issues);
    }

    [Fact]
    public async Task A_loaded_part_edit_lists_a_derived_part_as_rebuilt_and_dirtied_referencing()
    {
        await using var bridge = await Ready(AgentSetup("loaded-part-dependents", SafetyMode.Auto));
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("derived-auto")));

        Assert.True(result["ok"]!.GetValue<bool>(), result.ToJsonString());
        Assert.Equal([@"C:\Work\derived.SLDPRT", @"C:\Work\holder.SLDASM"],
            result["dirtiedReferencing"]!.AsArray().Select(item => item!.GetValue<string>()));
        Assert.Equal([@"C:\Work\derived.SLDPRT", @"C:\Work\holder.SLDASM"],
            result["referencingRebuilt"]!.AsArray().Select(item => item!.GetValue<string>()));
        Assert.Equal(SafetyRules.ProofLiveTargetReferenced,
            Assert.Single(result["policy"]!["waivers"]!.AsArray())!["ruleId"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_receipt_that_leaves_the_derived_part_out_of_the_rebuild_is_not_accepted()
    {
        await using var bridge = await Ready(AgentSetup("loaded-part-dependents-unlisted", SafetyMode.Auto));
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("derived-unlisted")));

        Assert.Equal("verify_incomplete", Code(result));
    }

    [Fact]
    public async Task A_receipt_that_names_a_dirtied_document_the_plan_did_not_list_is_not_accepted()
    {
        await using var bridge = await Ready(AgentSetup("loaded-part-dependents-extra", SafetyMode.Auto));
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("derived-extra")));

        Assert.Equal("verify_incomplete", Code(result));
    }

    [Fact]
    public async Task Guarded_edits_a_visible_part_only_a_derived_part_depends_on_and_leaves_the_derived_part_stale()
    {
        // Guarded edited such a part before and left the derived part as it was (the S6 follow-up's base run): no waiver, no
        // rebuild, and the derived part is reported as stale (SPEC/11 §6.4 item 7).
        await using var bridge = await Ready(AgentSetup("loaded-part-dependents-only", SafetyMode.Guarded));
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("derived-only-guarded")));

        Assert.True(result["ok"]!.GetValue<bool>(), result.ToJsonString());
        Assert.Empty(result["policy"]?["waivers"]?.AsArray() ?? []);
        Assert.Empty(result["referencingRebuilt"]!.AsArray());
        Assert.Equal([@"C:\Work\derived.SLDPRT"], result["staleReferencing"]!.AsArray().Select(item => item!.GetValue<string>()));
    }

    [Fact]
    public async Task Guarded_s_receipt_that_reports_a_derived_part_it_leaves_as_it_was_as_dirtied_is_not_accepted()
    {
        // Third review: under loadedPart.leaveDependents SW-Agent neither rebuilds nor dirties the derived documents.
        await using var bridge = await Ready(AgentSetup("loaded-part-dependents-only-dirtied", SafetyMode.Guarded));
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("derived-only-dirtied")));

        Assert.Equal("verify_incomplete", Code(result));
    }

    [Fact]
    public async Task Auto_rebuilds_the_derived_part_of_a_visible_part_under_the_waiver_and_lists_it()
    {
        await using var bridge = await Ready(AgentSetup("loaded-part-dependents-only", SafetyMode.Auto));
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("derived-only-auto")));

        Assert.True(result["ok"]!.GetValue<bool>(), result.ToJsonString());
        Assert.Equal(SafetyRules.ProofLiveTargetReferenced, Assert.Single(result["policy"]!["waivers"]!.AsArray())!["ruleId"]!.GetValue<string>());
        Assert.Equal([@"C:\Work\derived.SLDPRT"], result["dirtiedReferencing"]!.AsArray().Select(item => item!.GetValue<string>()));
        Assert.Equal([@"C:\Work\derived.SLDPRT"], result["referencingRebuilt"]!.AsArray().Select(item => item!.GetValue<string>()));
    }

    [Theory]
    [InlineData(SafetyMode.Guarded, false)]
    [InlineData(SafetyMode.Auto, true)]
    public async Task A_part_an_open_drawing_shows_is_refused_by_name_with_no_mode_to_switch_to(SafetyMode mode, bool unrestricted)
    {
        await using var bridge = await Ready(AgentSetup("drawing-holder", mode));
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("drawing-" + mode)));

        Assert.Equal("preflight_failed", Code(result));
        Assert.False(result["actDispatched"]!.GetValue<bool>());
        var error = result["error"]!;
        var message = error["message"]!.GetValue<string>();
        Assert.Contains(@"The drawing 'C:\Work\part.SLDDRW' is open", message, StringComparison.Ordinal);
        Assert.Contains("nothing was changed", message, StringComparison.Ordinal);
        Assert.Contains("Ask the user to close the drawing, saving it first if needed", message, StringComparison.Ordinal);
        Assert.Equal(unrestricted, message.Contains("unrestricted", StringComparison.Ordinal));
        Assert.Equal(SafetyRules.ProofLiveTargetReferenced, error["ruleId"]!.GetValue<string>());
        Assert.False(error["overridable"]!.GetValue<bool>());
        Assert.Null(error["nextStep"]); // nothing from the bridge speaks against the message
    }

    [Fact]
    public async Task Guarded_refuses_a_part_another_open_part_is_derived_from_as_referenced()
    {
        await using var bridge = await Ready(AgentSetup("loaded-part-dependents", SafetyMode.Guarded));
        await using var client = await bridge.ConnectAsync();
        var result = await Final(client, await client.CallAsync("sw_run_snippet", AgentEdit("derived-guarded")));

        Assert.Equal("preflight_failed", Code(result));
        Assert.Equal(SafetyRules.ProofLiveTargetReferenced, result["error"]!["ruleId"]!.GetValue<string>());
        Assert.True(result["error"]!["overridable"]!.GetValue<bool>());
        Assert.False(result["actDispatched"]!.GetValue<bool>());
    }
}
