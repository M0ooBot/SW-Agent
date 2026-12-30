using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Journal;
using SwAgent.Internal;
using SwAgent.Core.Timing;

namespace SwAgent.Host.Jobs;

/// <summary>Checks and applies the one length a live edit or its inverse is allowed to replay.</summary>
internal static class LivePartDimension
{
    internal static double Read(ModelDoc2 model, string name)
    {
        using var access = new Access(model, name);
        return access.Value;
    }

    internal static void Set(ModelDoc2 model, string name, double metres)
    {
        using var access = new Access(model, name);
        var status = access.Dimension.SetSystemValue3(metres, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null);
        if (status != 0 || !SameValue(access.Value, metres))
            throw new IOException($"Setting driving dimension '{name}' failed (status {status}).");
    }

    internal static void Rebuild(ModelDoc2 model)
    {
        using var phase = JobMeasurements.Phase("rebuild");
        if (!model.EditRebuild3())
            throw new IOException("The edited part did not rebuild successfully.");
        var extension = model.Extension;
        try
        {
            if (extension.GetWhatsWrongCount() != 0 ||
                extension.NeedsRebuild2 != (int)swModelRebuildStatus_e.swModelRebuildStatus_FullyRebuilt)
                throw new IOException("The edited part has rebuild errors, warnings or pending rebuild work.");
        }
        finally { ComObjects.Release(extension); }
    }

    internal static bool SameValue(double left, double right) => Math.Abs(left - right) <= 1e-10;

    private sealed class Access : IDisposable
    {
        internal Access(ModelDoc2 model, string name)
        {
            var parameter = model.Parameter(name);
            try
            {
                if (parameter is not Dimension dimension || dimension.ReadOnly ||
                    dimension.DrivenState != (int)swDimensionDrivenState_e.swDimensionDriving ||
                    ((IDimension)dimension).GetType() != (int)swDimensionParamType_e.swDimensionParamTypeDoubleLinear)
                    throw new IOException($"Dimension '{name}' is not an established editable driving length.");
                Dimension = dimension;
            }
            catch
            {
                ComObjects.Release(parameter);
                throw;
            }
        }

        internal Dimension Dimension { get; }

        internal double Value =>
            Dimension.GetSystemValue3((int)swInConfigurationOpts_e.swThisConfiguration, null) is double[] { Length: 1 } value &&
            double.IsFinite(value[0]) ? value[0] : throw new IOException("The dimension did not provide an unambiguous value.");

        public void Dispose() => ComObjects.Release(Dimension);
    }
}

/// <summary>Lends one opaque, synchronous edit batch for the already bound document.</summary>
internal sealed class LivePartKitRuntime(ISldWorks app, ModelDoc2 model, LivePartDimensionEdit edit,
    CallerContext caller, WorkerJournal journal, Action requireBaseline, Action requireCurrent, Action<JobFinding> report,
    CancellationToken cancel) : ILivePartEditRuntime
{
    private LivePartEditor? _editor;
    private bool _borrowed, _batchBegun, _batchEnded, _changed, _denied;

    public ISldWorks App => app;
    public CancellationToken Cancel => cancel;
    public CallerContext Caller => caller;

    public T WithHidden<T>(SwPath path, Func<ModelDoc2, T> read) =>
        throw Reject("This edit does not grant access to other documents.");

    public void EditOpenPart(SwPath source, Action<LivePartEditor> action)
    {
        Cancel.ThrowIfCancellationRequested();
        if (_borrowed || !PathIdentity.Comparer.Equals(source.WindowsPath, edit.Target))
            throw Reject("The requested part differs from the approved live edit.");
        requireCurrent();
        _borrowed = true;
        _editor = new LivePartEditor();
        try { action(_editor); }
        finally { _editor = null; }
    }

    public IDisposable BeginBatch(LivePartEditor editor)
    {
        Cancel.ThrowIfCancellationRequested();
        RequireOwned(editor);
        if (_batchBegun)
            throw Reject("The approved live part supports one edit batch.");
        _batchBegun = true;
        return JournaledPartBatch.Begin(app, model, edit.Target, journal, () => RequireOwned(editor), issues =>
        {
            foreach (var issue in issues)
                report(new("rebuildWarning", edit.Target, $"{issue.Feature} ({issue.Type}): {issue.Code}"));
            _batchEnded = true;
        }, cancel);
    }

    public void SetDrivingDimension(LivePartEditor editor, string name, double metres)
    {
        Cancel.ThrowIfCancellationRequested();
        RequireOwned(editor);
        if (!_batchBegun || _batchEnded || _changed || name != edit.Dimension || metres != edit.Metres)
            throw Reject("The dimension edit differs from the approved live batch.");
        requireBaseline();
        LivePartDimension.Set(model, name, metres);
        _changed = true;
    }

    internal void RequireComplete()
    {
        if (!_batchEnded || !_changed || _denied || !LivePartDimension.SameValue(LivePartDimension.Read(model, edit.Dimension), edit.Metres))
            throw new IOException("The approved live dimension edit did not complete.");
    }

    private void RequireOwned(LivePartEditor editor)
    {
        if (!ReferenceEquals(editor, _editor))
            throw Reject("The approved live edit no longer owns the editor.");
        requireCurrent();
    }

    private IOException Reject(string reason)
    {
        _denied = true;
        return new IOException(reason);
    }
}

internal sealed class LivePartKitSaveRuntime(ISldWorks app, CallerContext caller, string target, Action save,
    CancellationToken cancel, bool upgrade = false) : ILivePartSaveRuntime, IOpenPartUpgradeRuntime
{
    private bool _attempted;
    internal bool Saved { get; private set; }
    public ISldWorks App => app;
    public CallerContext Caller => caller;
    public CancellationToken Cancel => cancel;

    public void SaveOpenPart(SwPath source) => Save(source, versionUpgrade: false);

    public void UpgradeOpenPartVersion(SwPath source) => Save(source, versionUpgrade: true);

    private void Save(SwPath source, bool versionUpgrade)
    {
        cancel.ThrowIfCancellationRequested();
        if (versionUpgrade != upgrade || _attempted || !PathIdentity.Comparer.Equals(source.WindowsPath, target))
            throw new IOException("The save call does not match the single approved open part.");
        _attempted = true;
        save();
        Saved = true;
    }

    public T WithHidden<T>(SwPath path, Func<ModelDoc2, T> read) =>
        throw new IOException("The explicit save does not grant access to other documents.");
}
