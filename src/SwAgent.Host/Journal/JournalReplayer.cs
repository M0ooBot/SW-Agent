using System.Runtime.InteropServices;
using SwAgent.Core.Journal;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Logging;

namespace SwAgent.Host.Journal;

/// <summary>How one replay pass ended.</summary>
internal enum ReplayOutcome
{
    /// <summary>Nothing is left: every entry for the instance is undone and gone from the journal.</summary>
    Done,

    /// <summary>Something is still open or still off; the entries for it stay (the pass may be tried again).</summary>
    Incomplete,

    /// <summary>SolidWorks went away during the pass: nothing is left open in a SolidWorks that no longer runs.</summary>
    SolidWorksLost,
}

/// <summary>What one replay pass did.</summary>
/// <param name="Outcome">How it ended.</param>
/// <param name="Summary">What is left, or what was done, for the log.</param>
/// <param name="Report">What the pass found and left alone on purpose, for the user: documents that look stray but are not the replayed opens' own, and entries too old to sweep.</param>
internal sealed record ReplayPass(ReplayOutcome Outcome, string Summary, IReadOnlyList<string>? Report = null);

/// <summary>Replays the attached instance's journal entries (SPEC/01 §6, DESIGN.md §7.4 step 4, §7.5). STA thread only.</summary>
internal interface IJournalReplayer
{
    /// <summary>Whether the journal holds entries for the instance (an earlier worker's, or this worker's own leftovers).</summary>
    /// <param name="instance">The attached instance.</param>
    /// <returns>True when there is something to replay.</returns>
    bool HasEntries(AttachedInstance instance);

    /// <summary>One replay pass over every entry the instance has; never throws for a SolidWorks failure.</summary>
    /// <param name="instance">The attached instance.</param>
    /// <returns>How the pass ended.</returns>
    ReplayPass Replay(AttachedInstance instance);
}

/// <summary>
/// The journal's replay for one attached SolidWorks (SPEC/01 §6): first every <c>DocumentVisible</c>
/// default left off is set back to its old value (every type is tried; a failure for one never
/// stops the others), then each <c>hiddenOpen</c> entry, newest first, is replayed by
/// <see cref="HiddenDoc{TDoc}.Replay"/>: only that open's own documents (the file it opened and its
/// file-level dependencies) are closed, and only while invisible, not open before it (by file name)
/// and held by no visible document; anything else that looks stray is reported, never closed, and
/// an entry older than 24 hours is reported and dropped, not swept. An entry is removed once what it
/// describes is undone; what is still open is recorded as the worker's own leftovers. A pass changes
/// nothing it cannot prove is the worker's, so it may be repeated (DESIGN.md §7.4 step 4: a close that
/// fails is retried within replay's deadline, which the caller keeps). STA thread only.
/// </summary>
/// <typeparam name="TDoc">The document type (<c>ModelDoc2</c> for the real one).</typeparam>
/// <param name="states">The attached instance's journal, leftovers and visibility record.</param>
/// <param name="hostFor">The SolidWorks calls for an instance.</param>
/// <param name="log">The worker log.</param>
/// <param name="time">The clock.</param>
/// <param name="maxEntryAge">How old a hidden open's entry may be and still be swept; 24 hours when null.</param>
internal sealed class JournalReplayer<TDoc>(
    InstanceStateProvider states,
    Func<AttachedInstance, IHiddenDocHost<TDoc>> hostFor,
    IWorkerLog log,
    TimeProvider time,
    TimeSpan? maxEntryAge = null) : IJournalReplayer
    where TDoc : class
{
    /// <summary>How old a hidden open's entry may be and still be swept (SPEC/01 §6).</summary>
    public static readonly TimeSpan DefaultMaxEntryAge = TimeSpan.FromHours(24);

    private readonly TimeSpan _maxEntryAge = maxEntryAge ?? DefaultMaxEntryAge;

    // Each entry's scope, read once (GetDocumentDependencies2 reads the file) and kept while the entry
    // is in the journal; an unreadable read is not kept, so the next pass tries again.
    private readonly Dictionary<string, HashSet<string>> _scopes = new(StringComparer.Ordinal);

    /// <inheritdoc/>
    public bool HasEntries(AttachedInstance instance) => states.For(instance).Journal.Entries.Count > 0;

    /// <inheritdoc/>
    public ReplayPass Replay(AttachedInstance instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        var state = states.For(instance);
        var host = hostFor(instance);

        if (state.Unrestored.Any && RestoreVisibility(instance, state, host) == OutstandingVisibility.SolidWorksLost)
            return new ReplayPass(ReplayOutcome.SolidWorksLost, "SolidWorks went away while DocumentVisible was being set back");

        var hidden = new HiddenDoc<TDoc>(host, state.Journal, state.Leftovers, state.Unrestored, log, time);
        var stillOpen = new List<string>();
        var report = new List<string>();
        var entries = state.Journal.Entries.OfType<HiddenOpenEntry>().Reverse().ToList();
        foreach (var gone in _scopes.Keys.Except(entries.Select(e => e.Id)).ToList())
            _scopes.Remove(gone);
        var accountedFor = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            try
            {
                // A too-old entry is dropped unswept: its dependencies are not read, and it accounts for
                // nothing, so what it may have left open is listed with the strays.
                var scope = time.GetUtcNow() - entry.At > _maxEntryAge
                    ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    : ScopeOf(entry, host);
                accountedFor.UnionWith(scope);
                var replayed = hidden.Replay(entry, _maxEntryAge, scope);
                stillOpen.AddRange(replayed.StillOpen);
                if (replayed.TooOld)
                    report.Add($"a hidden open of '{entry.Path}' recorded {entry.At:u} is older than {_maxEntryAge.TotalHours:0} h: not replayed, what it opened is left as it is");
            }
            catch (Exception ex) when (ComErrors.IsDisconnect(ex))
            {
                return new ReplayPass(ReplayOutcome.SolidWorksLost, $"SolidWorks went away while the open of '{entry.Path}' was being closed");
            }
            catch (Exception ex) when (ex is COMException or InvalidComObjectException or IOException or UnauthorizedAccessException)
            {
                // The entry stays; the next pass tries it again. Other entries are still replayed.
                log.Event("replay.failed", $"the open of '{entry.Path}' (entry {entry.Id}): {ex.GetType().Name} {ComErrors.Hex(ex.HResult)}: {ex.Message}");
                stillOpen.Add($"{entry.Path} ({ex.GetType().Name}: {ex.Message})");
            }
        }

        // Strays are judged once, after every entry, against every entry's scope: one open's documents
        // are never reported while another entry's replay accounts for them.
        if (entries.Count > 0)
        {
            try
            {
                var strays = hidden.Strays(accountedFor, entries.SelectMany(e => e.OpenBefore));
                if (strays.Count > 0)
                {
                    log.Event("replay.strays", $"{string.Join(", ", strays)} look stray (invisible, not open before, held by no visible document) but are no replayed open's documents: reported, not closed");
                    report.Add($"left open, not provably SW-Agent's: {string.Join(", ", strays)} (invisible, held by no visible document)");
                }
            }
            catch (Exception ex) when (ComErrors.IsDisconnect(ex))
            {
                return new ReplayPass(ReplayOutcome.SolidWorksLost, "SolidWorks went away while the documents were being listed");
            }
            catch (Exception ex) when (ex is COMException or InvalidComObjectException)
            {
                log.Event("replay.straysUnread", $"{ex.GetType().Name} {ComErrors.Hex(ex.HResult)}: {ex.Message}");
            }
        }

        var visibilityOff = state.Unrestored.Entries.Select(e => e.Type).ToList();
        if (stillOpen.Count == 0 && visibilityOff.Count == 0)
            return new ReplayPass(ReplayOutcome.Done, "every journal entry for this SolidWorks is undone", report);
        var left = new List<string>(2);
        if (stillOpen.Count > 0)
            left.Add("still open hidden: " + string.Join(", ", stillOpen));
        if (visibilityOff.Count > 0)
            left.Add("DocumentVisible still off for types " + string.Join(", ", visibilityOff));
        return new ReplayPass(ReplayOutcome.Incomplete, string.Join("; ", left), report);
    }

    // The open's own documents: what it opened and that file's dependencies, the recorded paths and the
    // paths SolidWorks' search rules give (either may be what was loaded). A disconnect is thrown on.
    private HashSet<string> ScopeOf(HiddenOpenEntry entry, IHiddenDocHost<TDoc> host)
    {
        if (_scopes.TryGetValue(entry.Id, out var known))
            return known;
        var scope = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { entry.Path };
        try
        {
            scope.UnionWith(host.Dependencies(entry.Path));
            _scopes[entry.Id] = scope;
        }
        catch (Exception ex) when (ex is COMException or InvalidComObjectException or IOException or UnauthorizedAccessException && !ComErrors.IsDisconnect(ex))
        {
            log.Event("replay.dependenciesUnread", $"'{entry.Path}': {ex.GetType().Name} {ComErrors.Hex(ex.HResult)}: {ex.Message}; only the document itself is closed this pass");
        }
        return scope;
    }

    // Visibility an earlier worker left off (or a read could not set back) is given back first: it
    // closes nothing, and until it is back the user's own documents open hidden.
    private OutstandingVisibility RestoreVisibility(AttachedInstance instance, InstanceState state, IHiddenDocHost<TDoc> host)
    {
        var outcome = new VisibilityRestorer(host.SetDocumentVisible, state.Journal, state.Unrestored, log, "attach").RetryOutstanding();
        switch (outcome)
        {
            case OutstandingVisibility.AllBack:
                log.Event("attach.visibilityRestored", "DocumentVisible left off is set back");
                break;
            case OutstandingVisibility.SolidWorksLost:
                // Not the loud warning: a SolidWorks that went away has nothing left off; the connection
                // reports the loss, and the journal's entries go with the instance (SPEC/01 §6).
                log.Event("attach.visibilityRestoreLost", $"SolidWorks (pid {instance.Pid}) went away while DocumentVisible was being set back");
                break;
            default:
                log.Event(
                    "attach.visibilityNotRestored",
                    $"DocumentVisible is STILL OFF in SolidWorks (pid {instance.Pid}) for types {string.Join(", ", state.Unrestored.Entries.Select(e => e.Type))}: " +
                    "documents the user opens there may open hidden; kept in the journal and set back first by the next hidden read");
                break;
        }
        return outcome;
    }
}
