using System.Text.Json;
using SwAgent.Core.Ipc;
using SwAgent.Core.Safety;
using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>
/// The worker side of the two live-route gaps the SPEC/11 S6 acceptance found:
/// <list type="bullet">
/// <item>Issue #64: a part the assembly loads that a live assembly edit changed is reloaded only when its state before the edit was its
/// saved file; the refusal carries <c>scope.assembly-edit-loaded-part</c>, says what was and was not restored, keeps the failure that
/// ended the act, and has no relaxed path at this site where the mode waives scope rules.</item>
/// <item>S6 finding 2: the documents derived from an edited loaded part are found through the open documents' dependencies,
/// transitively and nearest first, and are rebuilt (parts) and compared like the referencing assemblies.</item>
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

    [Fact]
    public void The_refusal_names_the_rule_what_was_restored_what_was_not_and_the_other_failure()
    {
        var other = new IOException("The live assembly edit did not preserve the protected existing state; see the recorded differences.");
        var refusal = AgentWriteAct.LoadedPartRefusal(["'block.SLDPRT' (dimensions: position 0 value differs by 0.015)", "'pin.SLDPRT' (a sketch)"],
            ["'block.SLDPRT'"], ["'pin.SLDPRT' (it had unsaved changes before the edit, which no copy holds, and a reload would discard those too)"],
            other, waivable: null);

        Assert.Equal(SafetyRules.ScopeAssemblyEditLoadedPart, SafetyRules.RuleOf(refusal));
        Assert.False(SafetyRules.HasNoRelaxedPath(refusal));
        Assert.Same(other, refusal.InnerException);
        Assert.Contains("Restored: 'block.SLDPRT'", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Not restored: 'pin.SLDPRT'", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Also: The live assembly edit did not preserve", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_protected_document_check_itself_is_not_repeated_and_Ask_or_Auto_mark_no_relaxed_path_here()
    {
        var found = SafetyRules.Attach(new IOException("The live assembly edit changed the protected document 'block.SLDPRT': d."),
            SafetyRules.ScopeAssemblyEditLoadedPart);
        var refusal = AgentWriteAct.LoadedPartRefusal(["'block.SLDPRT' (d)"], ["'block.SLDPRT'"], [], found, ["proof", "scope", "backup"]);

        Assert.DoesNotContain("Also:", refusal.Message, StringComparison.Ordinal);
        Assert.True(SafetyRules.HasNoRelaxedPath(refusal));
        Assert.Equal(SafetyRules.ScopeAssemblyEditLoadedPart, JobErrors.Classify(refusal, false, false).RuleId);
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

        Assert.Equal([derived, sub, mirror], LoadedPartEdit.Closure(block, nodes));
        Assert.Empty(LoadedPartEdit.Closure(@"C:\m\unrelated.SLDPRT", nodes));
    }

    [Fact]
    public void Dependent_parts_are_rebuilt_before_the_referencing_assemblies_and_every_one_may_turn_dirty()
    {
        var holder = State(@"C:\m\holder.SLDASM", type: 2, visible: true);
        var derived = State(@"C:\m\derived.SLDPRT");
        var sub = State(@"C:\m\sub.SLDASM", type: 2);
        var edit = new LoadedPartEdit([holder], [derived, sub]);

        Assert.Equal([derived, sub, holder], edit.Referencing);
        Assert.Equal([derived, holder], edit.Rebuilt);
        Assert.Equal([holder], new LoadedPartEdit([holder]).Rebuilt);
    }

    [Fact]
    public void A_plan_without_dependents_keeps_its_evidence_unchanged()
    {
        var holder = State(@"C:\m\holder.SLDASM", type: 2, visible: true);
        var without = JsonSerializer.SerializeToNode(new LoadedPartEdit([holder]), AgentWritePreflight.Wire)!.AsObject();
        Assert.False(without.ContainsKey("dependents"));
        var with = JsonSerializer.SerializeToNode(new LoadedPartEdit([holder], [State(@"C:\m\derived.SLDPRT")]), AgentWritePreflight.Wire)!;
        Assert.Single(with["dependents"]!.AsArray());
        Assert.Equal(new LoadedPartEdit([holder], [State(@"C:\m\derived.SLDPRT")]).Rebuilt.Length,
            with.Deserialize<LoadedPartEdit>(AgentWritePreflight.Wire)!.Rebuilt.Length);
    }
}
