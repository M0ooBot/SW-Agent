using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Sta;

namespace SwAgent.Host.Jobs;

internal static class PairedStandalonePreflight
{
    internal static JsonObject Inspect(PairedStandaloneScope scope, AttachedInstance instance, DataRoot data,
        StaRunner sta, HiddenDoc<ModelDoc2>? recoveryReads, CancellationToken cancel)
    {
        var observation = PairedStandaloneObservation.Open(scope, instance, cancel);
        var offered = false;
        try
        {
            var current = observation.Read(cancel);
            if (scope.InterruptedFirstMember != true)
                observation.RequireDirtyCoverage(scope.PriorChangeId, current);
            PairedStandaloneDesired[]? desired = null;
            if (scope.PriorChangeId is { } prior)
            {
                using var directory = ClosedFileSetRecovery.OpenGroup(data, prior);
                var archive = PairedStandaloneBackup.Read(directory, prior, scope.PriorPlanHash!, scope.PriorManifestHash!,
                    scope.Instance, [scope.Edit.First, scope.Edit.Second]);
                if (archive.Parts.Where((_, index) => archive.PredecessorEndpoint(scope, index) !=
                        new PairedStandaloneRestore.Observed(current[index].Disk,
                            new(current[index].ContentSha256, current[index].Metres, current[index].Dirty))).Any())
                    throw new IOException("The paired parts no longer match the exact selected change's verified live and saved results.");
                if (scope.InterruptedFirstMember == true)
                {
                    if (recoveryReads is null || !current[0].Dirty || current[1].Dirty ||
                        archive.Parts.Any(member => member.LiveModel.Dirty))
                        throw new IOException("The interrupted edit requires the exact verified first result and untouched clean second part.");
                    for (var index = 0; index < current.Length; index++)
                    {
                        var part = archive.Parts[index];
                        var expected = archive.PredecessorEndpoint(scope, index).Model;
                        using var visible = LivePartState.Capture(observation.Model(index), part.Dimension, cancel,
                            compareStrict: true, compareBodyName: true);
                        if (PairedStandaloneModelState.Read(visible) != expected)
                            throw new IOException("The exact paired part changed during fresh recovery observation.");
                        var leaf = index == 0 ? PairedStandaloneBackup.ExpectedLeaf(index) : PairedStandaloneBackup.LiveLeaf(index);
                        var file = index == 0 ? part.ExpectedNative! : part.Live;
                        PairedStandaloneBodyWitness.RequireArchive(directory, leaf, file, part.Dimension, expected, recoveryReads,
                            partDoc => !visible.GeometryChanged(partDoc), cancel);
                        observation.RequireBound(cancel);
                    }
                }
                desired = archive.Parts.Select(part => new PairedStandaloneDesired(part.Saved, part.Live, part.LiveModel.Metres,
                    part.LiveModel.Dirty, part.LiveModel.ContentSha256)).ToArray();
            }
            else if (LivePartDimension.SameValue(current[0].Metres, scope.Edit.First.Metres) ||
                LivePartDimension.SameValue(current[1].Metres, scope.Edit.Second.Metres))
                throw new IOException("The qualified paired edit requires a dimension change in both parts.");
            if (!observation.Read(cancel).SequenceEqual(current))
                throw new IOException("The exact paired baseline changed during preflight.");
            var plan = new PairedStandaloneWritePlan(scope, Guid.NewGuid().ToString("N"), observation.ActiveTarget, current, desired);
            var evidence = plan.ToJson();
            _ = PairedStandaloneWritePlan.Read(evidence);
            observation.Offer(plan, sta);
            offered = true;
            return new JsonObject
            {
                ["summary"] = "Bound the exact two standalone part windows and their unchanged saved files.",
                [PairedStandaloneWriteRequest.ApprovalField] = evidence,
            };
        }
        finally
        {
            if (!offered)
                observation.DisposeUnlessRetained();
        }
    }
}
