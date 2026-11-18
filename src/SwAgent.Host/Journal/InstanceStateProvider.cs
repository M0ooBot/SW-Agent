using SolidWorks.Interop.sldworks;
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
/// <param name="setVisibleFor">How to set a <c>DocumentVisible</c> default in an instance; null uses <c>ISldWorks.DocumentVisible</c>.</param>
internal sealed class InstanceStateProvider(
    DataRoot dataRoot,
    IWorkerLog log,
    TimeProvider time,
    Func<int, DateTimeOffset, bool?>? isRunning = null,
    Func<AttachedInstance, Action<bool, int>>? setVisibleFor = null)
{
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
            var journal = WorkerJournal.Open(new JournalStore(dataRoot.JournalPath), instance.Pid, instance.Started, isRunning, log, time, _unknownReported);
            // Visibility an earlier worker set off and did not set back is outstanding: given back
            // at attach and, failing that, by the next read, before any replay exists (SPEC/01 §6).
            var unrestored = new UnrestoredVisibility();
            foreach (var entry in journal.Entries.OfType<DocumentVisibleEntry>())
                unrestored.Add(entry);
            if (unrestored.Any)
                log.Event("journal.visibilityOutstanding", $"DocumentVisible left off for types {string.Join(", ", unrestored.Entries.Select(e => e.Type))} by an earlier worker; giving it back now");
            _state = new InstanceState(journal, new LeftoverDocuments(), unrestored);
            _key = key;
        }
        return _state;
    }

    /// <summary>
    /// The state for an instance just attached, with any visibility left off in it (by an earlier
    /// worker, or by a read that could not set it back) given back at once: that closes nothing and
    /// is cheap, so the user's documents open shown again without waiting for the next read. What
    /// cannot be given back is logged loudly and stays outstanding for the next read (SPEC/01 §6).
    /// </summary>
    /// <param name="instance">The attached instance.</param>
    /// <returns>Its state.</returns>
    public InstanceState Attached(AttachedInstance instance)
    {
        var state = For(instance);
        if (!state.Unrestored.Any)
            return state;
        var set = (setVisibleFor ?? SetInSolidWorks)(instance);
        var outcome = new VisibilityRestorer(set, state.Journal, state.Unrestored, log, "attach").RetryOutstanding();
        if (outcome == OutstandingVisibility.AllBack)
        {
            log.Event("attach.visibilityRestored", "DocumentVisible left off is set back");
        }
        else if (outcome == OutstandingVisibility.SolidWorksLost)
        {
            // Not the loud warning: a SolidWorks that went away has nothing left off; the connection
            // reports the loss, and the journal's entries go with the instance (SPEC/01 §6).
            log.Event("attach.visibilityRestoreLost", $"SolidWorks (pid {instance.Pid}) went away while DocumentVisible was being set back");
        }
        else
        {
            log.Event(
                "attach.visibilityNotRestored",
                $"DocumentVisible is STILL OFF in SolidWorks (pid {instance.Pid}) for types {string.Join(", ", state.Unrestored.Entries.Select(e => e.Type))}: " +
                "documents the user opens there may open hidden; kept in the journal and set back first by the next hidden read");
        }
        return state;
    }

    private static Action<bool, int> SetInSolidWorks(AttachedInstance instance) =>
        (visible, type) => ((ISldWorks)instance.App).DocumentVisible(visible, type);
}
