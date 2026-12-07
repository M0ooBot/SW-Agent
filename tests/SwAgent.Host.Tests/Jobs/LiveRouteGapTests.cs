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
/// <item>Issue #64: a part the assembly loads that a live assembly edit changed is reloaded only when its saved file is provably the
/// version loaded; the read covers document settings and materials; the refusal is a <c>verify_failed</c> carrying <c>scope.assembly-edit-loaded-part</c>, says what was restored (also after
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
    public void Only_a_clean_writable_part_whose_file_was_held_is_unchanged_and_matches_its_save_time_is_reloaded_while_input_is_held()
    {
        Assert.Null(AgentWriteAct.RestoreBlocker(dirtyBefore: false, loadedReadOnly: false, heldAtPlan: true, Saved, Saved, saveTime: null, holding: true));
        Assert.Contains("unsaved changes before the edit", AgentWriteAct.RestoreBlocker(true, false, true, Saved, Saved, null, true), StringComparison.Ordinal);
        // Third review, finding A: every way the file on disk may differ from the version loaded says so.
        const string differ = "the file on disk may differ from the version loaded";
        Assert.Contains("loaded read-only, so its saved file on disk may differ", AgentWriteAct.RestoreBlocker(false, true, true, Saved, Saved, null, true),
            StringComparison.Ordinal);
        // A read-only load made writable later, a share that does not enforce file locks: the file was not held when the edit was planned.
        Assert.Contains("did not hold its saved file against other writers", AgentWriteAct.RestoreBlocker(false, false, false, Saved, Saved, null, true),
            StringComparison.Ordinal);
        Assert.Contains(differ, AgentWriteAct.RestoreBlocker(false, false, false, Saved, Saved, null, true), StringComparison.Ordinal);
        Assert.Contains("not recorded", AgentWriteAct.RestoreBlocker(false, false, true, null, null, null, true), StringComparison.Ordinal);
        Assert.Contains("saved file changed", AgentWriteAct.RestoreBlocker(false, false, true, Saved, Saved with { Sha256 = new string('b', 64) }, null, true),
            StringComparison.Ordinal);
        Assert.Contains("does not match its saved file (y), so " + differ,
            AgentWriteAct.RestoreBlocker(false, false, true, Saved, Saved, "the save time SolidWorks recorded for it (x) does not match its saved file (y)", true),
            StringComparison.Ordinal);
        Assert.Contains("handed back to the user", AgentWriteAct.RestoreBlocker(false, false, true, Saved, Saved, null, false), StringComparison.Ordinal);
    }

    [Fact]
    public void The_save_time_must_parse_and_come_just_before_the_file_s_last_write()
    {
        var culture = System.Globalization.CultureInfo.GetCultureInfo("en-US");
        var saved = new DateTime(2026, 12, 6, 21, 33, 41, DateTimeKind.Local);
        // Live 2026-12-06: SolidWorks stamped "2026-12-06 9:33:41 PM" (and "December 6, 2026 9:33:41 PM" in the long form); the file was
        // last written at 9:33:42.05.
        string?[] recorded = ["2026-12-06 9:33:41 PM", "December 6, 2026 9:33:41 PM"];
        Assert.Null(ProtectedPartReload.SaveTimeMismatch(recorded, saved.AddSeconds(1.05), culture));
        Assert.Null(ProtectedPartReload.SaveTimeMismatch(recorded, saved.AddSeconds(-1), culture));
        Assert.Contains("does not match its saved file", ProtectedPartReload.SaveTimeMismatch(recorded, saved.AddMinutes(10), culture), StringComparison.Ordinal);
        Assert.Contains("(2026-12-06 21:33:41)", ProtectedPartReload.SaveTimeMismatch(recorded, saved.AddMinutes(-5), culture), StringComparison.Ordinal);
        // The long form is used when the short one does not parse.
        Assert.Null(ProtectedPartReload.SaveTimeMismatch(["", "December 6, 2026 9:33:41 PM"], saved.AddSeconds(1), culture));
        // Fourth review, finding 1: a save time that does not parse is a blocker, not a pass.
        var unreadable = ProtectedPartReload.SaveTimeMismatch(["6.12.2026 kl. 21.33.41", null], saved.AddSeconds(1), culture);
        Assert.Contains("no save time SW-Agent can read", unreadable, StringComparison.Ordinal);
        Assert.Contains("the file on disk may differ from the version loaded",
            AgentWriteAct.RestoreBlocker(false, false, true, Saved, Saved, unreadable, true), StringComparison.Ordinal);
    }

    [Fact]
    public void Only_a_part_loaded_writable_is_probed_and_recorded_as_held()
    {
        // Fourth review, finding 2: a read-only load's sharing violation comes from another holder, never from this SolidWorks.
        var probed = new List<string>();
        bool Probe(string path) { probed.Add(path); return true; }
        Assert.False(ProtectedPartReload.HeldAtPlan(loadedReadOnly: true, @"C:\m\shared.SLDPRT", Probe));
        Assert.Empty(probed);
        Assert.True(ProtectedPartReload.HeldAtPlan(loadedReadOnly: false, @"C:\m\block.SLDPRT", Probe));
        Assert.False(ProtectedPartReload.HeldAtPlan(loadedReadOnly: false, @"C:\m\open.SLDPRT", _ => false));
        Assert.Equal([@"C:\m\block.SLDPRT"], probed);
    }

    [Fact]
    public void Every_declared_input_is_a_protected_part()
    {
        // Third review, finding B: a worker-opened input the assembly holds after the edit is protected too; one it does not keep is
        // closed again and skipped at the check.
        var opened = new AgentAssemblyCreate.Input(@"C:\m\input.SLDPRT", Saved, Live: null);
        var userOpen = new AgentAssemblyCreate.Input(@"C:\m\open.SLDPRT", Saved, State(@"C:\m\open.SLDPRT", visible: true));
        var paths = AgentWriteAct.ProtectedPartPaths([@"C:\m\block.SLDPRT", ""], [opened, userOpen]);
        Assert.Equal([@"C:\m\block.SLDPRT", @"C:\m\input.SLDPRT", @"C:\m\open.SLDPRT"], paths.Order(StringComparer.Ordinal));
    }

    private static AgentWriteAct.PartRead Read(string content, string settings = "unit system=4\n") => new(content, settings);

    [Fact]
    public void A_settings_change_or_a_part_dirtied_with_its_content_unchanged_is_a_change_unless_excused_as_an_in_context_update()
    {
        Assert.Null(AgentWriteAct.ProtectedPartDifference(Read("a"), Read("a"), dirtyBefore: false, dirtyNow: false, excused: false));
        Assert.Contains("SolidWorks marked it changed", AgentWriteAct.ProtectedPartDifference(Read("a"), Read("a"), false, true, excused: false),
            StringComparison.Ordinal);
        // Review finding 5 and the third review's finding C: an in-context part, with no way to reach part documents in the snippet.
        Assert.Null(AgentWriteAct.ProtectedPartDifference(Read("a"), Read("a"), false, true, excused: true));
        // Already dirty before: the flag says nothing new.
        Assert.Null(AgentWriteAct.ProtectedPartDifference(Read("a"), Read("a"), true, true, excused: false));
        // A content change is a change, excused or not.
        Assert.NotNull(AgentWriteAct.ProtectedPartDifference(Read("a"), Read("b"), false, true, excused: true));
        // Live 2026-12-06: a unit-system change leaves the content and the save flag as they were; the settings read sees it.
        Assert.Equal("document settings: unit system 4 to 3",
            AgentWriteAct.ProtectedPartDifference(Read("a"), Read("a", "unit system=3\n"), false, false, excused: true));
        Assert.Equal("document settings: material of 'Default' | to Brass|SolidWorks Materials",
            ProtectedPartSettings.FirstDifference("material of 'Default'=|\n", "material of 'Default'=Brass|SolidWorks Materials\n"));
        Assert.Null(ProtectedPartSettings.FirstDifference("unit system=4\n", "unit system=4\n"));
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
        Assert.Contains("Not restored: 'pin.SLDPRT'", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("discards the part's undo history and its display state", refusal.Message, StringComparison.Ordinal);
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

    [Fact]
    public void The_scan_finds_walking_documents_a_window_s_document_part_edits_materials_and_features_named_through_a_component()
    {
        Assert.Equal(["GetNext", "ActiveDoc"], ComponentDocumentAccess.Find("var d = (ModelDoc2)ctx.Document.GetNext(); var w = ctx.Sw.ActiveDoc;"));
        Assert.Equal(["EnumDocuments2", "IGetFirstDocument2"], ComponentDocumentAccess.Find("ctx.Sw.EnumDocuments2(); ctx.Sw.IGetFirstDocument2();"));
        Assert.Equal(["ModelDoc"], ComponentDocumentAccess.Find("var m = window.ModelDoc;"));
        Assert.Equal(["FeatureByName"], ComponentDocumentAccess.Find("var f = (Feature)component.FeatureByName(\"Boss-Extrude1\");"));
        Assert.Equal(["Parameter"], ComponentDocumentAccess.Find("var d = (Dimension)ctx.Document.Parameter(\"D1@Boss-Extrude1@block-1.Part\");"));
        Assert.Equal(["Parameter"], ComponentDocumentAccess.Find("var d = (Dimension)ctx.Document.Parameter(name);"));
        Assert.Empty(ComponentDocumentAccess.Find("var d = (Dimension)ctx.Document.Parameter(\"D1@Distance1\");"));
        Assert.Equal(["ModifyDefinition"], ComponentDocumentAccess.Find("feature.ModifyDefinition(definition, ctx.Document, component);"));
        Assert.Empty(ComponentDocumentAccess.Find("feature.ModifyDefinition(definition, ctx.Document, null);"));
        // Third review, finding E.
        Assert.Equal(["EditPart2", "EditPart"], ComponentDocumentAccess.Find("assembly.EditPart2(true, false, ref info); assembly.EditPart();"));
        Assert.Equal(["SetMaterialPropertyName2"], ComponentDocumentAccess.Find("component.SetMaterialPropertyName2(\"Default\", db, \"Brass\");"));
        Assert.Equal(["FirstFeature", "GetSelectedObject6"], ComponentDocumentAccess.Find(
            "var f = (Feature)component.FirstFeature(); var o = selection.GetSelectedObject6(1, -1);"));
        // Fourth review, finding 4.
        Assert.Equal(["GetSelectedObject5", "IGetSelectedObject6", "OpenCompFile"], ComponentDocumentAccess.Find(
            "var a = selection.GetSelectedObject5(1); var b = selection.IGetSelectedObject6(1, -1); ((AssemblyDoc)ctx.Document).OpenCompFile();"));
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
        Assert.False(without.ContainsKey("leaveDependents"));
        // Guarded leaves a derived part as it was (review finding 4): nothing is rebuilt, and the plan says so.
        var stale = new LoadedPartEdit([], [derived], LeaveDependents: true);
        Assert.Empty(stale.Rebuilt);
        Assert.Equal([derived], stale.Referencing);
        Assert.True(JsonSerializer.SerializeToNode(stale, AgentWritePreflight.Wire)!["leaveDependents"]!.GetValue<bool>());
        var with = JsonSerializer.SerializeToNode(edit, AgentWritePreflight.Wire)!;
        Assert.Equal(3, with["rebuildOrder"]!.AsArray().Count);
        Assert.Equal(edit.Rebuilt.Select(LoadedPartEdit.NameOf), with.Deserialize<LoadedPartEdit>(AgentWritePreflight.Wire)!.Rebuilt.Select(LoadedPartEdit.NameOf));
    }
}
