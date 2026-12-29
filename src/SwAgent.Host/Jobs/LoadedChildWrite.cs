using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Sta;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>Prepares the exact component-only target, protected parent and untouched sibling for the approved edit.</summary>
internal sealed partial class LoadedChildWrite(LivePartWritePlan plan, UiDocumentScope identities, UiSelection selection,
    UiDocument childId, UiDocument siblingId, LivePartState childBaseline, LivePartState siblingBaseline) : IDisposable
{
    [ThreadStatic] private static LoadedChildWrite? _pending;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(11);
    private readonly long _opened = Stopwatch.GetTimestamp();

    internal static JsonObject? Inspect(LivePartWriteScope scope, AttachedInstance instance, DataRoot data, StaRunner sta,
        CancellationToken cancel)
    {
        var edit = scope.Edit;
        if (edit.SaveToCurrentPath || edit.Dimension != LivePartLoadedParent.Dimension ||
            scope.PriorChangeId is not null && scope.PriorLoadedParent is null)
            return null;
        if (InteractivePrecheck.FindBusy((ISldWorks)instance.App, instance.Pid) is { } busy)
            throw new WritePreflight.BusyException($"SolidWorks cannot be inspected right now: {busy}");
        var ownership = WriteOwnership.Capture(instance, cancel);
        if (LiveAssemblyWriteScope.DiscoverLoadedChild(edit.Target, instance, ownership) is not { } loaded)
        {
            if (scope.PriorLoadedParent is not null)
                throw new IOException($"The protected loaded parent '{scope.PriorLoadedParent}' is no longer attached.");
            return null;
        }
        if (scope.PriorLoadedParent is { } priorParent && !PathIdentity.Comparer.Equals(priorParent, loaded.Parent))
            throw new IOException($"The original protected parent '{priorParent}' must remain active and loaded.");
        if (new[] { edit.Target, loaded.Parent, loaded.Sibling }.Any(path => WritePreflight.Contains(data.Root, path)))
            throw new IOException("A loaded-child edit cannot use SW-Agent's private data root.");
        using var recovery = scope.LoadedReleaseHash is null ? null : LoadedChildReleaseRecovery.Open(data, scope);
        var app = (ISldWorks)instance.App;
        var owned = new LiveAssemblyWriteScope(loaded.Parent, edit.Target, loaded.Sibling, instance);
        return owned.WithOwnedAssembly((parent, child, sibling) =>
        {
            var ui = new UiDocumentScope();
            LivePartState? targetState = null;
            LivePartState? siblingState = null;
            try
            {
                var parentState = LoadedAssemblyRestoreEvidence.ReadParent(parent, loaded.Parent, cancel);
                if (!parentState.Dirty && scope.PriorChangeId is not null)
                    throw new IOException($"The prior loaded edit no longer has the referencing parent '{loaded.Parent}' in its verified dirty state.");
                if (recovery is null)
                    RequireParentRebuilt(parent, loaded.Parent);
#if DEBUG && !LOADED_CHILD_FORWARD_CANDIDATE
                if (scope.PriorChangeId is null)
                    throw new IOException($"The referencing parent '{loaded.Parent}' has no independently verified native restore route in this worker.");
#endif
                UiSelection selected;
                try { selected = UiSelection.Capture(ui, parent); }
                catch (InvalidOperationException error)
                {
                    throw new IOException($"The loaded-child edit cannot preserve the current selection in '{loaded.Parent}'.", error);
                }
                var childIdentity = ui.Identify(child);
                var siblingIdentity = ui.Identify(sibling);
                var disk = LivePartWritePreflight.ReadFile(edit.Target);
                var siblingDisk = LivePartWritePreflight.ReadFile(loaded.Sibling);
                targetState = Capture(child, cancel);
                siblingState = Capture(sibling, cancel);
                if (siblingState.Dirty)
                    throw new IOException($"The untouched component '{loaded.Sibling}' must be clean.");
                recovery?.RequireOriginal(parent, child, targetState, cancel);
                var mate = recovery?.Proof.Parent.MateSha256 ??
                    ReadMate(parent, edit.Target, targetState.Metres, loaded.Sibling, siblingState.Metres);
                var observation = new LivePartLoadedParent(loaded.Parent, parentState.Disk, parentState.ContentSha256,
                    parentState.Stamp, mate, loaded.Sibling, siblingDisk, siblingState.NativeContentSha256(),
                    sibling.GetUpdateStamp(), siblingState.Metres, SaveFlagClear: !parentState.Dirty);
                var archive = scope.PriorChangeId is null ? null : LivePartBackup.Read(data, scope);
                if (archive is null)
                {
                    if (targetState.Dirty || LivePartDimension.SameValue(targetState.Metres, edit.Metres))
                        throw new IOException($"'{edit.Target}' must be clean and have a different driving length before the loaded edit.");
                }
                else
                {
                    if ((recovery?.Proof.Parent ?? archive.ExpectedLoadedParent) != observation ||
                        archive.ExpectedResultSha256 is not { } recorded || !targetState.MatchesNativeContent(recorded) ||
                        archive.ExpectedResultDirty != targetState.Dirty || archive.ExpectedResultDiskSha256 != disk.Sha256)
                        throw new IOException("The loaded model or protected parent changed since the selected change. The native archives remain available.");
                    if (recovery is not null && (!archive.RestoreDirty ||
                        !LivePartDimension.SameValue(archive.Metres, recovery.Proof.PreviousMetres)))
                        throw new IOException("The interrupted release lost its exact prior dirty child archive.");
                    if (targetState.Dirty)
                        LivePartReleaseWitness.Require(child, scope.PriorChangeId!);
                }
                WritePreflight.RequireBackupCapability(data, ClosedStepAct.Identity(disk.Identity),
                    checked(disk.Length * 12 + siblingDisk.Length * 5 + parentState.Disk.Length * 6 + (archive?.Live.Length ?? 0)));
                var observed = new LivePartWritePlan(scope, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
                    disk, targetState.Metres, targetState.Dirty, archive?.RestoreDisk, archive?.Live, archive?.Metres,
                    archive?.RestoreDirty ?? false, observation);
                var prepared = new LoadedChildWrite(observed, ui, selected, childIdentity, siblingIdentity, targetState, siblingState);
                prepared.RequireCurrent(app, parent, child, sibling, requireOriginalParentStamp: true, childReleased: recovery is not null, cancel);
                prepared.RequireChild(child, cancel);
                _pending?.Dispose();
                _pending = prepared;
                _ = ExpireAsync(sta, observed.Token);
                return new JsonObject
                {
                    ["summary"] = recovery is null ? "Observed one loaded child, its protected dirty parent and the untouched component."
                        : "Observed the exact interrupted read-only child, both split mate endpoints and retained native archives.",
                    [LivePartWriteRequest.ApprovalField] = observed.ToJson(),
                };
            }
            catch
            {
                targetState?.Dispose();
                siblingState?.Dispose();
                ui.Dispose();
                throw;
            }
        }, cancel, allowReleased: recovery is not null);
    }

    private static async Task ExpireAsync(StaRunner sta, string token)
    {
        await Task.Delay(Lifetime).ConfigureAwait(false);
        try
        {
            await sta.RunAsync(() =>
            {
                if (_pending?.Plan.Token == token)
                {
                    _pending.Dispose();
                    _pending = null;
                }
            }).ConfigureAwait(false);
        }
        catch (ObjectDisposedException) { }
    }

    private LivePartWritePlan Plan => plan;
    private LivePartState ChildBaseline => childBaseline;

    private static LoadedChildWrite Take(LivePartWritePlan approved)
    {
        if (_pending is not { } candidate || candidate.Plan != approved)
            throw new IOException("The exact loaded child approval scope expired. Submit a fresh request.");
        _pending = null;
        if (Stopwatch.GetElapsedTime(candidate._opened) >= Lifetime)
        {
            candidate.Dispose();
            throw new IOException("The exact loaded child approval scope expired. Submit a fresh request.");
        }
        return candidate;
    }

    private void RequireCurrent(ISldWorks app, ModelDoc2 parent, ModelDoc2 child, ModelDoc2 sibling,
        bool requireOriginalParentStamp, bool childReleased, CancellationToken cancel, bool? parentDirty = null,
        int? parentStamp = null)
    {
        var approved = plan.LoadedParent!;
        var current = UiSelection.Capture(identities, parent);
        if (identities.Active(app) != selection.Document || current.Document != selection.Document ||
            !selection.Matches(identities, current, parent) || identities.Identify(child) != childId ||
            identities.Identify(sibling) != siblingId || !identities.Inventory(app).ToHashSet().SetEquals([selection.Document, childId, siblingId]) ||
            parent.IsOpenedReadOnly() || !parent.Visible || child.Visible || child.IsOpenedReadOnly() != childReleased ||
            sibling.Visible || sibling.IsOpenedReadOnly())
            throw new IOException("The protected assembly, exact component identities, or parent selection changed.");
        var state = LoadedAssemblyRestoreEvidence.ReadParent(parent, approved.Path, cancel);
        using var other = Capture(sibling, cancel);
        var stamp = parentStamp ?? (requireOriginalParentStamp ? approved.Stamp : (int?)null);
        if (state.ContentSha256 != approved.ContentSha256)
            throw new ParentBoundaryConflict($"The protected parent '{approved.Path}' changed its independently compared content.");
        if (state.Dirty != (parentDirty ?? !approved.SaveFlagClear) || parent.GetSaveFlag() != state.Dirty)
            throw new ParentBoundaryConflict($"The protected parent '{approved.Path}' changed its save flag outside the verified solve.");
        if (stamp is { } expected && (state.Stamp != expected || parent.GetUpdateStamp() != expected))
            throw new ParentBoundaryConflict($"The protected parent '{approved.Path}' has update stamp {parent.GetUpdateStamp()}, expected {expected}.");
        if (state.Disk != approved.Disk || !siblingBaseline.SameLiveState(other, (PartDoc)sibling) ||
            LivePartWritePreflight.ReadFile(approved.SiblingPath) != approved.SiblingDisk ||
            LivePartWritePreflight.ReadFile(plan.Scope.Edit.Target) != plan.Disk)
            throw new IOException("The protected parent, untouched child, or one of the three saved files changed.");
    }

    private sealed class ParentBoundaryConflict(string message) : IOException(message);

    private static void RequireParentRebuilt(ModelDoc2 parent, string path)
    {
        var extension = parent.Extension;
        try
        {
            if (extension.NeedsRebuild2 != (int)swModelRebuildStatus_e.swModelRebuildStatus_FullyRebuilt ||
                extension.GetWhatsWrongCount() != 0)
                throw new ParentBoundaryConflict($"The protected parent '{path}' is not fully rebuilt with zero diagnostics.");
        }
        finally { ComObjects.Release(extension); }
    }

    private void RequireChild(ModelDoc2 child, CancellationToken cancel)
    {
        using var current = Capture(child, cancel);
        if (!childBaseline.SameLiveState(current, (PartDoc)child))
            throw new IOException("The exact loaded child changed after observation.");
        if (current.Dirty)
            LivePartReleaseWitness.Require(child, plan.Scope.PriorChangeId!);
    }

    private static LivePartState Capture(ModelDoc2 model, CancellationToken cancel) =>
        LivePartState.Capture(model, LivePartLoadedParent.Dimension, cancel, compareStrict: true);

    private static string ReadMate(ModelDoc2 parent, string target, double targetMetres, string other, double otherMetres)
    {
        var state = LoadedAssemblyMateEvidence.Read(parent, target, targetMetres, other, otherMetres);
        if (!PathIdentity.Comparer.Equals(state.FixedPath, target))
            throw new IOException("Only the fixed child that drives the verified coincident mate can be edited.");
        return Convert.ToHexString(SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(state)));
    }

    public void Dispose()
    {
        try { childBaseline.Dispose(); }
        finally
        {
            try { siblingBaseline.Dispose(); }
            finally { identities.Dispose(); }
        }
    }
}
