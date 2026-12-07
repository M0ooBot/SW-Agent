using System.Runtime.InteropServices;
using System.Text.Json;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Safety;
using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>
/// The worker side of the two live-route gaps the SPEC/11 S6 acceptance found, and of their review:
/// <list type="bullet">
/// <item>Issue #64: a part the assembly loads that a live assembly edit changed is reloaded only when its state before the edit was its
/// saved file; the refusal is a <c>verify_failed</c> carrying <c>scope.assembly-edit-loaded-part</c>, says what was restored (also after
/// the assembly rebuild), what was not, what could not be checked and which other assemblies load a restored part, and has no relaxed
/// path at this site where the mode waives scope rules or the part's own route refuses the part too. A control failure keeps its own
/// classification. A snippet that names a way to reach a component's document is found before it runs.</item>
/// <item>S6 finding 2: the documents derived from an edited loaded part (or with an in-context reference to a referencing assembly)
/// are found transitively, and every referencing document is rebuilt in dependency order.</item>
/// </list>
/// </summary>
public sealed class LiveRouteGapTests
{
    private static readonly WriteFileState Saved = new(new(1, 2, 3), 100, new string('a', 64));

    [Fact]
    public void Only_a_clean_part_whose_saved_file_is_as_recorded_is_reloaded_while_SolidWorks_input_is_held()
    {
        Assert.Null(AgentWriteAct.RestoreBlocker(dirtyBefore: false, Saved, Saved, holding: true));
        Assert.Contains("unsaved changes before the edit", AgentWriteAct.RestoreBlocker(true, Saved, Saved, true), StringComparison.Ordinal);
        Assert.Contains("not recorded", AgentWriteAct.RestoreBlocker(false, null, null, true), StringComparison.Ordinal);
        Assert.Contains("saved file changed", AgentWriteAct.RestoreBlocker(false, Saved, Saved with { Sha256 = new string('b', 64) }, true),
            StringComparison.Ordinal);
        Assert.Contains("handed back to the user", AgentWriteAct.RestoreBlocker(false, Saved, Saved, false), StringComparison.Ordinal);
    }

    private static AgentWriteAct.ProtectedPartsOutcome Outcome(string[]? changed = null, string[]? restored = null, string[]? kept = null,
        string[]? unread = null, AgentWriteAct.RestoreRebuild? rebuild = null, string[]? holders = null, bool ownRoute = false) =>
        new(changed ?? [], restored ?? [], kept ?? [], unread ?? [], rebuild, holders ?? [], ownRoute);

    [Fact]
    public void The_refusal_is_a_verification_failure_naming_the_rule_the_restore_the_rebuild_and_the_other_failure()
    {
        var other = new IOException("The live assembly edit did not preserve the protected existing state; see the recorded differences.");
        var refusal = AgentWriteAct.LoadedPartRefusal(Outcome(
            ["'block.SLDPRT' (dimensions: position 0 value differs by 0.015)", "'pin.SLDPRT' (a sketch)"], ["'block.SLDPRT'"],
            ["'pin.SLDPRT' (it had unsaved changes before the edit; its state before the edit is in the live copy 'C:\\b\\copy.sldprt')"],
            rebuild: new(null, AssemblyDirtied: true), holders: ["holder2.SLDASM"]), other, waivable: null);

        Assert.IsType<AssemblyVerificationException>(refusal);
        Assert.Equal(SafetyRules.ScopeAssemblyEditLoadedPart, SafetyRules.RuleOf(refusal));
        Assert.False(SafetyRules.HasNoRelaxedPath(refusal));
        Assert.Same(other, refusal.InnerException);
        Assert.Contains("Restored: 'block.SLDPRT'", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("also after the assembly rebuild", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("now has unsaved changes it did not have before the edit", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Also loaded by 'holder2.SLDASM'", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Not restored, still holding the change: 'pin.SLDPRT'", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("live copy 'C:\\b\\copy.sldprt'", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Also: The live assembly edit did not preserve", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_failed_rebuild_and_a_part_that_could_not_be_checked_are_named_and_still_carry_the_rule()
    {
        var failed = AgentWriteAct.LoadedPartRefusal(Outcome(["'block.SLDPRT' (d)"], ["'block.SLDPRT'"],
            rebuild: new("SolidWorks reported the rebuild as failed", false)), new IOException("x"), null);
        Assert.Contains("rebuilt once, but SolidWorks reported the rebuild as failed.", failed.Message, StringComparison.Ordinal);

        var unread = AgentWriteAct.LoadedPartRefusal(Outcome(unread: ["'twin.SLDPRT' (The call was rejected by callee.)"]), new IOException("x"), null);
        Assert.Equal(SafetyRules.ScopeAssemblyEditLoadedPart, SafetyRules.RuleOf(unread));
        Assert.Contains("Could not be checked after the edit: 'twin.SLDPRT'", unread.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Ask_or_Auto_and_a_part_its_own_route_refuses_mark_no_relaxed_path_and_the_check_itself_is_not_repeated()
    {
        var found = SafetyRules.Attach(new IOException("The live assembly edit changed the protected document 'block.SLDPRT': d."),
            SafetyRules.ScopeAssemblyEditLoadedPart);
        var relaxed = AgentWriteAct.LoadedPartRefusal(Outcome(["'block.SLDPRT' (d)"], ["'block.SLDPRT'"]), found, ["proof", "scope", "backup"]);
        Assert.DoesNotContain("Also:", relaxed.Message, StringComparison.Ordinal);
        Assert.True(SafetyRules.HasNoRelaxedPath(relaxed));

        var readOnly = AgentWriteAct.LoadedPartRefusal(Outcome(["'input.SLDPRT' (d)"], ownRoute: true), found, waivable: null);
        Assert.True(SafetyRules.HasNoRelaxedPath(readOnly));
        Assert.Contains("own live edit refuses it too", readOnly.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_refusal_ending_in_the_act_classifies_as_verify_failed_and_a_control_failure_keeps_its_own()
    {
        var refusal = AgentWriteAct.LoadedPartRefusal(Outcome(["'block.SLDPRT' (d)"], ["'block.SLDPRT'"]),
            new InvalidOperationException("The snippet threw after changing the part."), null);
        var error = JobRunner.ClassifyControlledWriteFailure(refusal, cancelled: false, lost: false, ChangeBoundary.Acting, AgentWriteActRequest.Tool, false);
        Assert.Equal(ErrorCode.VerifyFailed, error.Code);
        Assert.Equal(SafetyRules.ScopeAssemblyEditLoadedPart, error.RuleId);

        Assert.True(AgentWriteAct.IsControlFailure(new OperationCanceledException()));
        Assert.True(AgentWriteAct.IsControlFailure(new CleanupStageInterrupted(ErrorCode.UserBusy, "released", inputWasReleased: true)));
#pragma warning disable CA2201 // SolidWorks lost: the RPC failure a disconnected COM call raises.
        Assert.True(AgentWriteAct.IsControlFailure(new COMException("gone", unchecked((int)0x800706BA))));
#pragma warning restore CA2201
        Assert.False(AgentWriteAct.IsControlFailure(new IOException("The live assembly edit changed the protected document 'block.SLDPRT'.")));
        Assert.False(AgentWriteAct.IsControlFailure(new InvalidOperationException("A snippet typo.")));
    }

    [Fact]
    public void A_snippet_that_names_a_way_to_reach_a_component_document_is_found_and_a_string_or_comment_is_not()
    {
        Assert.Equal(["GetModelDoc2"], ComponentDocumentAccess.Find(
            "foreach (Component2 c in (object[])((AssemblyDoc)ctx.Document).GetComponents(true)) { var m = (ModelDoc2)c.GetModelDoc2(); }"));
        Assert.Equal(["GetOpenDocumentByName", "ActivateDoc3", "OpenDoc6"], ComponentDocumentAccess.Find(
            "var a = ctx.Sw.GetOpenDocumentByName(p); ctx.Sw.ActivateDoc3(t, false, 0, ref e); ctx.Sw.OpenDoc6(p, 1, 0, \"\", ref e, ref w);"));
        Assert.Empty(ComponentDocumentAccess.Find("using (Kit.Assembly.Restoring(ctx.Document!)) { } // GetModelDoc2 in a comment\nctx.SetResult(\"GetDocuments\");"));
    }

    private static AgentDocumentState State(string path, int type = 1, bool visible = false) =>
        new("document:" + Guid.NewGuid().ToString("N"), path, Path.GetFileName(path), "Default", false, 3, type, visible);

    [Fact]
    public void Dependents_are_found_transitively_nearest_first_and_unrelated_documents_are_left_out()
    {
        const string block = @"C:\m\block.SLDPRT";
        var derived = State(@"C:\m\derived.SLDPRT");
        var mirror = State(@"C:\m\mirror-of-derived.SLDPRT");
        var sub = State(@"C:\m\sub.SLDASM", type: 2);
        var other = State(@"C:\m\pin.SLDPRT");
        LoadedPartEdit.DependencyNode[] nodes =
        [
            new(mirror, [@"C:\M\DERIVED.sldprt"]),
            new(other, []),
            new(derived, [block]),
            new(sub, [block, other.Path]),
            new(State(block), []),
        ];

        Assert.Equal([derived, sub, mirror], LoadedPartEdit.Closure(block, [], nodes));
        Assert.Empty(LoadedPartEdit.Closure(@"C:\m\unrelated.SLDPRT", [], nodes));
    }

    [Fact]
    public void Two_dependents_at_one_distance_that_depend_on_each_other_rebuild_in_dependency_order()
    {
        // A mirror part M of the edited part P, and a derived part D that inserts both P and M: D comes first in the inventory.
        const string p = @"C:\m\P.SLDPRT";
        var d = State(@"C:\m\D.SLDPRT");
        var mirror = State(@"C:\m\M.SLDPRT");
        var holder = State(@"C:\m\holder.SLDASM", type: 2, visible: true);
        LoadedPartEdit.DependencyNode[] nodes = [new(d, [p, mirror.Path]), new(mirror, [p]), new(holder, [p, d.Path]), new(State(p), [])];

        var (dependents, order) = LoadedPartEdit.Plan(p, [holder.Path], nodes);
        Assert.Equal([d, mirror], dependents);
        Assert.Equal([mirror.Path, d.Path, holder.Path], order!);
    }

    [Fact]
    public void A_part_with_an_in_context_reference_to_a_referencing_assembly_is_a_dependent_rebuilt_after_it()
    {
        const string p = @"C:\m\P.SLDPRT";
        var holder = State(@"C:\m\holder.SLDASM", type: 2, visible: true);
        var sub = State(@"C:\m\sub.SLDASM", type: 2);
        var inContext = State(@"C:\m\bracket.SLDPRT");
        LoadedPartEdit.DependencyNode[] nodes = [new(inContext, [holder.Path]), new(holder, [sub.Path, inContext.Path]), new(sub, [p])];

        var (dependents, order) = LoadedPartEdit.Plan(p, [holder.Path], nodes);
        Assert.Equal([inContext, sub], dependents);
        // A reference cycle (the bracket is in the holder and refers to it) falls back to the given order once nothing else is ready.
        Assert.Equal(sub.Path, order![0]);
        Assert.Equal(3, order.Length);
        Assert.Equal(([], null), LoadedPartEdit.Plan(p, [holder.Path], [new(holder, [p])]));
    }

    [Fact]
    public void The_plan_rebuilds_in_its_order_and_a_plan_without_dependents_keeps_its_evidence_unchanged()
    {
        var holder = State(@"C:\m\holder.SLDASM", type: 2, visible: true);
        var derived = State(@"C:\m\derived.SLDPRT");
        var sub = State(@"C:\m\sub.SLDASM", type: 2);
        var edit = new LoadedPartEdit([holder], [derived, sub], [sub.Path, derived.Path, holder.Path]);
        Assert.Equal([derived, sub, holder], edit.Referencing);
        Assert.Equal([sub, derived, holder], edit.Rebuilt);
        Assert.Equal([holder], new LoadedPartEdit([holder]).Rebuilt);
        Assert.Throws<IOException>(() => new LoadedPartEdit([holder], [derived], [@"C:\m\stranger.SLDPRT"]).Rebuilt);

        var without = JsonSerializer.SerializeToNode(new LoadedPartEdit([holder]), AgentWritePreflight.Wire)!.AsObject();
        Assert.False(without.ContainsKey("dependents"));
        Assert.False(without.ContainsKey("rebuildOrder"));
        var with = JsonSerializer.SerializeToNode(edit, AgentWritePreflight.Wire)!;
        Assert.Equal(3, with["rebuildOrder"]!.AsArray().Count);
        Assert.Equal(edit.Rebuilt.Select(LoadedPartEdit.NameOf), with.Deserialize<LoadedPartEdit>(AgentWritePreflight.Wire)!.Rebuilt.Select(LoadedPartEdit.NameOf));
    }
}
