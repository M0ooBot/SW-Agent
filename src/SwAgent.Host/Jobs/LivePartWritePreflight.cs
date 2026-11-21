using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Sta;

namespace SwAgent.Host.Jobs;

/// <summary>Holds one observed live object and detached solid across the bridge's approval interval.</summary>
internal sealed class LivePartWritePreflight(LivePartWritePlan plan, UiDocumentScope ui, UiDocument identity,
    UiSelection selection, LivePartState baseline) : IDisposable
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(11);
    [ThreadStatic]
    private static LivePartWritePreflight? pending;
    private readonly long _created = Stopwatch.GetTimestamp();

    internal LivePartState Baseline => baseline;
    private LivePartWritePlan Plan => plan;

    internal static JsonObject Inspect(LivePartWriteScope scope, AttachedInstance instance, DataRoot data,
        StaRunner sta, CancellationToken cancel)
    {
        var app = (ISldWorks)instance.App;
        if (InteractivePrecheck.FindBusy(app, instance.Pid) is { } busy)
            throw new WritePreflight.BusyException($"SolidWorks cannot be inspected right now: {busy}");
        RequireOwnership(scope, instance, cancel);
        var path = scope.Edit.Target;
        if (WritePreflight.Contains(data.Root, path))
            throw new IOException("A live write cannot target the private SW-Agent data root.");
        var disk = ReadFile(path);
        var scopeUi = new UiDocumentScope();
        LivePartState? before = null;
        try
        {
            var current = LivePartState.WithLive(app, path, model =>
            {
                var selected = UiSelection.Capture(scopeUi, model);
                RequireSoleActive(app, scopeUi, selected.Document);
                before = LivePartState.Capture(model, scope.Edit.Dimension, cancel,
                    allowCleanPendingRebuild: scope.PriorChangeId is null && !scope.Edit.SaveToCurrentPath);
                RequireSoleActive(app, scopeUi, selected.Document);
                return selected;
            });
            var archive = scope.PriorChangeId is null ? null : LivePartBackup.Read(data, scope);
            var bytes = archive is null ? checked(disk.Length * (scope.Edit.SaveToCurrentPath ? 5 : 3)) :
                checked(disk.Length * 5 + archive.Live.Length + archive.RestoreDisk.Length * 2);
            WritePreflight.RequireBackupCapability(data, ClosedStepAct.Identity(disk.Identity), bytes);
            if (archive is null)
            {
                var requestedLength = LivePartDimension.SameValue(before!.Metres, scope.Edit.Metres);
                if (scope.Edit.SaveToCurrentPath && (!requestedLength || !before.Dirty))
                    throw new IOException("The explicit save requires a dirty live part with the declared current driving length.");
                if (!scope.Edit.SaveToCurrentPath && requestedLength)
                    throw new IOException($"Dimension '{scope.Edit.Dimension}' already has the requested value.");
            }
            if (ReadFile(path) != disk)
                throw new IOException("The saved part changed during preflight.");
            var observed = new LivePartWritePlan(scope, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
                disk, before!.Metres, before.Dirty, archive?.RestoreDisk, archive?.Live, archive?.Metres, archive?.RestoreDirty ?? false);
            pending?.Dispose();
            pending = new(observed, scopeUi, current.Document, current, before);
            _ = ExpireAsync(sta, observed.Token);
            return new JsonObject
            {
                ["summary"] = "Observed one standalone live part and its current disk fingerprint.",
                ["livePartPlan"] = observed.ToJson(),
            };
        }
        catch
        {
            before?.Dispose();
            scopeUi.Dispose();
            throw;
        }
    }

    internal static LivePartWritePreflight Take(LivePartWritePlan approved)
    {
        if (pending is not { } candidate || candidate.Plan != approved)
            throw new IOException("The live preflight evidence no longer matches. Submit a fresh request.");
        pending = null;
        if (Stopwatch.GetElapsedTime(candidate._created) < Lifetime)
            return candidate;
        candidate.Dispose();
        throw new IOException("The live preflight evidence expired.");
    }

    internal void RequireUnchanged(ISldWorks app, ModelDoc2 model, CancellationToken cancel)
    {
        RequireCurrent(app, model);
        using var current = LivePartState.Capture(model, plan.Scope.Edit.Dimension, cancel,
            allowCleanPendingRebuild: baseline.RequiresPrivateRebuild);
        if (!baseline.SameLiveState(current, (PartDoc)model) || ReadFile(plan.Scope.Edit.Target) != plan.Disk)
            throw new IOException("The live or saved baseline changed since preflight.");
    }

    internal void RequireCurrent(ISldWorks app, ModelDoc2 model)
    {
        RequireSoleActive(app, ui, identity);
        var observed = UiSelection.Capture(ui, model);
        if (observed.Document != identity || !selection.Matches(ui, observed, model) || !model.Visible || model.IsOpenedReadOnly())
            throw new IOException("The approved live identity, activation or selection changed.");
    }

    internal static void RequireOwnership(LivePartWriteScope scope, AttachedInstance instance, CancellationToken cancel)
    {
        var app = (ISldWorks)instance.App;
        if (scope.Instance != new InstanceRef(instance.Pid, instance.Started) || app.RevisionNumber() != "34.0.0")
            throw new IOException("The standalone live part route requires the bound SolidWorks 2026 SP0 instance.");
        var ownership = WriteOwnership.Capture(instance, cancel);
        var target = DocumentWritePreflight.Classify([scope.Edit.Target], instance.Pid, ownership.Instances, ownership.Problems).Single();
        var inventory = ownership.Instances.Single(value => value.Pid == instance.Pid);
        if (ownership.Problems.Length != 0)
            throw new IOException(string.Join(" ", ownership.Problems));
        if (target.State != DocumentWritePreflight.State.Visible ||
            !PathIdentity.Comparer.Equals(target.SavedPath, scope.Edit.Target) ||
            inventory.Documents.Length != 1 ||
            DocumentWritePreflight.DescribeReferencingDocuments([target], inventory).Length != 0)
            throw new IOException($"This route requires one independently owned, active saved part. Observed {target.Display}.");
        _ = WritePreflight.ResolveDeclaredPath(scope.Edit.Target, "The approved open part");
    }

    internal static WriteFileState ReadFile(string path)
    {
        var state = FileFingerprint.Read(path);
        return new(StepOutputInventory.Wire(state.Identity), state.Length, state.Sha256);
    }

    internal static void RequireReleased(LivePartWriteScope scope, AttachedInstance instance)
    {
        var observations = WriteOwnership.Capture(instance, CancellationToken.None);
        var target = DocumentWritePreflight.Classify([scope.Edit.Target], instance.Pid, observations.Instances,
            observations.Problems).Single();
        if (target.State != DocumentWritePreflight.State.Closed || observations.Problems.Length != 0)
            throw new IOException($"The target is unavailable after releasing the approved window. Observed {target.Display}.");
    }

    private static void RequireSoleActive(ISldWorks app, UiDocumentScope ui, UiDocument identity)
    {
        if (ui.Inventory(app) is not [var open] || open != identity || ui.Active(app) != identity)
            throw new IOException("The approved target must remain the only open document and active.");
    }

    private static async Task ExpireAsync(StaRunner sta, string token)
    {
        await Task.Delay(Lifetime).ConfigureAwait(false);
        try
        {
            await sta.RunAsync(() =>
            {
                if (pending is { } entry && entry.Plan.Token == token)
                {
                    pending = null;
                    entry.Dispose();
                }
            }).ConfigureAwait(false);
        }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        baseline.Dispose();
        ui.Dispose();
    }
}
