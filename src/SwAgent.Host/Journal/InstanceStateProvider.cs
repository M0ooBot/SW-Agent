using SwAgent.Core;
using SwAgent.Core.Journal;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Logging;

namespace SwAgent.Host.Journal;

/// <summary>What the worker keeps about one attached instance: its journal, its own leftover hidden documents, and visibility it could not set back.</summary>
/// <param name="Journal">The journal, for this instance.</param>
/// <param name="Leftovers">Documents the worker opened hidden in it and could not close.</param>
/// <param name="Unrestored">DocumentVisible defaults the worker set off in it and could not set back.</param>
internal sealed record InstanceState(WorkerJournal Journal, LeftoverDocuments Leftovers, UnrestoredVisibility Unrestored);

/// <summary>
/// The attached instance's state, keyed by the instance's process id and start time (not by the
/// attach): made once per instance (opening the journal logs entries an earlier worker left), and
/// kept across a reattach to the same process, so its leftovers stay the worker's own. STA thread only.
/// </summary>
/// <param name="dataRoot">The data root (where the journal is).</param>
/// <param name="log">The worker log.</param>
/// <param name="time">The clock.</param>
/// <param name="isRunning">Whether a process with that id and start time runs (null: cannot tell); null asks Windows.</param>
/// <param name="slot">The slot whose journal file is used (SPEC/02 §7.1); <see cref="SlotId.User"/> when null.</param>
internal sealed class InstanceStateProvider(
    DataRoot dataRoot,
    IWorkerLog log,
    TimeProvider time,
    Func<int, DateTimeOffset, bool?>? isRunning = null,
    SlotId? slot = null)
{
    /// <summary>The slot's journal file.</summary>
    public string JournalPath { get; } = dataRoot.JournalPath(slot ?? SlotId.User);

    private readonly HashSet<(int Pid, DateTimeOffset Start)> _unknownReported = [];
    private (int Pid, DateTimeOffset Start)? _key;
    private InstanceState? _state;

    /// <summary>The state for <paramref name="instance"/>.</summary>
    /// <param name="instance">The attached instance.</param>
    /// <returns>Its state.</returns>
    public InstanceState For(AttachedInstance instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        var key = (instance.Pid, instance.Started);
        if (_state is null || _key != key)
        {
            var major = InstanceRanking.ParseRevision(instance.Revision) is [var m, ..] ? m : (int?)null;
            var journal = WorkerJournal.Open(new JournalStore(JournalPath), instance.Pid, instance.Started, isRunning, log, time, _unknownReported, major);
            // Visibility an earlier worker set off and did not set back is outstanding: the replay at
            // attach gives it back and, failing that, the next hidden read (SPEC/01 §6).
            var unrestored = new UnrestoredVisibility();
            foreach (var entry in journal.Entries.OfType<DocumentVisibleEntry>())
                unrestored.Add(entry);
            if (unrestored.Any)
                log.Event("journal.visibilityOutstanding", $"DocumentVisible left off for types {string.Join(", ", unrestored.Entries.Select(e => e.Type))} by an earlier worker; the replay gives it back");
            _state = new InstanceState(journal, new LeftoverDocuments(), unrestored);
            _key = key;
        }
        return _state;
    }
}
