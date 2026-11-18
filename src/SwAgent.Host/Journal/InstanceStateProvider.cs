using SwAgent.Core;
using SwAgent.Core.Journal;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Logging;

namespace SwAgent.Host.Journal;

/// <summary>What the worker keeps about one attached instance: its journal and its own leftover hidden documents.</summary>
/// <param name="Journal">The journal, for this instance.</param>
/// <param name="Leftovers">Documents the worker opened hidden in it and could not close.</param>
internal sealed record InstanceState(WorkerJournal Journal, LeftoverDocuments Leftovers);

/// <summary>
/// The attached instance's state: made once per attach (opening the journal logs entries an earlier
/// worker left), reused by every job until the instance changes. STA thread only.
/// </summary>
/// <param name="dataRoot">The data root (where the journal is).</param>
/// <param name="log">The worker log.</param>
/// <param name="time">The clock.</param>
/// <param name="isRunning">Whether a process with that id and start time runs; null asks Windows.</param>
internal sealed class InstanceStateProvider(DataRoot dataRoot, IWorkerLog log, TimeProvider time, Func<int, DateTimeOffset, bool>? isRunning = null)
{
    private AttachedInstance? _instance;
    private InstanceState? _state;

    /// <summary>The state for <paramref name="instance"/>.</summary>
    /// <param name="instance">The attached instance.</param>
    /// <returns>Its state.</returns>
    public InstanceState For(AttachedInstance instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        if (_state is null || !ReferenceEquals(_instance, instance))
        {
            var journal = WorkerJournal.Open(new JournalStore(dataRoot.JournalPath), instance.Pid, instance.Started, isRunning, log, time);
            _state = new InstanceState(journal, new LeftoverDocuments());
            _instance = instance;
        }
        return _state;
    }
}
