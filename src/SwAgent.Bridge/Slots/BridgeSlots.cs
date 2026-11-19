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
            if (slot.Scheduler.Find(id) is { } job)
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

    // SPEC/02 §3.3: who owns which instance (the first to attach), and what each slot must therefore leave alone.
    internal void OnState(SlotId slot, StateMessage state)
    {
        var changed = new List<(InstanceSlot Slot, ExclusionChange? Change)>();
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
                        _log.Event("slot.conflict", string.Create(CultureInfo.InvariantCulture,
                            $"{slot} and {other} both report SolidWorks PID {now.Pid}: {other} attached first and keeps it; {slot} gets it in its exclusions"));
                    }
                }
            }

            // The owner of an instance is the slot attached to it longest.
            var owners = _attached
                .GroupBy(a => a.Value.Instance)
                .ToDictionary(g => g.Key, g => g.MinBy(a => a.Value.Order).Key);
            foreach (var each in All)
            {
                IReadOnlyList<InstanceRef> excluded = [.. owners.Where(o => o.Value != each.Id).Select(o => o.Key).OrderBy(i => i.Pid)];
                var before = _excluded.GetValueOrDefault(each.Id) ?? [];
                if (!before.SequenceEqual(excluded))
                {
                    // Applied to the slot here, under this lock, so two slots reporting at once on their own threads
                    // can never leave a slot with an older list than _excluded holds (it would never be corrected).
                    _excluded[each.Id] = excluded;
                    changed.Add((each, each.SetExclusion(excluded)));
                }
            }
        }
        foreach (var (each, change) in changed)
            each.AfterExclusion(change); // the settings write, the notice and the send, outside the lock
    }
}
