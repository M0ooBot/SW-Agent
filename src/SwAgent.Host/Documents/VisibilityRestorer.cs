using SwAgent.Core.Journal;
using SwAgent.Host.Connection;
using SwAgent.Host.Journal;
using SwAgent.Host.Logging;

namespace SwAgent.Host.Documents;

/// <summary>
/// Sets <c>DocumentVisible</c> defaults back and keeps the record straight: a type set back leaves
/// <see cref="UnrestoredVisibility"/> and the journal (with every entry outstanding for it, an earlier
/// worker's included, in one journal write); a type that is not stays in both. Any failure for one
/// type is tracked and the other types are still set back; only a lost SolidWorks stops the loop,
/// since then none can be. Used by every hidden read and once at attach. STA thread only.
/// </summary>
/// <param name="setVisible">Sets one type's default (<c>ISldWorks.DocumentVisible</c>).</param>
/// <param name="journal">The attached instance's journal.</param>
/// <param name="unrestored">What is outstanding for the instance.</param>
/// <param name="log">The worker log.</param>
/// <param name="context">The log events' prefix: <c>hidden</c> for a read, <c>attach</c> at attach.</param>
internal sealed class VisibilityRestorer(Action<bool, int> setVisible, IWorkerJournal journal, UnrestoredVisibility unrestored, IWorkerLog log, string context)
{
    /// <summary>
    /// Sets the defaults a call hid back; a type not set back is kept outstanding. Never throws.
    /// </summary>
    /// <param name="hidden">The entries the call hid, with the values to set back.</param>
    /// <returns>
    /// Null when every one is back; otherwise the failure to report: a disconnect when SolidWorks went
    /// away (the call is then <c>sw_lost</c>, whatever failed before it), else the first failure.
    /// </returns>
    public Exception? Restore(IReadOnlyList<DocumentVisibleEntry> hidden)
    {
        ArgumentNullException.ThrowIfNull(hidden);
        Exception? failure = null;
        var restored = new List<DocumentVisibleEntry>(hidden.Count);
        for (var i = 0; i < hidden.Count; i++)
        {
            var entry = hidden[i];
            if (TrySet(entry, "kept in the journal and outstanding, set back first by the next hidden read") is not { } ex)
            {
                restored.Add(entry);
                continue;
            }
            unrestored.Add(entry);
            if (!ComErrors.IsDisconnect(ex))
            {
                failure ??= ex;
            }
            else
            {
                failure = ex;
                // SolidWorks is gone: the rest cannot be set back either; they stay on record.
                for (var j = i + 1; j < hidden.Count; j++)
                    unrestored.Add(hidden[j]);
                break;
            }
        }
        Forget(restored);
        return failure;
    }

    /// <summary>Sets back what is outstanding (an earlier call's or an earlier worker's). Never throws.</summary>
    /// <returns>Whether everything is back, something is still outstanding, or SolidWorks went away meanwhile.</returns>
    public OutstandingVisibility RetryOutstanding()
    {
        var restored = new List<DocumentVisibleEntry>();
        var lost = false;
        foreach (var entry in unrestored.Entries)
        {
            if (TrySet(entry, "still outstanding") is not { } ex)
            {
                restored.Add(entry);
                log.Event(context + ".restoreRetried", $"type={entry.Type} set back to {entry.Old}");
            }
            else if (ComErrors.IsDisconnect(ex))
            {
                lost = true;
                break;
            }
        }
        Forget(restored);
        return !unrestored.Any ? OutstandingVisibility.AllBack
            : lost ? OutstandingVisibility.SolidWorksLost
            : OutstandingVisibility.StillOutstanding;
    }

    private Exception? TrySet(DocumentVisibleEntry entry, string then)
    {
        try
        {
            setVisible(entry.Old, entry.Type);
            return null;
        }
#pragma warning disable CA1031 // Whatever the failure (COM or not), the type stays off: it is tracked and reported, and the other types are still set back.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            log.Event(context + ".restoreFailed", $"type={entry.Type}: {ex.GetType().Name} {ComErrors.Hex(ex.HResult)}: {ex.Message}; {then}");
            return ex;
        }
    }

    private void Forget(List<DocumentVisibleEntry> restored)
    {
        if (restored.Count == 0)
            return;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in restored)
        {
            ids.Add(entry.Id);
            foreach (var same in unrestored.Remove(entry))
                ids.Add(same.Id); // every entry outstanding for that type, an earlier worker's included
        }
        try
        {
            journal.Remove(ids);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Visibility is back; a stale entry only sets it to what it already is on replay.
            log.Event(context + ".journalRemoveFailed", $"{ex.GetType().Name}: {ex.Message}");
        }
    }
}

/// <summary>What <see cref="VisibilityRestorer.RetryOutstanding"/> achieved.</summary>
internal enum OutstandingVisibility
{
    /// <summary>Every default left off is set back; nothing is outstanding.</summary>
    AllBack,

    /// <summary>SolidWorks refused a setting; what it refused stays outstanding.</summary>
    StillOutstanding,

    /// <summary>SolidWorks went away (a disconnect); nothing is off in a SolidWorks that no longer runs, and the record stays for the journal's own rules.</summary>
    SolidWorksLost,
}
