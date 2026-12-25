using System.Text.Json;
using SwAgent.Core.Ipc;
using SwAgent.Core.Safety;
using SwAgent.Win32.Files;
using SwAgent.Core.Timing;

namespace SwAgent.Host.Jobs;

internal sealed partial class AgentWriteAct
{
    // SPEC/11 §6.5: what a plan with a weaker recovery level keeps instead of the verified checkpoint, taken before the act's first
    // write. An unverified copy holds the unsaved state; a disk backup is the saved file, which the live edit and live save back up
    // themselves; none keeps nothing. A copy that fails stops the act before it writes, since the level was what the plan declared.
    private AgentUnverifiedCopy? TakeWeakerRecovery(OutputDirectory work, AgentDocumentState state, string? diskBackup)
    {
        using var phase = JobMeasurements.Phase("backup");
        switch (_plan.RecoveryLevel)
        {
            case null:
                return null;
            case RecoveryLevels.UnverifiedCopy:
                // An owned artifact's witness must not read SW-Agent's own copy save as an edit.
                var copy = UnverifiedLiveCopy.Save(_app, state, work.Path, RequireHolding, AgentDocuments.ArtifactCopyScope(state.DocumentRef));
                _result["unverifiedCopy"] = JsonSerializer.SerializeToNode(copy, Wire);
                report(new("backupRetained", copy.CopyPath,
                    "An unverified native copy of the live document was saved for manual recovery. It was not compared to the live model."));
                return copy;
            case RecoveryLevels.DiskBackup:
                if (_plan.Route == AgentWritePlan.LiveEdit && diskBackup is null)
                    throw new IOException("The live edit's disk backup, its only recovery, was not taken.");
                return null;
            case RecoveryLevels.None:
                report(new("recoveryLevel", state.Title, "Nothing could be captured: the untitled document has no saved file and no copy."));
                return null;
            default:
                throw new IOException($"The plan's recovery level '{_plan.RecoveryLevel}' has no act on this route.");
        }
    }

    // SPEC/11 §6.4 item 4: the health of the edited part, then of each referencing document in plan order: the parts and sub-assemblies
    // derived from it, then the referencing assemblies.
    private LoadedPartEdit.Health[] ReadLoadedHealth(AgentDocument live, LoadedPartEdit loaded) =>
        [LoadedPartEdit.ReadHealth(live.Model, cancel), .. ReadParentHealth(loaded)];

    private LoadedPartEdit.Health[] ReadParentHealth(LoadedPartEdit loaded)
    {
        var rows = new List<LoadedPartEdit.Health>();
        foreach (var parent in loaded.Referencing)
        {
            using var document = AgentDocuments.Resolve(_app, parent.DocumentRef);
            rows.Add(LoadedPartEdit.ReadHealth(document.Model, cancel));
        }
        return [.. rows];
    }
}
