namespace SwAgent.Bridge.Worker;

/// <summary>Which waiting changes of the instance choice an answer closes (<see cref="SelectionPairing.Answer"/>).</summary>
/// <param name="UpTo">The newest version it closes.</param>
/// <param name="StillOpen">Versions at or under <paramref name="UpTo"/> that it leaves waiting for their own answers.</param>
internal sealed record SelectionAnswer(long UpTo, IReadOnlySet<long> StillOpen)
{
    /// <summary>An answer that closes nothing yet (a refusal while a newer selection is on its way).</summary>
    public static SelectionAnswer Nothing { get; } = new(long.MinValue, new HashSet<long>());

    /// <summary>Whether the waiter for this version gets this answer.</summary>
    /// <param name="version">The waiter's version.</param>
    /// <returns>True when it is closed by it.</returns>
    public bool Closes(long version) => version <= UpTo && !StillOpen.Contains(version);
}

/// <summary>
/// Pairs the worker's <c>selectionResult</c> answers with the <c>selection</c> changes sent to it (SPEC/02 §4.1) by seq,
/// never by order. An <b>applied</b> answer closes its seq and every older one still waiting (a newer choice applied
/// supersedes the older ones; an answer that went missing is made good by it). A <b>refused</b> answer closes only its
/// own seq: while a newer selection is still on its way it closes nothing (the worker refuses a choice a newer one
/// replaced, and the newer's answer is the one that counts), else it closes its own seq and the versions that were never
/// sent or were refused as replaced, leaving older selections still on their way to their own answers. So an early
/// refusal (a Release worker refusing an allow list at once, ahead of selections it is still applying) never answers,
/// and never reverts, a pin the worker goes on to apply (B3 review, verification finding 1).
/// </summary>
internal sealed class SelectionPairing
{
    private readonly SortedSet<long> _unanswered = [];

    /// <summary>Whether no selection sent to the current worker waits for an answer.</summary>
    public bool IsEmpty => _unanswered.Count == 0;

    /// <summary>A selection went to the worker with this seq.</summary>
    /// <param name="seq">Its seq.</param>
    public void Sent(long seq) => _unanswered.Add(seq);

    /// <summary>The worker went away (or a new one starts): nothing it was sent waits for its answer any more.</summary>
    public void Clear() => _unanswered.Clear();

    /// <summary>An answer came.</summary>
    /// <param name="seq">Its seq.</param>
    /// <param name="applied">Whether the worker applied it.</param>
    /// <returns>What it closes; null for a stray (no selection with that seq waits for an answer).</returns>
    public SelectionAnswer? Answer(long seq, bool applied)
    {
        if (!_unanswered.Contains(seq))
            return null;
        if (applied)
        {
            _unanswered.RemoveWhere(s => s <= seq);
            return new SelectionAnswer(seq, new HashSet<long>());
        }
        _unanswered.Remove(seq);
        if (_unanswered.Count > 0 && _unanswered.Max > seq)
            return SelectionAnswer.Nothing; // replaced by a newer one on its way: that one answers
        return new SelectionAnswer(seq, new HashSet<long>(_unanswered.Where(s => s < seq)));
    }
}
