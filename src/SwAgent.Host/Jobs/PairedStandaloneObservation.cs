using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Sta;
using SwAgent.Host.Verification;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>Retains the exact two part windows and uninterrupted attributed native changes on the owning STA.</summary>
internal sealed class PairedStandaloneObservation(AttachedInstance instance, ISldWorks app, PairedStandaloneEdit edit, UiDocumentScope ui,
    UiDocument[] identity, UiDocument active, ModelDoc2[] models, ReadSessionNotices notices, WriteFileState[] disk) : IDisposable
{
    private static readonly TimeSpan ReviewLifetime = TimeSpan.FromMinutes(11);
    [ThreadStatic] private static Pending? pending;
    [ThreadStatic] private static PairedStandaloneObservation? retained;
    private readonly long[] _accepted = new long[2];
    private int _changing = -1;
    private PreparedSave? _copy;
    private string? _changeId;
    private bool _disposed;

    private sealed record Pending(PairedStandaloneObservation Observation, string PlanHash, string Token);
    private sealed record PreparedSave(int Member, string Path);

    internal ISldWorks App => app;
    internal string ActiveTarget => active.Path;
    internal ModelDoc2 Model(int index) => models[index];
    internal LivePartDimensionEdit Edit(int index) => index == 0 ? edit.First : edit.Second;

    internal void RequireCurrentOwnership(PairedStandaloneScope scope, CancellationToken cancel)
    {
        RequireOwnership(scope, instance, cancel);
        RequireBound(cancel);
    }

    internal static void RequireOwnership(PairedStandaloneScope scope, AttachedInstance instance, CancellationToken cancel)
    {
        var app = (ISldWorks)instance.App;
        if (scope.Instance != new InstanceRef(instance.Pid, instance.Started) || !StepRevisionQualification.AllowsCapability(app.RevisionNumber(), PairedStandaloneScope.Capability))
            throw new IOException("The paired standalone route requires the bound SolidWorks 2026 SP0 instance.");
        if (InteractivePrecheck.FindBusy(app, instance.Pid) is { } busy)
            throw new WritePreflight.BusyException($"SolidWorks cannot be inspected right now: {busy}");
        string[] paths = [scope.Edit.First.Target, scope.Edit.Second.Target];
        foreach (var path in paths)
            _ = WritePreflight.ResolveDeclaredPath(path, "Approved paired part");
        var ownership = WriteOwnership.Capture(instance, cancel);
        var observed = DocumentWritePreflight.Classify(paths, instance.Pid, ownership.Instances, ownership.Problems);
        var attached = ownership.Instances.Single(item => item.Pid == instance.Pid);
        if (ownership.Problems.Length != 0 || attached.Documents.Length != 2 ||
            observed.Where((part, index) => part.State != DocumentWritePreflight.State.Visible ||
                !PathIdentity.Comparer.Equals(part.SavedPath, paths[index])).Any() ||
            DocumentWritePreflight.DescribeReferencingDocuments(observed, attached).Length != 0)
            throw new IOException("The paired route requires exactly two independently owned visible parts at their canonical saved paths.");
    }

    internal static PairedStandaloneObservation Open(PairedStandaloneScope scope, AttachedInstance instance, CancellationToken cancel)
    {
        RequireOwnership(scope, instance, cancel);
        if (scope.PriorChangeId is not null && retained is { } previous &&
            previous._changeId == scope.PriorChangeId && previous.Edit(0) == scope.Edit.First && previous.Edit(1) == scope.Edit.Second)
        {
            previous.RequireBound(cancel);
            return previous;
        }
        var app = (ISldWorks)instance.App;
        var ui = new UiDocumentScope();
        var acquisitions = new object?[2];
        ReadSessionNotices? notices = null;
        var transferred = false;
        try
        {
            string[] paths = [scope.Edit.First.Target, scope.Edit.Second.Target];
            for (var index = 0; index < paths.Length; index++)
                acquisitions[index] = app.GetOpenDocumentByName(paths[index]);
            if (acquisitions is not [ModelDoc2 first, ModelDoc2 second] ||
                first is not PartDoc || second is not PartDoc || !first.Visible || !second.Visible ||
                first.IsOpenedReadOnly() || second.IsOpenedReadOnly())
                throw new IOException("The exact two visible writable part models are unavailable.");
            UiDocument[] identity = [ui.Identify(first), ui.Identify(second)];
            if (ui.Active(app) is not { } active || !identity.Contains(active) ||
                !identity.Select(document => document.Path).SequenceEqual(paths, PathIdentity.Comparer))
                throw new IOException("The active and exact visible paired identities could not be bound.");
            var disk = paths.Select(LivePartWritePreflight.ReadFile).ToArray();
            if (disk[0].Identity == disk[1].Identity)
                throw new IOException("The two approved paths refer to the same physical file.");
            notices = new ReadSessionNotices(app);
            var observation = new PairedStandaloneObservation(instance, app, scope.Edit, ui, identity, active, [first, second], notices, disk);
            notices.Track(app, first, identity[0], allModelItems: true, preparedSave: (kind, path) => observation.IsOwnCopy(0, kind, path));
            notices.Track(app, second, identity[1], allModelItems: true, preparedSave: (kind, path) => observation.IsOwnCopy(1, kind, path));
            observation.RequireBound(cancel);
            transferred = true;
            return observation;
        }
        finally
        {
            if (!transferred)
            {
                try { notices?.Dispose(); }
                finally
                {
                    try { ui.Dispose(); }
                    finally { foreach (var item in acquisitions) ComObjects.Release(item); }
                }
            }
        }
    }

    internal void RequireDirtyCoverage(string? predecessor, IReadOnlyList<PairedStandaloneCurrent> current)
    {
        if (current.Any(member => member.Dirty) && (predecessor is null || _changeId != predecessor || retained != this))
            throw new IOException("The dirty pair no longer has uninterrupted observation from the selected verified change.");
    }

    internal PairedStandaloneCurrent[] Read(CancellationToken cancel)
    {
        RequireBound(cancel);
        var observed = models.Select((model, index) =>
        {
            var measured = PairedStandaloneRestore.Measure(model, Edit(index).Dimension, cancel);
            return new PairedStandaloneCurrent(disk[index], measured.Metres, measured.Dirty, model.GetUpdateStamp(), measured.ContentSha256);
        }).ToArray();
        RequireBound(cancel);
        return observed;
    }

    internal void RequireBound(CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (!_disposed)
            notices.Sample();
        if (_disposed || notices.Observation.Overflowed || ui.Active(app) != active ||
            !ui.Inventory(app).ToHashSet().SetEquals(identity) ||
            notices.Notices.Any(observed => observed.Model is not null && observed.Kind is ReadNoticeKind.Save or ReadNoticeKind.Closed or ReadNoticeKind.Configuration))
            throw new IOException("The paired part inventory, active model or native observation changed.");
        for (var index = 0; index < models.Length; index++)
        {
            var model = models[index];
            if (ui.Identify(model) != identity[index] || !model.Visible || model.IsOpenedReadOnly() ||
                LivePartWritePreflight.ReadFile(identity[index].Path) != disk[index] ||
                index != _changing && notices.ModelEpoch(identity[index].Identity) != _accepted[index])
                throw new IOException($"The approved paired part '{identity[index].Path}' acquired unrelated native or saved changes.");
        }
    }

    internal void RunNative(int index, Action<ModelDoc2> action, CancellationToken cancel)
    {
        RequireBound(cancel);
        if (_changing != -1)
            throw new IOException("Only one exact paired member can be acted on at a time.");
        _changing = index;
        try { action(models[index]); }
        finally
        {
            _accepted[index] = notices.ModelEpoch(identity[index].Identity);
            _changing = -1;
        }
        RequireBound(cancel);
    }

    internal void SavePrivateCopy(ModelDoc2 model, string path, CancellationToken cancel)
    {
        RequireBound(cancel);
        var index = Array.IndexOf(models, model);
        if (index < 0 || _copy is not null)
            throw new IOException("The paired archive must copy its exact approved model.");
        Volatile.Write(ref _copy, new(index, path));
        try { LiveStepSource.SaveNativeCopy(model, path); }
        finally { Volatile.Write(ref _copy, null); }
        RequireBound(cancel);
    }

    private bool IsOwnCopy(int member, int kind, string path) =>
        kind == (int)swFileSaveTypes_e.swFileSaveAsCopy && Volatile.Read(ref _copy) is { } copy &&
        copy.Member == member && PathIdentity.Comparer.Equals(copy.Path, path);

    internal void Offer(PairedStandaloneWritePlan plan, StaRunner sta)
    {
        if (pending is { Observation: var old } && old != retained && old != this)
            old.Dispose();
        pending = new(this, plan.ComputeHash(), plan.Token);
        _ = ExpireAsync(sta, plan.Token);
    }

    internal static PairedStandaloneObservation Take(PairedStandaloneWritePlan plan, CancellationToken cancel)
    {
        if (pending is not { } authorization || authorization.Token != plan.Token || authorization.PlanHash != plan.ComputeHash())
            throw new IOException("The exact approved paired observation is no longer available.");
        pending = null;
        var observation = authorization.Observation;
        try
        {
            if (observation.ActiveTarget != plan.ActiveTarget || !observation.Read(cancel).SequenceEqual(plan.Current))
                throw new IOException("The exact paired baseline changed after review.");
            return observation;
        }
        catch
        {
            observation.DisposeUnlessRetained();
            throw;
        }
    }

    internal void Remember(string change, CancellationToken cancel)
    {
        RequireBound(cancel);
        if (retained is { } previous && previous != this)
            previous.Dispose();
        _changeId = change;
        retained = this;
    }

    internal void DisposeUnlessRetained()
    {
        if (retained != this)
            Dispose();
    }

    private static async Task ExpireAsync(StaRunner sta, string token)
    {
        await Task.Delay(ReviewLifetime).ConfigureAwait(false);
        try
        {
            await sta.RunAsync(() =>
            {
                if (pending is not { } current || current.Token != token)
                    return;
                pending = null;
                current.Observation.DisposeUnlessRetained();
            }).ConfigureAwait(false);
        }
        catch (ObjectDisposedException) { /* Owning worker already stopped. */ }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try { notices.Dispose(); }
        finally
        {
            try { ui.Dispose(); }
            finally { foreach (var model in models) ComObjects.Release(model); }
        }
    }
}
