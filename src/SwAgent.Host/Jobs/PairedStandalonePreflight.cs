using System.Text.Json.Nodes;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Host.Connection;
using SwAgent.Host.Sta;

namespace SwAgent.Host.Jobs;

internal static class PairedStandalonePreflight
{
    internal static JsonObject Inspect(PairedStandaloneScope scope, AttachedInstance instance, DataRoot data,
        StaRunner sta, CancellationToken cancel)
    {
        var observation = PairedStandaloneObservation.Open(scope, instance, cancel);
        var offered = false;
        try
        {
            var current = observation.Read(cancel);
            observation.RequireDirtyCoverage(scope.PriorChangeId, current);
            PairedStandaloneDesired[]? desired = null;
            if (scope.PriorChangeId is { } prior)
            {
                using var directory = ClosedFileSetRecovery.OpenGroup(data, prior);
                var archive = PairedStandaloneBackup.Read(directory, prior, scope.PriorPlanHash!, scope.PriorManifestHash!,
                    scope.Instance, [scope.Edit.First, scope.Edit.Second]);
                if (archive.Parts.Where((saved, index) => saved.Disk != current[index].Disk ||
                        saved.ExpectedResult != new PairedStandaloneModelState(current[index].ContentSha256,
                            current[index].Metres, current[index].Dirty)).Any())
                    throw new IOException("The paired parts no longer match the exact selected change's verified live and saved results.");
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
