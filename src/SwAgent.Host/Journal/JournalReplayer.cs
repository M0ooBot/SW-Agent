using SwHiddenOpen;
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
/// The journal's replay for one attached SolidWorks (SPEC/01 §6, SPEC/02 §7.2), in this order:
/// <c>commandInProgress</c>, <c>preference</c> (set, then read back: a value that does not take stays in
/// the journal), <c>graphics</c> (on a document still open; a closed one needs nothing), each with the
/// oldest entry's old value when several cover the same setting; then every <c>DocumentVisible</c>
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
/// <param name="settingsFor">
/// The settings calls for an instance (<c>commandInProgress</c>, <c>preference</c> and <c>graphics</c>
/// entries); null when there are none, and such entries then stay in the journal.
/// </param>
internal sealed class JournalReplayer<TDoc>(
    InstanceStateProvider states,
    Func<AttachedInstance, IHiddenDocHost<TDoc>> hostFor,
    IWorkerLog log,
    TimeProvider time,
    TimeSpan? maxEntryAge = null,
    Func<AttachedInstance, ISolidWorksSettings>? settingsFor = null) : IJournalReplayer
    where TDoc : class
{
    /// <summary>How old a hidden open's entry may be and still be swept (SPEC/01 §6).</summary>
    public static readonly TimeSpan DefaultMaxEntryAge = TimeSpan.FromHours(24);

    private readonly TimeSpan _maxEntryAge = maxEntryAge ?? DefaultMaxEntryAge;

    // Each entry's scope, read once (GetDocumentDependencies2 reads the file) and kept while the entry
    // is in the journal; an unreadable read is not kept, so the next pass tries again.
    private readonly Dictionary<string, HashSet<string>> _scopes = new(StringComparer.Ordinal);

    /// <inheritdoc/>
    public bool HasEntries(AttachedInstance instance) => states.For(instance).Journal.Entries.Count > 0
        || HiddenOpenLock.NeedsRepair((instance.Pid, instance.Started));

    /// <inheritdoc/>
    public ReplayPass Replay(AttachedInstance instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        var state = states.For(instance);
        var settingsLeft = new List<string>();
        var putBack = new List<string>(); // options a snippet had changed when its worker stopped
        if (ReplaySettings(instance, state.Journal, settingsLeft, putBack) is { } lost)
            return lost;
        var host = hostFor(instance);

        try
        {
            using var gate = HiddenOpenLock.Enter(host.SessionIdentity, message => log.Event("replay.mutex", message));
            gate.Repair(host.SetDocumentVisible, host.GetDocumentVisible, message => log.Event("replay.mutex", message));
            if (state.Unrestored.Any && RestoreVisibility(instance, state, host) == OutstandingVisibility.SolidWorksLost)
                return new ReplayPass(ReplayOutcome.SolidWorksLost, "SolidWorks went away while DocumentVisible was being set back");
        }
        catch (Exception ex) when (ComErrors.IsDisconnect(ex))
        {
            return new ReplayPass(ReplayOutcome.SolidWorksLost, "SolidWorks went away while shared visibility was being repaired");
        }
        catch (Exception ex) when (ex is HiddenOpenBusyException or IOException or UnauthorizedAccessException or COMException)
        {
            log.Event("replay.visibilityRepairFailed", ex.Message);
            return new ReplayPass(ReplayOutcome.Incomplete, ex.Message);
        }

        var hidden = new HiddenDoc<TDoc>(host, state.Journal, state.Leftovers, state.Unrestored, log, time);
        var stillOpen = new List<string>();
        var report = new List<string>(putBack);
        var entries = state.Journal.Entries.OfType<HiddenOpenEntry>().Reverse().ToList();
        foreach (var gone in _scopes.Keys.Except(entries.Select(e => e.Id)).ToList())
            _scopes.Remove(gone);
        var accountedFor = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var now = time.GetUtcNow(); // one age decision per pass
        foreach (var entry in entries)
        {
            try
            {
                if (now - entry.At > _maxEntryAge)
                {
                    // Dropped unswept: its dependencies are not read, and it accounts for nothing, so
                    // what it may have left open is listed with the strays.
                    hidden.DropTooOld(entry, _maxEntryAge);
                    report.Add($"a hidden open of '{entry.Path}' recorded {entry.At:u} is older than {_maxEntryAge.TotalHours:0} h: not replayed, what it opened is left as it is");
                    continue;
                }
                if (entry is ScopedHiddenOpenEntry { OwnedPaths: null } pending)
                {
                    var uncertain = Newcomers(pending, host);
                    if (uncertain.Count == 0)
                    {
                        state.Journal.Remove([entry.Id]);
                        continue;
                    }
                    stillOpen.Add($"ownership unproven after an interrupted open of '{entry.Path}': {string.Join(", ", uncertain)}");
                    continue;
                }

                var scope = entry is ScopedHiddenOpenEntry { OwnedPaths: { } owned } scoped
                    ? new HashSet<string>(owned.Intersect(scoped.Scope, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase)
                    : ScopeOf(entry, host);
                accountedFor.UnionWith(scope);
                using var claim = new HiddenOpenClaim();
                using (var gate = HiddenOpenLock.Enter(host.SessionIdentity, message => log.Event("replay.mutex", message)))
                {
                    var active = gate.ActiveNames();
                    var disputed = scope.Where(path => active.Contains(Path.GetFileName(path))).ToList();
                    if (disputed.Count > 0)
                    {
                        var originalScope = scope.ToList();
                        scope.ExceptWith(disputed);
                        // A peer may have replaced the old load. Drop the disputed evidence before
                        // another replay can see the path after that peer releases its claim.
                        var restricted = new ScopedHiddenOpenEntry(entry.Id, entry.At, entry.Path, entry.OpenBefore, originalScope, [.. scope]);
                        try
                        {
                            state.Journal.Replace(restricted);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            state.Journal.SaveHiddenOpenExclusions(entry.Id, state.Journal.HiddenOpenExclusions(entry.Id)
                                .Concat(disputed).Distinct(StringComparer.OrdinalIgnoreCase));
                            throw;
                        }
                        report.Add($"Left documents claimed by another hidden read: {string.Join(", ", disputed)}.");
                    }
                    claim.Acquire(gate, scope);
                }
                stillOpen.AddRange(hidden.Replay(entry, scope));
            }
            // The application is not asked here, unlike in a job (SolidWorksConnection.SurvivedDisconnect): the replayer holds
            // no connection, and taking it for lost costs only this pass. The entry stays in the journal for the next one.
            catch (Exception ex) when (ComErrors.IsDisconnect(ex))
            {
                return new ReplayPass(ReplayOutcome.SolidWorksLost, $"SolidWorks went away while the open of '{entry.Path}' was being closed");
            }
            catch (Exception ex) when (ex is COMException or InvalidComObjectException or IOException or UnauthorizedAccessException or HiddenOpenBusyException)
            {
                // The entry stays; the next pass tries it again. Other entries are still replayed.
                log.Event("replay.failed", $"the open of '{entry.Path}' (entry {entry.Id}): {ex.GetType().Name} {ComErrors.Hex(ex.HResult)}: {ex.Message}");
                stillOpen.Add($"{entry.Path} ({ex.GetType().Name}: {ex.Message})");
            }
        }

        var neutralLeft = new List<string>();
        foreach (var entry in state.Journal.Entries.OfType<PendingNeutralImportEntry>())
        {
            try
            {
                using var gate = HiddenOpenLock.Enter(host.SessionIdentity, message => log.Event("replay.mutex", message));
                // The recorded baseline was empty. A path or visibility change after the load
                // cannot prove a later document belongs to the worker or belongs to someone else.
                var possible = host.OpenDocuments()
                    .Select(doc => doc.Path.Length == 0 ? $"'{doc.Title}' (unsaved)" :
                        $"'{doc.Path}' ({(doc.Visible ? "visible" : "hidden")})")
                    .ToList();
                if (possible.Count == 0)
                {
                    state.Journal.Remove([entry.Id]);
                    continue;
                }
                var reason = $"Ownership unproven after interrupted STEP import of '{entry.Source}' " +
                    $"(expected title '{entry.ExpectedTitle}'); left open: {string.Join(", ", possible)}.";
                neutralLeft.Add(reason);
                log.Event("replay.neutralImportUnproven", reason);
                report.Add(reason);
            }
            catch (Exception ex) when (ComErrors.IsDisconnect(ex))
            {
                return new ReplayPass(ReplayOutcome.SolidWorksLost, "SolidWorks went away while STEP import recovery listed open documents");
            }
            catch (Exception ex) when (ex is COMException or InvalidComObjectException or IOException or UnauthorizedAccessException or HiddenOpenBusyException)
            {
                neutralLeft.Add($"Could not establish whether interrupted STEP import of '{entry.Source}' left a document open: {ex.Message}");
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
        if (stillOpen.Count == 0 && visibilityOff.Count == 0 && settingsLeft.Count == 0 && neutralLeft.Count == 0)
            return new ReplayPass(ReplayOutcome.Done, "every journal entry for this SolidWorks is undone", report);
        var left = new List<string>(settingsLeft);
        left.AddRange(neutralLeft);
        if (stillOpen.Count > 0)
            left.Add("still open hidden: " + string.Join(", ", stillOpen));
        if (visibilityOff.Count > 0)
            left.Add("DocumentVisible still off for types " + string.Join(", ", visibilityOff));
        return new ReplayPass(ReplayOutcome.Incomplete, string.Join("; ", left), report);
    }

    /// <summary>
    /// The settings entries, in replay order (SPEC/02 §7.2): <c>commandInProgress</c>, <c>preference</c>,
    /// <c>graphics</c>. Several entries for one setting (nested changes) are set back to the oldest
    /// one's old value, which is what the user had. What could not be set back stays in the journal and
    /// is added to <paramref name="left"/>, preferences excepted.
    /// </summary>
    /// <returns>A pass that ends the replay (SolidWorks went away), or null to go on.</returns>
    private ReplayPass? ReplaySettings(AttachedInstance instance, WorkerJournal journal, List<string> left, List<string> putBack)
    {
        PreferenceRestore.RemoveSettled(journal); // finished already: removed, never set
        var entries = journal.Entries;
        var commands = entries.OfType<CommandInProgressEntry>().ToList();
        var preferences = entries.OfType<PreferenceEntry>().Where(e => !PreferenceRestore.IsSettled(e.Id)).GroupBy(e => (e.ValueType, e.Preference)).ToList();
        var graphics = entries.OfType<GraphicsEntry>().GroupBy(e => (e.Doc, e.Target)).ToList();
        if (commands.Count == 0 && preferences.Count == 0 && graphics.Count == 0)
            return null;
        if (settingsFor is null)
        {
            if (commands.Count != 0 || graphics.Count != 0)
                left.Add("settings entries this replay cannot set back (no settings host)");
            return null;
        }
        var settings = settingsFor(instance);

        // SolidWorks counts the flag (SPEC/12): each entry that found it off owes one `false`, given once. One that reads true after
        // that is another holder's, and one that reads false owes nothing.
        foreach (var command in commands)
        {
            if (Step(left, "CommandInProgress", () =>
                {
                    var given = false;
                    if (command.Old)
                        journal.Remove([command.Id]);
                    else
                        given = CommandInProgressScope.GiveBack(settings, journal, command);
                    log.Event("replay.commandInProgress", given ? "set back to False" : "nothing to give back");
                }))
                return Lost("CommandInProgress was being set back");
        }

        // A preference never ends the replay in left_open, which would refuse every job: what does not go back is marked owed,
        // told to the user and retried while the worker is idle.
        var unreported = new List<string>();
        foreach (var group in preferences)
        {
            PreferenceEntry[] same = [.. group];
            var (type, id) = group.Key;
            var option = WatchedOptions.Find(type, id);
            // A closed SolidWorks' snippet entries are only read, said and dropped: the user may have chosen since.
            var orphaned = same.All(e => e.Orphaned);
            if (Step(unreported, $"user preference {id}", () =>
                {
                    if (orphaned)
                    {
                        var oldest = same.OrderBy(e => e.At).First();
                        var now = settings.GetPreference(type, id);
                        if (!PreferenceEntry.SameValue(type, now, oldest.Old) && option is not null)
                            putBack.Add($"the SolidWorks option '{option.Name}' reads {WatchedOptions.Value(type, id, now)}; before a " +
                                $"snippet in a SolidWorks that has since closed it read {WatchedOptions.Value(type, id, oldest.Old)}. " +
                                $"SW-Agent left it; to set it back, {option.HowToChange}");
                        journal.Remove([.. same.Select(e => e.Id)]);
                        return;
                    }
                    PreferenceEntry[] restorable = [.. same.Where(e => !e.Orphaned)];
                    var oldestValue = restorable.OrderBy(e => e.At).First().Old;
                    var outcome = PreferenceRestore.Restore(settings, restorable);
                    if (outcome == PreferenceRestore.Outcome.Failed)
                    {
                        log.Event("replay.preferenceNotTaken", $"{type} preference {id} did not go back to {oldestValue.GetRawText()}; kept in the journal");
                        return;
                    }
                    journal.Remove([.. same.Select(e => e.Id)]);
                    log.Event("replay.preference", $"{type} preference {id}: {outcome}, value before {oldestValue.GetRawText()}");
                    // Said only for a snippet's option: SW-Agent's own temporary changes go back silently.
                    if (outcome == PreferenceRestore.Outcome.Restored && restorable.All(e => e.Watch) && option is not null)
                        putBack.Add($"the SolidWorks option '{option.Name}' was put back to {WatchedOptions.Value(type, id, oldestValue)}: " +
                            "a snippet had changed it when SW-Agent's worker stopped");
                }))
                return Lost($"user preference {id} was being set back");
        }
        PreferenceRestore.Owe(journal,
            [.. journal.Entries.OfType<PreferenceEntry>().Where(e => !e.Owed && !PreferenceRestore.IsSettled(e.Id)).Select(e => e.Id)]);

        foreach (var group in graphics)
        {
            var oldest = group.First();
            if (Step(left, $"{oldest.Target} updates of '{oldest.Doc}'", () =>
                {
                    var open = settings.SetGraphics(oldest.Doc, oldest.Target, oldest.Old);
                    journal.Remove([.. group.Select(e => e.Id)]);
                    log.Event("replay.graphics", open
                        ? $"{oldest.Target} of '{oldest.Doc}' set back to [{string.Join(", ", oldest.Old)}]"
                        : $"'{oldest.Doc}' is no longer open: its {oldest.Target} setting went with it");
                }))
                return Lost($"the {oldest.Target} setting of '{oldest.Doc}' was being set back");
        }
        return null;

        ReplayPass Lost(string what) => new(ReplayOutcome.SolidWorksLost, $"SolidWorks went away while {what}");
    }

    // One settings step: true when SolidWorks went away; any other failure leaves its entries and is noted.
    private bool Step(List<string> left, string what, Action step)
    {
        try
        {
            step();
            return false;
        }
        catch (Exception ex) when (ComErrors.IsDisconnect(ex))
        {
            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidComObjectException or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            log.Event("replay.failed", $"{what}: {ex.GetType().Name} {ComErrors.Hex(ex.HResult)}: {ex.Message}");
            left.Add($"{what} not set back ({ex.GetType().Name}: {ex.Message})");
            return false;
        }
    }

    // The open's own documents: what it opened and that file's dependencies, the recorded paths and the
    // paths SolidWorks' search rules give (either may be what was loaded). A disconnect is thrown on.
    private static IReadOnlyList<string> Newcomers(ScopedHiddenOpenEntry entry, IHiddenDocHost<TDoc> host)
    {
        var before = new HashSet<string>(entry.OpenBefore.Select(Path.GetFileName)!, StringComparer.OrdinalIgnoreCase);
        var scope = new HashSet<string>(entry.Scope, StringComparer.OrdinalIgnoreCase);
        return [.. host.OpenDocuments().Where(doc => doc.Path.Length > 0 && scope.Contains(doc.Path)
            && !before.Contains(Path.GetFileName(doc.Path))).Select(doc => doc.Path)];
    }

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
