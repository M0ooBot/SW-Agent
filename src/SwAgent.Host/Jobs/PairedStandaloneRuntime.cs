using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Journal;

namespace SwAgent.Host.Jobs;

/// <summary>Lends each approved standalone part for one synchronous edit batch in declared order.</summary>
internal sealed class PairedStandaloneRuntime(ISldWorks app, CallerContext caller, PairedStandaloneEdit edit,
    WorkerJournal journal, Action<int, ModelDoc2> beforeEdit, Action<int, ModelDoc2> afterBatch,
    Action<int, Action<ModelDoc2>, CancellationToken> runMember, Action requireCurrent,
    Action<JobFinding> report, CancellationToken cancel) : ILivePartEditRuntime
{
    private LivePartKitRuntime? _current;
    private int _completed;
    private bool _denied;

    public ISldWorks App => app;
    public CallerContext Caller => caller;
    public CancellationToken Cancel => cancel;

    public T WithHidden<T>(SwPath path, Func<ModelDoc2, T> read) =>
        throw Reject("The paired edit cannot open or borrow other documents.");

    public void EditOpenPart(SwPath source, Action<LivePartEditor> action)
    {
        Cancel.ThrowIfCancellationRequested();
        var member = _completed;
        if (_current is not null || member >= 2)
            throw Reject("Each of the two approved parts supports one ordered batch.");
        var next = member == 0 ? edit.First : edit.Second;
        if (!PathIdentity.Comparer.Equals(source.WindowsPath, next.Target))
            throw Reject("The requested part differs from the next approved standalone target.");
        requireCurrent();
        runMember(member, model =>
        {
            _current = new LivePartKitRuntime(app, model, next, caller, journal,
                () => beforeEdit(member, model), requireCurrent, report, cancel);
            try
            {
                _current.EditOpenPart(source, action);
                _current.RequireComplete();
                afterBatch(member, model);
                _completed++;
            }
            finally { _current = null; }
        }, cancel);
    }

    public IDisposable BeginBatch(LivePartEditor editor) =>
        (_current ?? throw Reject("The approved standalone editor is unavailable.")).BeginBatch(editor);

    public void SetDrivingDimension(LivePartEditor editor, string name, double metres) =>
        (_current ?? throw Reject("The approved standalone editor is unavailable.")).SetDrivingDimension(editor, name, metres);

    internal void RequireComplete()
    {
        if (_denied || _completed != 2)
            throw new IOException("The approved paired edit did not complete both batches.");
    }

    private IOException Reject(string reason)
    {
        _denied = true;
        return new IOException(reason);
    }
}
