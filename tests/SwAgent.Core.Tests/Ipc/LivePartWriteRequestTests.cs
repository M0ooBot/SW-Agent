using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Core.Tests.Ipc;

public sealed class LivePartWriteRequestTests
{
    private const string Part = @"C:\models\open-part.SLDPRT";
    private const string Change = "c_01M7Y8RWXCNDF2ENQG4FWRFX7Y";
    private static readonly InstanceRef Instance = new(42, DateTimeOffset.UnixEpoch);
    private static readonly LivePartDimensionEdit Edit = new(Part, "D1@Boss-Extrude1", 0.022);
    private static readonly WriteFileState Disk = new(new(1, 2, 3), 1100, new string('A', 64));

    [Fact]
    public void Only_the_reviewed_kit_body_binds()
    {
        var valid = Snippet(LivePartDimensionEdit.Code, [Part]);
        var inspection = DocumentWriteInspection.Bind(valid, CallerInfo.Windows, null);
        Assert.Equal(Edit, LivePartDimensionEdit.Bind(valid, inspection));

        var rawSave = Snippet(LivePartDimensionEdit.Code + " ctx.App.ActiveDoc.Save3(0, ref e, ref w);", [Part]);
        Assert.Null(LivePartDimensionEdit.Bind(rawSave, inspection));
    }

    [Fact]
    public void Explicit_open_save_is_a_file_modification_and_never_uses_the_memory_grant()
    {
        var save = Snippet(LivePartDimensionEdit.SaveCode, [Part], "modifies-models");
        var approval = DocumentWriteInspection.Bind(save, CallerInfo.Windows, null);
        Assert.Equal(Edit with { SaveToCurrentPath = true }, LivePartDimensionEdit.Bind(save, approval));

        var memory = Snippet(LivePartDimensionEdit.SaveCode, [Part]);
        Assert.Null(LivePartDimensionEdit.Bind(memory, DocumentWriteInspection.Bind(memory, CallerInfo.Windows, null)));

        var assembly = Snippet(LivePartDimensionEdit.SaveCode, [@"C:\models\assembly.SLDASM"], "modifies-models");
        Assert.Null(LivePartDimensionEdit.Bind(assembly, DocumentWriteInspection.Bind(assembly, CallerInfo.Windows, null)));
    }

    [Theory]
    [InlineData("doc:Part1")]
    [InlineData(@"C:\models\other.SLDASM")]
    public void Refuses_unsupported_target_identities_for_the_reviewed_body(string target)
    {
        var snippet = Snippet(LivePartDimensionEdit.Code, [target]);
        var inspection = DocumentWriteInspection.Bind(snippet, CallerInfo.Windows, null);
        Assert.Throws<ArgumentException>(() => LivePartDimensionEdit.Bind(snippet, inspection));
    }

    [Fact]
    public void Restore_approval_hash_binds_both_observed_archives()
    {
        var live = new WriteFileState(new(1, 4, 5), 1200, new string('B', 64));
        var scope = new LivePartWriteScope(Instance, Edit, "c_01M7Y8AA3Y6ASY1TV5N3MY9Y68", new string('C', 64), new string('E', 64));
        var plan = new LivePartWritePlan(scope, new string('D', 64), Disk, 0.022, true, Disk, live, 0.020, false);
        var request = new LivePartWriteRequest(Change, "session", Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan);
        Assert.Equal(request, LivePartWriteRequest.Parse(request.ToPayload()));

        var tampered = JsonNode.Parse(request.ToPayload().GetRawText())!;
        tampered[LivePartWriteRequest.ApprovalField]!["restoreMetres"] = 0.025;
        Assert.Throws<ArgumentException>(() => LivePartWriteRequest.Parse(JsonSerializer.SerializeToElement(tampered)));
    }

    [Fact]
    public void Interrupted_standalone_restore_binds_the_exact_original_file_and_requires_an_observed_dirty_result()
    {
        var hash = new string('A', 64);
        var scope = new LivePartWriteScope(Instance, Edit, "c_01M7Y8AA3Y6ASY1TV5N3MY9Y68", hash, hash,
            InterruptedOriginalDisk: Disk);
        var plan = new LivePartWritePlan(scope, hash, Disk, .022, true, Disk, Disk, .020);
        var request = new LivePartWriteRequest(Change, "session", Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan);
        Assert.Equal(request, LivePartWriteRequest.Parse(request.ToPayload()));

        Assert.Throws<ArgumentException>(() => LivePartWritePlan.Read((plan with { Dirty = false }).ToJson()));
        Assert.Throws<ArgumentException>(() => LivePartWritePlan.Read((plan with
        {
            Disk = Disk with { Identity = new(1, 2, 4) },
        }).ToJson()));
    }

    [Fact]
    public void Loaded_child_approval_binds_the_parent_and_sibling_and_cannot_fall_back_to_standalone_restore()
    {
        var hash = new string('A', 64);
        var parent = new LivePartLoadedParent(@"C:\models\assembly.SLDASM", Disk with { Identity = new(1, 9, 10) },
            hash, 10, hash, @"C:\models\other.SLDPRT", Disk with { Identity = new(1, 7, 8) }, hash, 11, .030);
        var scope = new LivePartWriteScope(Instance, Edit, "c_01M7Y8AA3Y6ASY1TV5N3MY9Y68", hash, hash, parent.Path);
        var plan = new LivePartWritePlan(scope, hash, Disk, .022, true, Disk, Disk, .030, LoadedParent: parent);
        var request = new LivePartWriteRequest(Change, "session", Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan);
        Assert.Equal(request, LivePartWriteRequest.Parse(request.ToPayload()));

        var tampered = JsonNode.Parse(request.ToPayload().GetRawText())!;
        tampered[LivePartWriteRequest.ApprovalField]!["loadedParent"]!["siblingMetres"] = .025;
        Assert.Throws<ArgumentException>(() => LivePartWriteRequest.Parse(JsonSerializer.SerializeToElement(tampered)));
        Assert.Throws<ArgumentException>(() => LivePartWritePlan.Read((plan with { LoadedParent = null }).ToJson()));
        Assert.Throws<ArgumentException>(() => LivePartWritePlan.Read((plan with
        {
            LoadedParent = parent with { SiblingPath = Part },
        }).ToJson()));
    }

    [Fact]
    public void Loaded_release_checkpoint_requires_the_exact_approved_dirty_to_clean_transition()
    {
        var hash = new string('A', 64);
        var parent = new LivePartLoadedParent(@"C:/models/assembly", Disk with { Identity = new(1, 9, 10) },
            hash, 114, hash, @"C:/models/sibling", Disk with { Identity = new(1, 7, 8) }, hash, 108, .030);
        var priorScope = new LivePartWriteScope(Instance, Edit, "c_01M7Y8AA3Y6ASY1TV5N3MY9Y68", hash, hash, parent.Path);
        var stopped = new LivePartWritePlan(priorScope, hash, Disk, .022, true, Disk, Disk, .030, LoadedParent: parent);
        var approved = new LivePartWriteRequest(Change, "session", Guid.NewGuid().ToString("N"), hash, stopped);
        var checkpoint = new LoadedChildReleaseCheckpoint(Change, approved.PlanHash, hash, hash, Instance, Edit.Target, Disk,
            parent, .030, .022, 108, hash, 123L);

        Assert.Equal(checkpoint, LoadedChildReleaseCheckpoint.Parse(checkpoint.ToBytes(), approved));
        Assert.Throws<ArgumentException>(() => LoadedChildReleaseCheckpoint.Parse(
            (checkpoint with { Parent = parent with { Stamp = 115 } }).ToBytes(), approved));
        Assert.Throws<ArgumentException>(() => LoadedChildReleaseCheckpoint.Parse(
            (checkpoint with { Parent = checkpoint.Parent with { SiblingStamp = 109 } }).ToBytes(), approved));
        Assert.Throws<ArgumentException>(() => LoadedChildReleaseCheckpoint.Parse(
            (checkpoint with { PreviousMetres = .025 }).ToBytes(), approved));
        Assert.Throws<ArgumentException>(() => LoadedChildReleaseCheckpoint.Parse(
            checkpoint.ToBytes(), approved with { Plan = stopped with { RestoreDirty = true } }));
        Assert.Throws<ArgumentException>(() => LoadedChildReleaseCheckpoint.Parse(
            checkpoint.ToBytes(), approved with { Plan = stopped with { Scope = priorScope with { LoadedReleaseHash = hash } } }));
    }

    [Fact]
    public void Clear_loaded_parent_is_hash_bound_for_forward_and_ineligible_for_restore()
    {
        var hash = new string('A', 64);
        var parent = new LivePartLoadedParent(@"C:\models\assembly.SLDASM", Disk with { Identity = new(1, 9, 10) },
            hash, 55, hash, @"C:\models\sibling.SLDPRT", Disk with { Identity = new(1, 7, 8) }, hash, 100, .030);
        var dirtyForward = new LivePartWritePlan(new(Instance, Edit), hash, Disk, .020, false, LoadedParent: parent);
        var clearForward = dirtyForward with { LoadedParent = parent with { SaveFlagClear = true } };
        Assert.Equal(dirtyForward, LivePartWritePlan.Read(dirtyForward.ToJson()));
        Assert.False(dirtyForward.ToJson()["loadedParent"]!.AsObject().ContainsKey("saveFlagClear"));
        Assert.True(clearForward.ToJson()["loadedParent"]!["saveFlagClear"]!.GetValue<bool>());
        Assert.NotEqual(dirtyForward.ComputeHash(), clearForward.ComputeHash());
        var request = new LivePartWriteRequest(Change, "session", Guid.NewGuid().ToString("N"), clearForward.ComputeHash(), clearForward);
        Assert.Equal(request, LivePartWriteRequest.Parse(request.ToPayload()));
        Assert.Throws<ArgumentException>(() => LivePartWriteRequest.Parse((request with { Plan = dirtyForward }).ToPayload()));

        var restoreScope = new LivePartWriteScope(Instance, Edit, "c_01M7Y8AA3Y6ASY1TV5N3MY9Y68", hash, hash, parent.Path);
        var restore = new LivePartWritePlan(restoreScope, hash, Disk, .022, true, Disk, Disk, .020,
            LoadedParent: clearForward.LoadedParent);
        Assert.Throws<ArgumentException>(() => LivePartWritePlan.Read(restore.ToJson()));
    }

    private static JsonElement Snippet(string code, string[] targets, string effect = "edits-open-document") => JsonSerializer.SerializeToElement(new
    {
        code,
        purpose = "Change the live extrusion length",
        effects = effect,
        targets,
        @params = new { dimension = Edit.Dimension, metres = Edit.Metres },
    });
}
