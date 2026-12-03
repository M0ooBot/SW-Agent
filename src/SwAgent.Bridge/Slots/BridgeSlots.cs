using System.Globalization;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tools;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;

namespace SwAgent.Bridge.Slots;

/// <summary>
/// The bridge's instance slots (SPEC/02 §3): <c>user</c>, and in Debug test runs <c>test-&lt;n&gt;</c>. Routes jobs
/// (§3.2: every SolidWorks tool to <c>user</c>; job ids are unique across slots, so <c>sw_change</c> and
/// <c>sw_cancel</c> find a job wherever it is) and keeps slots off each other's SolidWorks (§3.3): each slot's
/// worker is told the instances other slots own, and when two report the same instance the slot that attached
/// first keeps it (<c>slot.conflict</c>).
/// </summary>
internal sealed class BridgeSlots : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly IBridgeLog _log;
    private readonly Dictionary<InstanceRef, SlotId> _reserved = [];
    private readonly Dictionary<SlotId, (InstanceRef Instance, long Order)> _attached = [];
    private readonly Dictionary<SlotId, IReadOnlyList<InstanceRef>> _excluded = [];
    private long _order;

    /// <summary>The slots, <c>user</c> first.</summary>
    /// <param name="slots">The slots; the first is <c>user</c>.</param>
    /// <param name="log">The bridge log.</param>
    public BridgeSlots(IReadOnlyList<InstanceSlot> slots, IBridgeLog log)
    {
        ArgumentNullException.ThrowIfNull(slots);
        _log = log ?? throw new ArgumentNullException(nameof(log));
        if (slots.Count == 0 || slots[0].Id != SlotId.User)
            throw new ArgumentException("The first slot is the user slot.", nameof(slots));
        if (slots.Select(s => s.Id).Distinct().Count() != slots.Count)
            throw new ArgumentException("A slot is given twice.", nameof(slots));
        All = slots;
        foreach (var slot in slots)
        {
            if (slot.Config.ReservedInstance is { } instance && (!slot.Id.IsTest || !_reserved.TryAdd(instance, slot.Id)))
                throw new ArgumentException("A disposable SolidWorks generation must belong to exactly one test slot.", nameof(slots));
        }
        // A reservation outlives the worker. Install exclusions before the first worker can rank or replay.
        foreach (var (slot, change) in UpdateExclusions())
            slot.AfterExclusion(change);
        foreach (var slot in slots)
        {
            var id = slot.Id;
            slot.Supervisor.StateReceived += state => OnState(id, state);
        }
    }

    /// <summary>Every slot, <c>user</c> first.</summary>
    public IReadOnlyList<InstanceSlot> All { get; }

    /// <summary>The <c>user</c> slot.</summary>
    public InstanceSlot User => All[0];

    /// <summary>A slot by id, or null.</summary>
    /// <param name="id">The slot.</param>
    /// <returns>The slot.</returns>
    public InstanceSlot? Find(SlotId id) => All.FirstOrDefault(s => s.Id == id);

    /// <summary>A job by id in whichever slot holds it, or null.</summary>
    /// <param name="id">The job.</param>
    /// <returns>The job and its slot.</returns>
    public (Job Job, InstanceSlot Slot)? FindJob(JobId id)
    {
        foreach (var slot in All)
        {
            if (slot.Scheduler.Find(id) is { } job && job.Request.Service?.SessionOwned != false)
                return (job, slot);
        }
        return null;
    }

    /// <summary><c>sw_cancel</c> in whichever slot holds the job.</summary>
    /// <param name="id">The job.</param>
    /// <param name="sessionId">The calling session.</param>
    /// <returns>The answer.</returns>
    public ToolResult Cancel(JobId id, string sessionId) =>
        FindJob(id) is { } found
            ? found.Slot.Scheduler.Cancel(id, sessionId)
            : ToolResult.Failure(ErrorCode.NotFound, $"No call has the id {id}: it never existed, or finished more than an hour ago.");

    /// <summary>Excludes the exact owned study generation from every interactive slot.</summary>
    internal void ReserveStudy(InstanceRef generation) => SetStudyReservation(generation, reserve: true);

    /// <summary>Releases the exclusion after the owned generation has exited.</summary>
    internal void ReleaseStudy(InstanceRef generation) => SetStudyReservation(generation, reserve: false);

    /// <summary>Waits for the interactive workers to receive the exclusion before launching the study.</summary>
    internal async Task<bool> ConfirmStudyExclusionAsync() =>
        (await Task.WhenAll(All.Select(slot => slot.SendChoiceAsync())).ConfigureAwait(false)).All(applied => applied);

    private void SetStudyReservation(InstanceRef generation, bool reserve)
    {
        List<(InstanceSlot Slot, ExclusionChange? Change)> changed;
        lock (_gate)
        {
            if (reserve && _reserved.TryGetValue(generation, out var slot) && slot != SlotId.Study)
                throw new InvalidOperationException("The study generation is already used by another slot.");
            if (reserve)
                _reserved[generation] = SlotId.Study;
            else if (_reserved.TryGetValue(generation, out var current) && current == SlotId.Study)
                _reserved.Remove(generation);
            changed = UpdateExclusions();
        }
        foreach (var (slot, change) in changed)
            slot.AfterExclusion(change);
    }

    /// <summary>Starts every slot's first worker.</summary>
    public void Start()
    {
        foreach (var slot in All)
            slot.Start();
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        foreach (var slot in All)
            await slot.DisposeAsync().ConfigureAwait(false);
    }

    // SPEC/02 §3.3: the first slot to attach owns an unreserved instance.
    internal void OnState(SlotId slot, StateMessage state)
    {
        List<(InstanceSlot Slot, ExclusionChange? Change)> changed;
        lock (_gate)
        {
            var now = state is { State: ConnectionState.Attached, SwPid: { } pid, SwStart: { } start } ? new InstanceRef(pid, start) : null;
            if (now is null)
            {
                _attached.Remove(slot);
            }
            else if (!_attached.TryGetValue(slot, out var had) || had.Instance != now)
            {
                _attached[slot] = (now, ++_order);
                foreach (var (other, owned) in _attached)
                {
                    if (other != slot && owned.Instance == now)
                    {
                        var owner = _reserved.GetValueOrDefault(now, other);
                        var excluded = owner == slot ? other : slot;
                        _log.Event("slot.conflict", string.Create(CultureInfo.InvariantCulture,
                            $"{slot} and {other} both report SolidWorks PID {now.Pid}: {owner} owns it; {excluded} gets it in its exclusions"));
                    }
                }
            }

            changed = UpdateExclusions();
        }
        foreach (var (each, change) in changed)
            each.AfterExclusion(change); // the settings write, the notice and the send, outside the lock
    }

    // Call under _gate once workers can report states. Reservations remain even while the owner has no worker.
    private List<(InstanceSlot Slot, ExclusionChange? Change)> UpdateExclusions()
    {
        var owners = new Dictionary<InstanceRef, SlotId>(_reserved);
        foreach (var group in _attached.GroupBy(entry => entry.Value.Instance))
            owners.TryAdd(group.Key, group.MinBy(entry => entry.Value.Order).Key);

        var changed = new List<(InstanceSlot Slot, ExclusionChange? Change)>();
        foreach (var slot in All)
        {
            IReadOnlyList<InstanceRef> excluded =
                [.. owners.Where(owner => owner.Value != slot.Id).Select(owner => owner.Key).OrderBy(i => i.Pid).ThenBy(i => i.Start)];
            if ((_excluded.GetValueOrDefault(slot.Id) ?? []).SequenceEqual(excluded))
                continue;
            _excluded[slot.Id] = excluded;
            changed.Add((slot, slot.SetExclusion(excluded)));
        }
        return changed;
    }
}
