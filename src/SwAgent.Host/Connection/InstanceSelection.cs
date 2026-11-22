using SwAgent.Core.Ipc;

namespace SwAgent.Host.Connection;

/// <summary>
/// A slot's instance choice (SPEC/02 §3.3, §9.2, §2), from the bridge's <c>selection</c>: a pinned
/// instance, the instances other slots own (never ranked, never bound), and in Debug builds the only
/// instances the worker may see at all. Immutable.
/// </summary>
internal sealed class InstanceSelection
{
    /// <summary>No pin, no exclusions, no limit.</summary>
    public static InstanceSelection None { get; } = new(SelectionMessage.None);

    /// <summary>Takes the choice a <c>selection</c> message (or <c>--selection</c>) carries.</summary>
    /// <param name="message">The message.</param>
    public InstanceSelection(SelectionMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        Message = message;
        Pinned = message.Pinned;
        Excluded = message.Excluded.ToHashSet();
        AllowedOnly = message.AllowedOnly?.ToHashSet();
    }

    /// <summary>The message it was made from.</summary>
    public SelectionMessage Message { get; }

    /// <summary>The pinned instance, or null for automatic ranking.</summary>
    public InstanceRef? Pinned { get; }

    /// <summary>Instances other slots own.</summary>
    public IReadOnlySet<InstanceRef> Excluded { get; }

    /// <summary>Debug builds: the only instances the worker may see, or null for no limit.</summary>
    public IReadOnlySet<InstanceRef>? AllowedOnly { get; }

    /// <summary>
    /// Whether the worker may see, rank and bind the process: it is not another slot's, and, with an
    /// allow list, it is on it. A process whose start time cannot be read is never on an allow list,
    /// and never admitted while its process id is excluded (it may be that slot's instance, §3.3).
    /// </summary>
    /// <param name="pid">The process id.</param>
    /// <param name="start">Its start time, or null when unreadable.</param>
    /// <returns>True when admitted.</returns>
    public bool Admits(int pid, DateTimeOffset? start)
    {
        if (AllowedOnly is { } allowed && (start is not { } known || !allowed.Contains(new InstanceRef(pid, known))))
            return false;
        return start is { } s
            ? !Excluded.Contains(new InstanceRef(pid, s))
            : !Excluded.Any(e => e.Pid == pid);
    }

    /// <summary>What the log says about it.</summary>
    /// <returns>The pin, the exclusions and the allow list, in one line.</returns>
    public override string ToString() =>
        $"pinned={(Pinned is { } p ? Describe(p) : "-")} excluded=[{string.Join(", ", Excluded.Select(Describe))}] allowedOnly={(AllowedOnly is { } a ? "[" + string.Join(", ", a.Select(Describe)) + "]" : "-")}";

    private static string Describe(InstanceRef instance) => $"{instance.Pid}@{instance.Start:O}";
}

/// <summary>The slot's current <see cref="InstanceSelection"/>, read by the attach (STA), the instances scan and the recovery. Any thread.</summary>
internal sealed class SelectionState
{
    private readonly Lock _gate = new();
    private InstanceSelection _current;

    /// <summary>Starts with the choice the command line gave.</summary>
    /// <param name="initial">The choice at start.</param>
    public SelectionState(InstanceSelection? initial = null) => _current = initial ?? InstanceSelection.None;

    /// <summary>The interactive worker's bridge-owned peer scope path, when known.</summary>
    internal string? StudyPeerScopePath { get; init; }

    /// <summary>The current choice.</summary>
    public InstanceSelection Current
    {
        get
        {
            lock (_gate)
                return _current;
        }
    }

    /// <summary>
    /// A refused change (SPEC/02 §9.2): puts back the pin and the allow list it replaced, unless a newer
    /// choice came meanwhile. Its exclusions stay: they are other slots' instances (§3.3), not a choice
    /// the switch could refuse, and the next ranking must not bind one of them.
    /// </summary>
    /// <param name="refused">The choice that was refused.</param>
    /// <param name="previous">The choice it replaced.</param>
    /// <returns>Whether the previous pin and allow list are current again.</returns>
    public bool Restore(InstanceSelection refused, InstanceSelection previous)
    {
        ArgumentNullException.ThrowIfNull(refused);
        ArgumentNullException.ThrowIfNull(previous);
        lock (_gate)
        {
            if (!ReferenceEquals(_current, refused))
                return false;
            _current = new InstanceSelection(refused.Message with { Pinned = previous.Pinned, AllowedOnly = previous.Message.AllowedOnly });
            return true;
        }
    }

    /// <summary>Commits an attachment only while the current choice still admits its process generation.</summary>
    internal bool TryAdopt(AttachedInstance instance, Func<bool, bool> commit)
    {
        lock (_gate)
            return _current.Admits(instance.Pid, instance.Started) && commit(_current.AllowedOnly is not null);
    }

    /// <summary>Replaces the choice.</summary>
    /// <param name="next">The new choice.</param>
    /// <returns>The one it replaced.</returns>
    public InstanceSelection Set(InstanceSelection next)
    {
        ArgumentNullException.ThrowIfNull(next);
        lock (_gate)
        {
            var previous = _current;
            _current = next;
            return previous;
        }
    }
}
