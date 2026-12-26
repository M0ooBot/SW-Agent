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
    UiSelection selection, LivePartState baseline, LivePartBystander? bystander) : IDisposable
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(11);
    [ThreadStatic]
    private static LivePartWritePreflight? pending;
    private readonly long _created = Stopwatch.GetTimestamp();

    internal LivePartState Baseline => baseline;
    private LivePartWritePlan Plan => plan;

#if LIVE_PART_WRITE_RELEASE
    internal static bool StableRelease => true;
#else
    internal static bool StableRelease => false;
#endif
#if LIVE_PART_SAVE_RELEASE
    internal static bool StableReleaseSave => true;
#else
    internal static bool StableReleaseSave => false;
#endif

    internal static JsonObject Inspect(LivePartWriteScope scope, AttachedInstance instance, DataRoot data,
        StaRunner sta, CancellationToken cancel)
    {
        var app = (ISldWorks)instance.App;
        if (InteractivePrecheck.FindBusy(app, instance.Pid) is { } busy)
            throw new WritePreflight.BusyException($"SolidWorks cannot be inspected right now: {busy}");
        if (StableRelease && scope.Edit.SaveToCurrentPath && !StableReleaseSave)
            throw new IOException("Explicit save of the open part is unavailable in this worker.");
        RequireOwnership(scope, instance, cancel);
        var path = scope.Edit.Target;
        if (WritePreflight.Contains(data.Root, path))
            throw new IOException("A live write cannot target the private SW-Agent data root.");
        var disk = ReadFile(path);
        if (scope.InterruptedOriginalDisk is { } original &&
            (!StableRelease || original != disk))
            throw new IOException("The interrupted edit no longer has its exact original saved file.");
        var upgrade = scope.OpenUpgrade;
        var version = upgrade is null ? (NativePartVersion?)null : WritePreflight.ReadVersion(app, path, cancel);
        if (scope.PriorChangeId is null && version is { IsCurrent: true } currentVersion)
        {
            OpenPartVersionRead.RequireActive(app, path);
            if (ReadFile(path) != disk)
                throw new IOException("The already-current saved part changed during inspection.");
            return OpenPartVersionRead.Report(path, disk, currentVersion, upgrade!.DryRun);
        }
        var scopeUi = new UiDocumentScope();
        LivePartState? before = null;
        LivePartBystander? other = null;
        try
        {
            var current = LivePartState.WithLive(app, path, model =>
            {
                var selected = UiSelection.Capture(scopeUi, model);
                var unrelated = scopeUi.Inventory(app).Where(document => document != selected.Document).ToArray();
                if (AllowsBystander(scope) && unrelated is [var separate])
                {
                    if (string.Equals(Path.GetFileNameWithoutExtension(selected.Document.Title),
                        Path.GetFileNameWithoutExtension(separate.Title), StringComparison.OrdinalIgnoreCase))
                        throw new IOException("The two open parts do not have distinct titles for a later restore.");
                    other = LivePartBystander.Capture(app, scopeUi, separate, disk, cancel);
                }
                RequireInventory(app, scopeUi, selected.Document, other);
                before = LivePartState.Capture(model, scope.Edit.Dimension, cancel,
                    allowCleanPendingRebuild: upgrade is null && scope.PriorChangeId is null && !scope.Edit.SaveToCurrentPath,
                    compareStrict: StableRelease || upgrade is not null);
                if (upgrade is not null && before.Dirty)
                    throw new IOException("The older open version target must have a clean, fully rebuilt live model.");
                if (scope.InterruptedOriginalDisk is null)
                    RequireObservedDirty(scope, model, before, disk);
                RequireInventory(app, scopeUi, selected.Document, other);
                return selected;
            });
            var archive = scope.PriorChangeId is null ? null : LivePartBackup.Read(data, scope);
            if (StableRelease || upgrade is not null)
            {
                if (archive is null && !scope.Edit.SaveToCurrentPath && before!.Dirty)
                    throw new IOException("The standalone edit requires a clean baseline and leaves the saved part unchanged.");
                if (before!.RequiresPrivateRebuild && other is not null)
                    throw new IOException("A pending-rebuild source requires an otherwise empty standalone session.");
                if (archive is not null && (archive.ExpectedResultSha256 is not { } recorded || !before!.MatchesNativeContent(recorded) ||
                    archive.ExpectedResultDirty != before.Dirty || archive.ExpectedResultDiskSha256 != disk.Sha256))
                    throw new IOException("The live part no longer matches the result of the selected change. Its recovery archives remain available.");
            }
            if (scope.InterruptedOriginalDisk is not null)
            {
                if (archive?.ExpectedResultSha256 is not { } expected || !before!.Dirty ||
                    !LivePartDimension.SameValue(before.Metres, scope.Edit.Metres))
                    throw new IOException("The interrupted edit did not leave the exact replayable result. Its recovery archives remain available.");
                LivePartReleaseWitness.Observe(app, path, scope.Edit.Dimension, scope.PriorChangeId!, expected, disk, cancel,
                    recoveryOnly: true);
            }
            var bytes = archive is null ? checked(disk.Length * (scope.Edit.SaveToCurrentPath ? 5 : 3)) :
                checked(disk.Length * 5 + archive.Live.Length + archive.RestoreDisk.Length * 2);
            WritePreflight.RequireBackupCapability(data, ClosedStepAct.Identity(disk.Identity), bytes);
            if (archive is null && upgrade is null)
            {
                var requestedLength = LivePartDimension.SameValue(before!.Metres, scope.Edit.Metres);
                if (scope.Edit.SaveToCurrentPath && (!requestedLength || !before.Dirty))
                    throw new IOException("The explicit save requires a dirty live part with the declared current driving length.");
                if (!scope.Edit.SaveToCurrentPath && requestedLength)
                    throw new IOException($"Dimension '{scope.Edit.Dimension}' already has the requested value.");
            }
            if (ReadFile(path) != disk)
                throw new IOException("The saved part changed during preflight.");
            if (upgrade?.DryRun == true)
            {
                before!.Dispose();
                scopeUi.Dispose();
                return OpenPartVersionRead.Report(path, disk, version!.Value, dryRun: true);
            }
            var observed = new LivePartWritePlan(scope, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
                disk, before!.Metres, before.Dirty, archive?.RestoreDisk, archive?.Live, archive?.Metres, archive?.RestoreDirty ?? false,
                DiskVersion: version, RestoreSavedVersion: archive?.DiskSavedVersion);
            pending?.Dispose();
            pending = new(observed, scopeUi, current.Document, current, before, other);
            _ = ExpireAsync(sta, observed.Token);
            return new JsonObject
            {
                ["summary"] = "Observed one standalone live part and its current disk fingerprint.",
                ["livePartPlan"] = observed.ToJson(),
            };
        }
        catch
        {
            try { other?.Dispose(); }
            finally
            {
                before?.Dispose();
                scopeUi.Dispose();
            }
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
            allowCleanPendingRebuild: baseline.RequiresPrivateRebuild, compareStrict: StableRelease || plan.Scope.OpenUpgrade is not null);
        if (!baseline.SameLiveState(current, (PartDoc)model) || ReadFile(plan.Scope.Edit.Target) != plan.Disk)
            throw new IOException("The live or saved baseline changed since preflight.");
        RequireObservedDirty(plan.Scope, model, current, plan.Disk);
    }

    private static void RequireObservedDirty(LivePartWriteScope scope, ModelDoc2 model, LivePartState state, WriteFileState disk)
    {
        if (!StableRelease || !state.Dirty)
            return;
        if (scope.PriorChangeId is { } prior)
            LivePartReleaseWitness.Require(model, prior);
        else if (scope.Edit.SaveToCurrentPath)
            LivePartReleaseWitness.RequireForSave(model, state, disk);
    }

    internal void RequireCurrent(ISldWorks app, ModelDoc2 model)
    {
        RequireInventory(app, ui, identity, bystander);
        bystander?.RequireCurrent(ui);
        var observed = UiSelection.Capture(ui, model);
        if (observed.Document != identity || !selection.Matches(ui, observed, model) || !model.Visible || model.IsOpenedReadOnly())
            throw new IOException("The approved live identity, activation or selection changed.");
    }

    internal void RequireReleasedInventory(ISldWorks app)
    {
        RequireInventory(app, ui, null, bystander);
        bystander?.RequireCurrent(ui);
    }

    internal bool TargetIsStillOpen(ISldWorks app) =>
        ui.Inventory(app).Any(document => PathIdentity.Comparer.Equals(document.Path, plan.Scope.Edit.Target));

    internal void RequireReopenedInventory(ISldWorks app, ModelDoc2 reopened)
    {
        RequireInventory(app, ui, ui.Identify(reopened), bystander);
        bystander?.RequireCurrent(ui);
    }

    internal void ReportBystanderChanges(Action<JobFinding> report, CancellationToken cancel)
    {
        if (bystander is null)
            return;
        try { bystander.ReportChanges(ui, report, cancel); }
        catch (Exception ex) when (ex is IOException or System.Runtime.InteropServices.COMException)
        {
            report(new("coverageLost", bystander.Identity.Path,
                $"The independent part's final observation is incomplete. {ex.Message}"));
        }
    }

    internal static void RequireOwnership(LivePartWriteScope scope, AttachedInstance instance, CancellationToken cancel)
    {
        var app = (ISldWorks)instance.App;
        if (scope.Instance != new InstanceRef(instance.Pid, instance.Started) || !StepRevisionQualification.AllowsCapability(app.RevisionNumber(), LivePartWriteScope.Capability))
            throw new IOException("The standalone live part route requires the bound SolidWorks 2026 SP0 instance.");
        var ownership = WriteOwnership.Capture(instance, cancel);
        var target = DocumentWritePreflight.Classify([scope.Edit.Target], instance.Pid, ownership.Instances, ownership.Problems).Single();
        var inventory = ownership.Instances.Single(value => value.Pid == instance.Pid);
        if (ownership.Problems.Length != 0)
            throw new IOException(string.Join(" ", ownership.Problems));
        var eligibleInventory = inventory.Documents.Length == 1 || AllowsBystander(scope) && inventory.Documents.Length == 2 &&
            inventory.Documents.All(document => document.Visible && Path.IsPathFullyQualified(document.Path) &&
                string.Equals(Path.GetExtension(document.Path), ".sldprt", StringComparison.OrdinalIgnoreCase));
        if (target.State != DocumentWritePreflight.State.Visible ||
            !PathIdentity.Comparer.Equals(target.SavedPath, scope.Edit.Target) ||
            !eligibleInventory ||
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

    private static bool AllowsBystander(LivePartWriteScope scope) =>
        !scope.Edit.SaveToCurrentPath && scope.InterruptedOriginalDisk is null;

    private static void RequireInventory(ISldWorks app, UiDocumentScope ui, UiDocument? target, LivePartBystander? bystander)
    {
        var open = ui.Inventory(app);
        var expected = (target is null ? 0 : 1) + (bystander is null ? 0 : 1);
        if (open.Length != expected || (bystander is not null && !open.Contains(bystander.Identity)) ||
            (target is not null && (!open.Contains(target) || ui.Active(app) != target)))
            throw new IOException("The approved open-document inventory or active target changed.");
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
        try { bystander?.Dispose(); }
        finally
        {
            baseline.Dispose();
            ui.Dispose();
        }
    }
}
