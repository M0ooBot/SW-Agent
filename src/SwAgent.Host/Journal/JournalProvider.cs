using SwAgent.Core;
using SwAgent.Core.Journal;
using SwAgent.Host.Connection;
using SwAgent.Host.Logging;

namespace SwAgent.Host.Journal;

/// <summary>
/// The journal of the attached instance: opened once per attach (which logs entries an earlier
/// worker left), reused by every job until the instance changes. STA thread only.
/// </summary>
internal sealed class JournalProvider(DataRoot dataRoot, IWorkerLog log, TimeProvider time)
{
    private AttachedInstance? _instance;
    private WorkerJournal? _journal;

    /// <summary>The journal for <paramref name="instance"/>.</summary>
    /// <param name="instance">The attached instance.</param>
    /// <returns>Its journal.</returns>
    public WorkerJournal For(AttachedInstance instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        if (_journal is null || !ReferenceEquals(_instance, instance))
        {
            _journal = WorkerJournal.Open(new JournalStore(dataRoot.JournalPath), instance.Pid, instance.Started, isRunning: null, log, time);
            _instance = instance;
        }
        return _journal;
    }
}