using SwAgent.Core.Ipc;
using SwHiddenOpen;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Journal;
using SwAgent.Core.Safety;
using SwAgent.Host.Connection;
using SwAgent.Host.Journal;
using SwAgent.Host.Logging;
using SwAgent.Internal;
using SwAgent.Core.Timing;

namespace SwAgent.Host.Documents;

/// <summary>How one close of the worker's own document ended.</summary>
internal enum CloseOutcome
{
    /// <summary>It is closed.</summary>
    Closed,

    /// <summary>It became visible: the user's now, so it was not closed.</summary>
    TakenByUser,

    /// <summary>A visible document holds it: that document's, the user's, so it was not closed.</summary>
    HeldByVisible,

    /// <summary>SolidWorks would not close it.</summary>
    StillOpen,
}

/// <summary>What <see cref="HiddenDoc{TDoc}"/> reports while it works, and the Debug-only open delay.</summary>
/// <param name="OnOpening">Called with true just before the open and false when it has returned (the job's <c>opening-document</c> phase).</param>
/// <param name="TestDelayOpen">
/// Debug builds, <c>--test-delay-open</c>: hold after restoring visibility defaults and recording
/// the immediate ownership inventory, so a killed worker leaves evidence for replay.
/// </param>
/// <param name="OnFinding">Reports an observed outcome to the current job.</param>
/// <param name="TestDelayWork">Debug acceptance hold before model work, after releasing the visibility mutex.</param>
internal sealed record HiddenDocOptions(Action<bool>? OnOpening = null, TimeSpan TestDelayOpen = default, Action<JobFinding>? OnFinding = null,
    TimeSpan TestDelayWork = default);

/// <summary>
/// Opens a closed document hidden and read-only, reads it, then cleans up only the call's
/// observed target and dependencies (DESIGN.md section 8.3). STA thread only.
/// </summary>
/// <remarks>
/// Capture the open inventory and file scope under the shared visibility mutex. Keep an ownership
/// claim until the read and cleanup finish. Restore the original visibility defaults and record
/// the immediate post-open inventory before releasing the mutex.
/// Before each close, read the current document and the live references held by visible documents.
/// Use the exact path or the current title only when it cannot match another open document.
/// Keep any still-open owned documents in the journal for a later retry.
/// </remarks>
/// <typeparam name="TDoc">The document type (<c>ModelDoc2</c>).</typeparam>
internal sealed class HiddenDoc<TDoc>
    where TDoc : class
{
    private const int MaxSweepPasses = 8;

    private readonly IHiddenDocHost<TDoc> _host;
    private readonly IWorkerJournal _journal;
    private readonly LeftoverDocuments _leftovers;
    private readonly UnrestoredVisibility _unrestored;
    private readonly VisibilityRestorer _restorer;
    private readonly IWorkerLog _log;
    private readonly TimeProvider _time;
    private readonly HiddenDocOptions _options;
    private readonly HashSet<string> _noted = new(StringComparer.OrdinalIgnoreCase);

    public HiddenDoc(
        IHiddenDocHost<TDoc> host,
        IWorkerJournal journal,
        LeftoverDocuments leftovers,
        UnrestoredVisibility unrestored,
        IWorkerLog log,
        TimeProvider time,
        HiddenDocOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(leftovers);
        ArgumentNullException.ThrowIfNull(unrestored);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(time);
        _host = host;
        _journal = journal;
        _leftovers = leftovers;
        _unrestored = unrestored;
        _log = log;
        _time = time;
        _options = options ?? new HiddenDocOptions();
        _restorer = new VisibilityRestorer(host.SetDocumentVisible, journal, unrestored, log, "hidden");
    }

    internal bool TryWithLoadedComponent<T>(SwPath path, Func<TDoc, T> read, CancellationToken cancel,
        [MaybeNullWhen(false)] out T result)
    {
        TDoc? model = null;
        using var claim = new HiddenOpenClaim();
        try
        {
            using (var gate = HiddenOpenLock.Enter(_host.SessionIdentity, message => _log.Event("hidden.mutex", message), cancel))
            {
                if (gate.ActiveNames().Contains(path.Name))
                    throw new HiddenOpenBusyException($"'{path.Name}' is in use by another SolidWorks hidden read.");
                model = _host.BorrowLoadedComponent(path);
                if (model is null)
                {
                    result = default;
                    return false;
                }

                claim.Acquire(gate, [path.WindowsPath]);
            }

            cancel.ThrowIfCancellationRequested();
            result = read(model);
            return true;
        }
        finally { ComObjects.Release(model); }
    }

    /// <summary>
    /// Holds the shared hidden-open claim on an already loaded document's file name while <paramref name="work"/> runs, so no peer
    /// (another SW-Agent hidden read, SW File Manager) can use or close it meanwhile. Nothing is opened or closed.
    /// </summary>
    /// <typeparam name="T">The work's result.</typeparam>
    /// <param name="path">The loaded document's Windows path.</param>
    /// <param name="work">The work.</param>
    /// <param name="cancel">Checked before the work.</param>
    /// <returns>What the work returned.</returns>
    /// <exception cref="HiddenOpenBusyException">A peer holds the name, or the gate timed out.</exception>
    internal T WithClaim<T>(string path, Func<T> work, CancellationToken cancel)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(work);
        using var claim = new HiddenOpenClaim();
        using (var gate = HiddenOpenLock.Enter(_host.SessionIdentity, message => _log.Event("hidden.mutex", message), cancel))
        {
            if (gate.ActiveNames().Contains(Path.GetFileName(path)))
                throw new HiddenOpenBusyException($"'{Path.GetFileName(path)}' is in use by another SolidWorks hidden read.");
            claim.Acquire(gate, [path]);
        }
        cancel.ThrowIfCancellationRequested();
        return work();
    }

    /// <summary>Runs <paramref name="work"/> on <paramref name="path"/> opened hidden and read-only, then closes what the call opened.</summary>
    /// <typeparam name="T">The work's result: plain data, never a COM object.</typeparam>
    /// <param name="path">The document's Windows path; no document with its file name may be open.</param>
    /// <param name="work">The work.</param>
    /// <param name="cancel">Checked before the open and before the work.</param>
    /// <returns>What the work returned.</returns>
    /// <exception cref="KitArgumentException">Not a SolidWorks document.</exception>
    /// <exception cref="DocumentNameConflictException">A document with the same file name is open.</exception>
    /// <exception cref="DocumentOpenException">SolidWorks could not open it.</exception>
    /// <exception cref="HiddenDocumentsLeftOpenException">The work succeeded but documents the call opened would not close.</exception>
    /// <exception cref="VisibilityNotRestoredException">A visibility default could not be set back.</exception>
    /// <exception cref="IOException">The journal could not be written.</exception>
    /// <param name="allowedOpenWarnings">When provided, refuse native open errors or unexpected warning bits before work.</param>
    /// <param name="retainedDependencies">Exact dependencies already held by a guarded live parent. They remain user-owned.</param>
    /// <param name="allowVisibleRetainedDependencies">Whether the same exact retained dependencies may have visible windows.</param>
    /// <param name="observeOpenWarnings">Records the native warning bits after the checked open is accepted.</param>
    /// <param name="timing">Optionally records the native reopen and hidden cleanup durations.</param>
    /// <param name="beforeOpen">Optional caller guard checked after the timing start and just before checking the native open.</param>
    /// <param name="retainLoadedDependencies">
    /// Whether dependencies already loaded when the gate is entered, visible or not, are retained as they are instead of refusing the
    /// open: exactly those found under the gate become <paramref name="retainedDependencies"/>, with visible ones allowed. An observed
    /// read (SPEC/11 §6.1 item 3) leaves such documents to their owners. Not combined with <paramref name="retainedDependencies"/>.
    /// </param>
    /// <param name="refuseLightweightDependencies">
    /// Whether the open is refused, before it happens, when an open assembly holds the target or one of its dependencies as a
    /// lightweight component (<see cref="LightweightComponentException"/>): opening would resolve it (SPEC/11 S0d).
    /// </param>
    public T With<T>(string path, Func<TDoc, T> work, CancellationToken cancel, int? allowedOpenWarnings = null,
        IReadOnlySet<string>? retainedDependencies = null, bool allowVisibleRetainedDependencies = false,
        Action<int>? observeOpenWarnings = null, StageTiming? timing = null, Action? beforeOpen = null, bool retainLoadedDependencies = false,
        bool refuseLightweightDependencies = false)
    {
        using var phase = JobMeasurements.Phase("reopenedCopy");
        if (retainLoadedDependencies && retainedDependencies is not null)
            throw new ArgumentException("Retain either the loaded dependencies found under the gate or an exact set, not both.", nameof(retainLoadedDependencies));
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(work);
        var type = DocTypes.ToSolidWorks(DocTypes.FromPath(path));
        if (type == DocTypes.SwNone)
            throw new KitArgumentException($"'{path}' is not a SolidWorks part, assembly or drawing.", nameof(path));
        cancel.ThrowIfCancellationRequested();

        TDoc? document = null;
        Exception? failure = null;
        T result = default!;
        IReadOnlySet<string> earlier;
        HashSet<string> userNames;
        ScopedHiddenOpenEntry? openEntry = null;
        var attempted = false;
        var ownedTarget = false;
        var immediateTakeovers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var identities = new Dictionary<string, IHiddenModelIdentity>(StringComparer.OrdinalIgnoreCase);
        var visibilityRestored = false;
        var owned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var immediateOutside = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var earlyOutside = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var handedOff = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IHiddenOpenPresentation? presentation = null;
        HashSet<string> scope;
        using var claim = new HiddenOpenClaim();
        using (var gate = HiddenOpenLock.Enter(_host.SessionIdentity, message => _log.Event("hidden.mutex", message), cancel: cancel))
        {
            ThrowIfUserBusy();
            gate.Repair(_host.SetDocumentVisible, _host.GetDocumentVisible, message => _log.Event("hidden.mutex", message));
            if (_unrestored.Any)
                RetryUnrestored(path);
            cancel.ThrowIfCancellationRequested();
            if (_leftovers.Any)
                RetryLeftovers(gate.ActiveNames());

            var before = _host.OpenDocuments();
            earlier = _leftovers.Paths;
            if (before.Where(d => SameFileName(d, path)).Select(d => (OpenDocument?)d).FirstOrDefault() is { } conflict)
            {
                if (!conflict.Visible && !earlier.Contains(conflict.Path))
                    throw new HiddenOpenBusyException($"'{path}' is already loaded invisibly in SolidWorks.") { LoadedInvisibly = true };
                throw SafetyRules.Attach(new DocumentNameConflictException(path, conflict.Path.Length > 0 ? conflict.Path : conflict.Title,
                    earlier.Contains(conflict.Path)), SafetyRules.FloorSameNameDocument);
            }
            scope = new HashSet<string>(_host.Dependencies(path), StringComparer.OrdinalIgnoreCase) { path };
            if (refuseLightweightDependencies && _host.LightweightHolder(scope) is { } lightweight)
                throw LightweightComponentException.For(lightweight.Path, lightweight.Holder,
                    string.Equals(lightweight.Path, path, StringComparison.OrdinalIgnoreCase) ? null : path);
            if (retainLoadedDependencies)
            {
                // Under the gate, so no peer can load or close one between this listing and the open.
                allowVisibleRetainedDependencies = true;
                retainedDependencies = before.Where(d => scope.Contains(d.Path)).Select(d => d.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
            var loadedDependencies = before.Where(d => !d.Visible && scope.Contains(d.Path))
                .Select(d => d.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var retained = allowVisibleRetainedDependencies
                ? before.Where(d => scope.Contains(d.Path)).Select(d => d.Path).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : loadedDependencies;
            if (retainedDependencies is not null && (!retained.SetEquals(retainedDependencies) ||
                !allowVisibleRetainedDependencies && !scope.SetEquals(retainedDependencies.Append(path))))
                throw new HiddenOpenBusyException($"'{path}' does not hold exactly the approved pre-existing dependencies.") { LoadedInvisibly = true };
            if (retainedDependencies is null && loadedDependencies.FirstOrDefault() is { Length: > 0 } dependency)
                throw new HiddenOpenBusyException($"'{dependency}', a dependency of '{path}', is already loaded invisibly in SolidWorks.") { LoadedInvisibly = true };
            var users = before.Where(d => !earlier.Contains(d.Path)).ToList();
            userNames = FileNames(users);

            if (_host.ExternalReferencesSetting() is { } references)
                _log.Event("hidden.externalReferences", $"'{path}' swLoadExternalReferences={(swLoadExternalReferences_e)references} ({references})");

            // Suppress windows for any dependencies the open loads, regardless of their type.
            claim.Acquire(gate, scope);
            var original = DocTypes.SolidWorksTypes.ToDictionary(t => t, _host.GetDocumentVisible);
            var hide = original.Where(pair => pair.Value)
                .Select(pair => new DocumentVisibleEntry(JournalEntry.NewId(), _time.GetUtcNow(), pair.Key, Old: true))
                .ToList();
            var pending = new ScopedHiddenOpenEntry(JournalEntry.NewId(), _time.GetUtcNow(), path,
                [.. before.Where(d => d.Path.Length > 0).Select(d => d.Path)], [.. scope]);
            if (_host.SessionIdentity is null)
                _journal.Append(hide); // Legacy journal hosts have no shared recovery record.
            else
                gate.Record(t => original[t], pending.Id);
#pragma warning disable CA1031 // Every failure is kept and rethrown below, after the cleanup it needs.
            try
            {
                cancel.ThrowIfCancellationRequested();
                foreach (var entry in hide)
                    _host.SetDocumentVisible(false, entry.Type);
                cancel.ThrowIfCancellationRequested();
                _journal.Append([pending]);
                openEntry = pending;
                bool alreadyOpen;
                int errors, warnings;
                using (timing?.Measure("reopen"))
                    document = Open(path, type, beforeOpen, () => attempted = true, out alreadyOpen, out errors, out warnings);
                if (alreadyOpen || !string.Equals(_host.PathOf(document), path, StringComparison.OrdinalIgnoreCase))
                {
                    attempted = false;
                    throw new HiddenOpenBusyException($"SolidWorks did not return a newly opened document for '{path}'.");
                }
                ownedTarget = true;
                Observe(path, document);
                if (allowedOpenWarnings is int allowed)
                {
                    if (errors != 0 || (warnings & ~allowed) != 0)
                        throw new IOException($"The controlled native open of '{path}' reported errors {errors}, warnings {warnings}.");
                    observeOpenWarnings?.Invoke(warnings);
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            try
            {
                if (_host.SessionIdentity is null)
                {
                    if (RestoreVisibility(hide) is { } ex)
                        ExceptionDispatchInfo.Capture(ex).Throw();
                }
                else
                {
                    gate.Restore(t => original[t], _host.SetDocumentVisible, _host.GetDocumentVisible,
                        message => _log.Event("hidden.restoreFailed", message), complete: false);
                }
                visibilityRestored = true;
            }
            catch (Exception ex)
            {
                Report(new("visibilityNotRestored", path,
                    $"Could not confirm the visibility defaults were restored: {ex.Message}. The recovery record is retained."));
                failure ??= ComErrors.IsDisconnect(ex) ? ex : new VisibilityNotRestoredException(path, ex);
            }

            try
            {
                if (attempted)
                    CaptureOwned(gate, visibilityRestored);
                else if (openEntry is not null)
                {
                    _journal.Remove([openEntry.Id]);
                    openEntry = null;
                }
                if (visibilityRestored && owned.Contains(path) && _options.TestDelayOpen > TimeSpan.Zero)
                {
                    _log.Event("hidden.testDelayOpen", $"'{path}' is recorded in the immediate ownership inventory; holding before cleanup");
                    cancel.WaitHandle.WaitOne(_options.TestDelayOpen);
                }
                if (visibilityRestored && _host.SessionIdentity is not null)
                    gate.Complete();
            }
            catch (Exception ex)
            {
                if (attempted && openEntry?.OwnedPaths is null)
                    Report(new("hiddenCleanupUncertain", path, $"The immediate ownership inventory could not be completed: {ex.Message}"));
                failure ??= ex;
            }
        }

        // From here to the cleanup nothing may escape: whatever happens, the cleanup runs.
        try
        {
            if (openEntry?.OwnedPaths is not null)
            {
                foreach (var candidate in immediateTakeovers)
                {
                    if (string.Equals(candidate, path, StringComparison.OrdinalIgnoreCase))
                        Handoff(candidate);
                    else
                        Report(new("writableHandoffUnconfirmed", candidate,
                            "The dependency was already visible or held at first observation. Its original read-only load could not be confirmed."));
                }
            }
            if (failure is null)
            {
                cancel.ThrowIfCancellationRequested();
                if (_options.TestDelayWork > TimeSpan.Zero)
                {
                    _log.Event("hidden.testDelayWork", $"'{path}' holding before model work outside the visibility mutex");
                    cancel.WaitHandle.WaitOne(_options.TestDelayWork);
                    cancel.ThrowIfCancellationRequested();
                }
                if (!owned.Contains(path) || identities.TryGetValue(path, out var initial) && !_host.Matches(path, initial))
                    throw new HiddenOpenBusyException($"'{path}' was not found in the immediate hidden-open inventory.");
                result = work(document!);
            }
        }
        catch (Exception ex)
        {
            failure ??= ex;
        }
#pragma warning restore CA1031

        List<string> left = [];
#pragma warning disable CA1031 // The original error survives cleanup and remains the job's diagnosis.
        try
        {
            using var elapsed = timing?.Measure("closeHiddenCopy");
            left = Cleanup(document, path, userNames, earlier, owned, openEntry, failure, Handoff, BeforeClose, RetireClosed);
        }
        catch (Exception ex)
        {
            failure ??= ex;
        }
        try
        {
            if (attempted && visibilityRestored)
                PresentOutside();
        }
        catch (Exception ex)
        {
            Report(new("outsideScopeUncertain", path, $"Could not complete outside-scope cleanup: {ex.Message}"));
            if (ComErrors.IsDisconnect(ex))
                failure ??= ex;
        }
        finally
        {
            try { presentation?.Dispose(); }
            finally
            {
                foreach (var identity in identities.Values)
                    identity.Dispose();
            }
        }
#pragma warning restore CA1031
        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
        if (left.Count > 0)
            throw new HiddenDocumentsLeftOpenException(path, left);
        return result;

        void CaptureOwned(HiddenOpenLock gate, bool mayPresent)
        {
            var immediate = _host.CaptureImmediate(d => mayPresent && Newcomer(d) && !d.Visible && !scope.Contains(d.Path),
                (row, model) =>
                {
                    if (ownedTarget && Newcomer(row) && scope.Contains(row.Path) && !row.Visible)
                        Observe(row.Path, model);
                }, out presentation);
            var newcomers = immediate.Where(Newcomer).ToList();
            immediateOutside.UnionWith(newcomers.Where(doc => !scope.Contains(doc.Path)).Select(doc => doc.Path));
            var inScope = newcomers.Where(d => scope.Contains(d.Path)).ToList();
            var hidden = newcomers.Where(d => !d.Visible).ToList();
            var holders = hidden.Count > 0 ? HoldersByFileName() : null;
            if (ownedTarget)
            {
                foreach (var doc in inScope)
                {
                    if (doc.Visible || holders?.ContainsKey(Path.GetFileName(doc.Path)) == true)
                    {
                        immediateTakeovers.Add(doc.Path);
                        Note(doc.Path, doc.Visible ? "hidden.skipVisible" : "hidden.heldByVisible",
                            doc.Visible ? "was already visible at capture" : $"was held by the visible document '{holders![Path.GetFileName(doc.Path)]}' at capture");
                        continue;
                    }
                    if (string.Equals(doc.Path, path, StringComparison.OrdinalIgnoreCase)
                        && identities.TryGetValue(doc.Path, out var observed) && !_host.Matches(doc.Path, observed))
                        continue;
                    owned.Add(doc.Path);
                }
            }

            var outside = hidden.Where(d => !scope.Contains(d.Path) && !holders!.ContainsKey(Path.GetFileName(d.Path))).ToList();
            if (mayPresent && outside.Count > 0)
            {
                var peerNames = gate.ActiveNames();
                earlyOutside.UnionWith(outside.Where(d => !peerNames.Contains(Path.GetFileName(d.Path))).Select(d => d.Path));
            }
            if (!ownedTarget && inScope.Count > 0)
            {
                _log.Event("hidden.unprovenOwnership", $"The failed open of '{path}' may have left: {string.Join(", ", inScope.Select(d => d.Path))}");
                foreach (var newcomer in inScope.Where(doc => !doc.Visible))
                    _options.OnFinding?.Invoke(new("hiddenCleanupUncertain", newcomer.Path,
                        "The failed open did not establish ownership. This document was left alone."));
            }
            else if (openEntry is not null)
            {
                var captured = openEntry with { OwnedPaths = [.. owned] };
                _journal.Replace(captured);
                openEntry = captured;
            }
        }

        bool Newcomer(OpenDocument document) => document.Path.Length > 0
            && !userNames.Contains(Path.GetFileName(document.Path)) && !earlier.Contains(document.Path);

        void PresentOutside()
        {
            var accounted = new HashSet<string>(scope, StringComparer.OrdinalIgnoreCase);
            accounted.UnionWith(immediateOutside);
            var late = Strays(accounted, userNames);
            foreach (var newcomer in late)
                Report(new("lateOutsideScope", newcomer, "Left invisible after it appeared outside the immediate hidden-open inventory."));

            if (presentation is null)
                return;
            foreach (var newcomer in earlyOutside)
            {
                using var showingClaim = new HiddenOpenClaim();
                try
                {
                    using (var gate = HiddenOpenLock.Enter(_host.SessionIdentity, message => _log.Event("hidden.mutex", message), CancellationToken.None))
                        showingClaim.Acquire(gate, [newcomer]);

                    if (Find(_host.OpenDocuments(), newcomer) is { Visible: false }
                        && !HoldersByFileName().ContainsKey(Path.GetFileName(newcomer)))
                        presentation.Show(newcomer, Report);
                }
                catch (Exception ex) when (!ComErrors.IsDisconnect(ex) && ex is COMException or InvalidOperationException
                    or ArgumentException or IOException or HiddenOpenBusyException)
                {
                    Report(new("outsideScopeUncertain", newcomer, $"Could not confirm the outside document window: {ex.Message}"));
                }
            }
        }

        void Observe(string candidate, TDoc model)
        {
            if (!identities.ContainsKey(candidate) && _host.Identify(model) is { } identity)
                identities.Add(candidate, identity);
        }

        bool BeforeClose(string candidate)
        {
            if (!identities.TryGetValue(candidate, out var identity))
                return true;
            if (!_host.Matches(candidate, identity, requireInvisible: true))
                return false;
            identity.ReleaseForClose();
            return true;
        }

        void RetireClosed(string candidate)
        {
            if (openEntry?.OwnedPaths is not null && owned.Contains(candidate))
                Relinquish(openEntry, owned, candidate);
        }

        void Handoff(string candidate)
        {
            if (!handedOff.Add(candidate))
                return;
            RetireClosed(candidate);
            try
            {
                if (_host.ReturnWritable(candidate, identities.GetValueOrDefault(candidate)) is { } finding)
                    Report(finding);
            }
            catch (Exception ex) when (!ComErrors.IsDisconnect(ex) && ex is COMException or InvalidOperationException or IOException)
            {
                Report(new("leftReadOnly", candidate, $"Could not confirm writable state: {ex.Message}"));
            }
        }
    }

    /// <summary>
    /// Replays one <see cref="HiddenOpenEntry"/> an earlier worker left (SPEC/01 §6, DESIGN.md §7.5).
    /// Only that open's own documents (<paramref name="scope"/>: the file it opened and its file-level
    /// dependencies) are closed, each only while it is invisible, not open before the open (by file
    /// name) and held by no visible document; closed with <c>QuitDoc</c>, newest first until a pass
    /// closes nothing, every wrapper released at once. The entry leaves the journal when nothing of its
    /// open is left; otherwise what is left is recorded as the worker's own (a later hidden read tries
    /// it again first and never counts it as the user's), and the entry stays. Documents outside every
    /// open's scope are the caller's to report (<see cref="Strays"/>); an entry too old to sweep is the
    /// caller's to decide (<see cref="DropTooOld"/>).
    /// </summary>
    /// <param name="entry">The journal entry.</param>
    /// <param name="scope">The open's own documents (full paths).</param>
    /// <returns>What is still open of that open.</returns>
    /// <exception cref="IOException">The journal could not be written (the documents may be closed; the entry stays).</exception>
    public IReadOnlyList<string> Replay(HiddenOpenEntry entry, IReadOnlySet<string> scope)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(scope);
        var remaining = new HashSet<string>(scope, StringComparer.OrdinalIgnoreCase);
        FlushExclusions(entry, remaining);
        void Retire(string candidate) => Relinquish(entry, remaining, candidate);
        var left = Sweep(FileNames(entry.OpenBefore), new HashSet<string>(StringComparer.OrdinalIgnoreCase), remaining,
            Retire, retireClosed: Retire);
        if (left.Count > 0)
        {
            _leftovers.Add(entry.Id, left);
            _log.Event("replay.leftOpen", $"the open of '{entry.Path}' (entry {entry.Id}): {string.Join(", ", left)} would not close; the entry stays");
            return left;
        }
        _leftovers.Remove(entry.Id);
        _journal.Remove([entry.Id]);
        _log.Event("replay.openClosed", $"the open of '{entry.Path}' (entry {entry.Id}) left nothing open");
        return [];
    }

    /// <summary>
    /// Drops an entry too old to sweep (SPEC/01 §6): what was open then says too little about what is
    /// open now, so its documents are left as they are and nothing is closed.
    /// </summary>
    /// <param name="entry">The journal entry.</param>
    /// <param name="maxAge">The age it is older than, for the log.</param>
    /// <exception cref="IOException">The journal could not be written (the entry stays).</exception>
    public void DropTooOld(HiddenOpenEntry entry, TimeSpan maxAge)
    {
        ArgumentNullException.ThrowIfNull(entry);
        _leftovers.Remove(entry.Id);
        _journal.Remove([entry.Id]);
        _log.Event("replay.tooOld", $"the open of '{entry.Path}' (entry {entry.Id}, {entry.At:O}) is older than {maxAge.TotalHours:0} h: not swept, its documents left as they are; the entry is dropped");
    }

    /// <summary>
    /// After a replay pass: the documents that look stray (invisible, with a path, not open before any
    /// of the replayed opens by file name, held by no visible document) but that no replayed open can
    /// account for and that are not the worker's own leftovers. Reported, never closed.
    /// </summary>
    /// <param name="accountedFor">Every replayed open's scope (full paths).</param>
    /// <param name="openBefore">What was open before each replayed open (full paths; compared by file name).</param>
    /// <returns>The paths, in SolidWorks' order.</returns>
    public IReadOnlyList<string> Strays(IReadOnlySet<string> accountedFor, IEnumerable<string> openBefore)
    {
        ArgumentNullException.ThrowIfNull(accountedFor);
        var userNames = FileNames(openBefore);
        var own = _leftovers.Paths;
        var listing = _host.OpenDocuments();
        var candidates = listing
            .Where(d => d.Path.Length > 0 && !d.Visible && !userNames.Contains(Path.GetFileName(d.Path)) && !accountedFor.Contains(d.Path) && !own.Contains(d.Path))
            .ToList();
        if (candidates.Count == 0)
            return [];
        var holders = HoldersByFileName();
        return [.. candidates.Where(d => !holders.ContainsKey(Path.GetFileName(d.Path))).Select(d => d.Path)];
    }

    private void ThrowIfUserBusy()
    {
        if (_host.FindHiddenOpenBusy() is { } busy)
            throw new UserBusyException(busy);
    }

    private TDoc Open(string path, int type, Action? beforeOpen, Action dispatching, out bool alreadyOpen,
        out int errors, out int warnings)
    {
        _options.OnOpening?.Invoke(true);
        try
        {
            beforeOpen?.Invoke();
            ThrowIfUserBusy();
            dispatching();
            var document = _host.Open(path, type, out errors, out warnings);
            alreadyOpen = (warnings & (int)swFileLoadWarning_e.swFileLoadWarning_AlreadyOpen) != 0;
            _log.Event("hidden.open", $"'{path}' opened={document is not null} errors={errors} warnings={warnings}");
            if (document is null && errors == 0)
            {
                string? dialog = null;
                try { dialog = _host.FindOpenFailureDialog(); }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception)
                {
                    _log.Event("hidden.openFailureDialogUnavailable", ex.Message);
                }
                if (dialog is not null)
                    throw new UserBusyException(dialog);
            }
            return document ?? throw new DocumentOpenException(path, errors, LoadErrors.Describe(errors));
        }
        finally
        {
            _options.OnOpening?.Invoke(false);
        }
    }

    /// <summary>
    /// Sets the visibility defaults back; a type not set back is kept outstanding, in the journal and
    /// in <see cref="UnrestoredVisibility"/>. Never throws: the first failure is returned.
    /// </summary>
    private Exception? RestoreVisibility(List<DocumentVisibleEntry> hidden) => _restorer.Restore(hidden);

    /// <summary>Sets back the visibility defaults an earlier call, or an earlier worker, left off.</summary>
    private void RetryUnrestored(string path)
    {
        if (_restorer.Restore(_unrestored.Entries) is { } ex)
        {
            if (ComErrors.IsDisconnect(ex))
                ExceptionDispatchInfo.Capture(ex).Throw();
            throw new VisibilityNotRestoredException(path, ex);
        }
    }

    /// <summary>
    /// Releases the document and sweeps what the call opened; removes the open's journal entry when
    /// nothing of the call's own is left, else records what is left as the worker's own. That record
    /// is made whether or not the read failed, and even when the sweep itself fails; with a failure
    /// already in flight a cleanup failure is logged, never thrown over it.
    /// </summary>
    private List<string> Cleanup(TDoc? document, string path, HashSet<string> userNames, IReadOnlySet<string> earlier, IReadOnlySet<string> owned, ScopedHiddenOpenEntry? openEntry, Exception? primary, Action<string> handoff, Func<string, bool> beforeClose, Action<string> retireClosed)
    {
        List<string> left;
        try
        {
            // Drop our own pointer first: SolidWorks will not close a document a client still holds.
            if (document is not null)
                _host.Release(document);
            if (openEntry?.OwnedPaths is null)
                return [];
            left = Sweep(userNames, earlier, owned, handoff, beforeClose, retireClosed);
            if (left.Count == 0)
            {
                _journal.Remove([openEntry.Id]);
                return [];
            }
        }
#pragma warning disable CA1031 // Rethrown when nothing else failed; otherwise the failure in flight wins.
        catch (Exception cleanupFailure)
#pragma warning restore CA1031
        {
            _log.Event("hidden.closeFailed", $"'{path}': {cleanupFailure.GetType().Name}: {cleanupFailure.Message}{(primary is null ? "" : $" (after {primary.GetType().Name})")}; the journal keeps the open");
            _options.OnFinding?.Invoke(new("hiddenCleanupUncertain", path,
                $"Could not confirm hidden document cleanup: {cleanupFailure.Message}. The recovery record is retained."));
            if (openEntry?.OwnedPaths is not null)
                RecordWhatIsLeft(openEntry, userNames, earlier, owned);
            if (primary is null)
                throw;
            return [];
        }

        _leftovers.Add(openEntry!.Id, left);
        _log.Event("hidden.leftOpen", $"after '{path}': {string.Join(", ", left)} would not close; they stay open hidden, recorded as the worker's own, and the journal keeps the open");
        foreach (var candidate in left)
            _options.OnFinding?.Invoke(new("ownedDocumentLeftOpen", candidate,
                "SolidWorks could not close this worker-owned hidden document. The worker will retry before its next hidden open."));
        return left;
    }

    // After a failed sweep: what is still provably the call's own is recorded, if SolidWorks says.
    private void RecordWhatIsLeft(HiddenOpenEntry openEntry, HashSet<string> userNames, IReadOnlySet<string> earlier, IReadOnlySet<string> owned)
    {
        try
        {
            _leftovers.Add(openEntry.Id, Classify(_host.OpenDocuments(), userNames, earlier, scope: owned));
        }
        catch (Exception ex) when (ex is COMException or InvalidComObjectException)
        {
            _log.Event("hidden.leftoversUnknown", $"{ex.GetType().Name} {ComErrors.Hex(ex.HResult)}: what the open left is not known; the journal keeps the open");
        }
    }

    /// <summary>
    /// Closes the documents the call provably opened. One still held by another open document refuses
    /// to close, and which holds which is not known up front (an in-context part holds its context
    /// assembly, which holds the part's siblings), so sweep newest first until a pass closes nothing.
    /// If a pass closes nothing, wrappers not yet released are let go once and the sweep goes on.
    /// </summary>
    /// <returns>The call's own documents that would not close.</returns>
    private List<string> Sweep(HashSet<string> userNames, IReadOnlySet<string> earlier, IReadOnlySet<string> scope, Action<string>? handoff = null,
        Func<string, bool>? beforeClose = null, Action<string>? retireClosed = null)
    {
        var collected = false;
        for (var pass = 0; pass < MaxSweepPasses; pass++)
        {
            var listing = _host.OpenDocuments();
            RetireAbsent(listing);
            var closable = Classify(listing, userNames, earlier, scope, handoff);
            if (closable.Count == 0)
                return [];

            var mine = new HashSet<string>(closable, StringComparer.OrdinalIgnoreCase);
            var settled = closable.Count(p => CloseOne(p, mine, handoff, beforeClose, retireClosed) != CloseOutcome.StillOpen);
            if (settled > 0)
                continue;
            if (!collected)
            {
                // Needs verification: whether a wrapper the work leaked is what holds them.
                _log.Event("hidden.collect", $"none of {string.Join(", ", closable.Select(Path.GetFileName))} closed; releasing unreferenced wrappers and sweeping again");
                _host.CollectReleasedWrappers();
                collected = true;
                continue;
            }
            break;
        }

        // What is left now, read afresh: the pass's own classification is stale once it has tried to
        // close (a document may have closed with another, or turned visible, meanwhile).
        var last = _host.OpenDocuments();
        RetireAbsent(last);
        return Classify(last, userNames, earlier, scope, handoff);

        void RetireAbsent(IReadOnlyList<OpenDocument> listing)
        {
            if (retireClosed is null)
                return;
            var present = listing.Select(document => document.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var missing in scope.Where(candidate => !present.Contains(candidate)).ToList())
                retireClosed(missing);
        }
    }

    /// <summary>
    /// The call's own documents in a listing, newest first: saved, not the user's (by file name), not
    /// an earlier leftover, invisible, and held by no visible document. A visible one is the user's; one
    /// a visible document holds belongs to that document's lifecycle, the user's: both are left alone.
    /// </summary>
    private List<string> Classify(IReadOnlyList<OpenDocument> listing, HashSet<string> userNames, IReadOnlySet<string> earlier, IReadOnlySet<string> scope, Action<string>? handoff = null)
    {
        var appeared = listing
            .Where(d => d.Path.Length > 0 && !userNames.Contains(Path.GetFileName(d.Path)) && !earlier.Contains(d.Path) && scope.Contains(d.Path))
            .ToList();
        foreach (var visible in appeared.Where(d => d.Visible))
        {
            Note(visible.Path, "hidden.skipVisible", "appeared during the call but is visible: the user's, left open");
            handoff?.Invoke(visible.Path);
        }
        var invisible = appeared.Where(d => !d.Visible).ToList();
        if (invisible.Count == 0)
            return [];

        var holders = HoldersByFileName();
        var closable = new List<string>(invisible.Count);
        foreach (var doc in invisible)
        {
            if (holders.TryGetValue(Path.GetFileName(doc.Path), out var holder))
            {
                Note(doc.Path, "hidden.heldByVisible", $"appeared during the call and the visible document '{holder}' holds it: that document's, the user's; left open, not the worker's");
                handoff?.Invoke(doc.Path);
            }
            else
                closable.Add(doc.Path);
        }
        closable.Reverse();
        return closable;
    }

    /// <summary>
    /// Closes one of the worker's own documents without saving (<c>QuitDoc</c>: <c>CloseDoc</c> refuses
    /// a dirty document, and rebuilding a dependent dirties what it pulled in; every document reached
    /// here was opened by this worker, read-only). SolidWorks answers to the full path for a document
    /// opened by path, but to a title of its own choosing for one pulled in as a reference, so ask by
    /// path, then by its title. Each try reads the open documents afresh, and what visible documents
    /// hold whenever the visible documents differ from the snapshot's: a target that has become
    /// visible, or that a visible document now holds, is the user's and is not closed; the title comes
    /// from that listing; a name that any visible document, any document a visible one holds, or any
    /// document not being closed could answer to is never used
    /// (the user may have opened, shown or renamed documents meanwhile); and the close counts only
    /// when the listing no longer has the document.
    /// </summary>
    /// <param name="path">The document to close.</param>
    /// <param name="mine">The documents being closed; the names of every other listed document, of every visible one and of every held one are protected.</param>
    /// <param name="handoff">Receives the paths taken over by the user during a live open.</param>
    /// <param name="beforeClose">Validates the original live document and releases its retained identity for quitting.</param>
    /// <param name="retireClosed">Permanently releases ownership when the path is confirmed absent.</param>
    /// <param name="retireScope">Restricts retirement to the journal entry being processed.</param>
    private CloseOutcome CloseOne(string path, HashSet<string> mine, Action<string>? handoff = null,
        Func<string, bool>? beforeClose = null, Action<string>? retireClosed = null, HashSet<string>? retireScope = null)
    {
        if (!mine.Contains(path))
            return CloseOutcome.Closed;
        var listing = Inventory();
        foreach (var useTitle in new[] { false, true })
        {
            if (Find(listing, path) is not { } doc)
                return Closed();
            if (doc.Visible)
            {
                _log.Event("hidden.takenByUser", $"'{path}' is visible now: the user's, not closed");
                mine.Remove(path);
                handoff?.Invoke(path);
                return CloseOutcome.TakenByUser;
            }
            var holders = HoldersByFileName();
            if (holders.TryGetValue(Path.GetFileName(path), out var holder))
            {
                _log.Event("hidden.heldByVisible", $"'{path}' is held by the visible document '{holder}' now: that document's, the user's; not closed, not the worker's");
                mine.Remove(path);
                handoff?.Invoke(path);
                return CloseOutcome.HeldByVisible;
            }
            var name = useTitle ? doc.Title : path;
            var protectedNames = ProtectedNames(listing.Where(d => d.Visible || !mine.Contains(d.Path) || holders.ContainsKey(Path.GetFileName(d.Path))));
            if (name.Length == 0 || AnswerKeys(name).Any(protectedNames.Contains))
                continue;
            if (beforeClose?.Invoke(path) == false)
            {
                mine.Remove(path);
                handoff?.Invoke(path);
                return CloseOutcome.TakenByUser;
            }
            _host.QuitDoc(name);
            listing = Inventory();
        }
        return Find(listing, path) is null ? Closed() : CloseOutcome.StillOpen;

        CloseOutcome Closed()
        {
            if (mine.Remove(path))
                retireClosed?.Invoke(path);
            return CloseOutcome.Closed;
        }

        IReadOnlyList<OpenDocument> Inventory()
        {
            var rows = _host.OpenDocuments();
            if (retireClosed is null)
                return rows;
            var present = rows.Select(row => row.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var missing in mine.Where(candidate => !present.Contains(candidate) && (retireScope is null || retireScope.Contains(candidate))).ToList())
            {
                mine.Remove(missing);
                retireClosed(missing);
            }
            return rows;
        }
    }

    /// <summary>
    /// Tries again to close the worker's own leftovers from earlier calls. One that is gone, became
    /// visible, or that a visible document now holds is settled (the latter two are the user's now,
    /// and are not closed); an open whose leftovers are all settled loses its journal entry.
    /// </summary>
    private void RetryLeftovers(IReadOnlySet<string> active)
    {
        var mine = _leftovers.Paths.Where(path => !active.Contains(Path.GetFileName(path)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (entryId, paths) in _leftovers.Entries)
        {
            var remaining = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
            var entry = _journal.FindHiddenOpen(entryId);
            if (entry is not null)
                FlushExclusions(entry, remaining);
            mine.ExceptWith(paths.Where(path => !remaining.Contains(path)));
            foreach (var path in paths)
            {
                if (!remaining.Contains(path))
                    continue;
                if (active.Contains(Path.GetFileName(path)))
                {
                    _log.Event("hidden.leftoverClaimed", $"'{path}' is claimed by another hidden read; prior ownership is relinquished");
                    Exclude(path);
                    continue;
                }
                var outcome = CloseOne(path, mine, Exclude, retireClosed: Exclude, retireScope: remaining);
                if (outcome == CloseOutcome.Closed)
                    _log.Event("hidden.leftoverClosed", $"'{path}'");
            }
            foreach (var path in remaining)
                Report(new("priorOwnedDocumentLeftOpen", path, "This hidden document from an earlier read remained open after the cleanup retry."));
            if (_leftovers.Forget(entryId, paths.Where(path => !remaining.Contains(path))))
                _journal.Remove([entryId]);

            void Exclude(string path)
            {
                if (entry is not null)
                    Relinquish(entry, remaining, path);
                else
                    remaining.Remove(path);
                mine.Remove(path);
            }
        }
    }

    private void Relinquish(HiddenOpenEntry entry, HashSet<string> remaining, string path)
    {
        _leftovers.RememberExclusion(entry.Id, path);
        FlushExclusions(entry, remaining);
    }

    private void FlushExclusions(HiddenOpenEntry entry, HashSet<string> remaining)
    {
        var persisted = _journal.HiddenOpenExclusions(entry.Id);
        var exclusions = new HashSet<string>(_leftovers.PendingExclusions(entry.Id), StringComparer.OrdinalIgnoreCase);
        exclusions.UnionWith(persisted);
        if (exclusions.Count == 0)
            return;
        var originalScope = entry is ScopedHiddenOpenEntry prior ? prior.Scope : [.. remaining];
        remaining.ExceptWith(exclusions);
        try
        {
            _journal.Replace(new ScopedHiddenOpenEntry(entry.Id, entry.At, entry.Path, entry.OpenBefore,
                originalScope, [.. remaining]));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _journal.SaveHiddenOpenExclusions(entry.Id, exclusions);
            throw;
        }
        _leftovers.ExclusionsSaved(entry.Id);
        if (persisted.Count > 0)
            _journal.ClearHiddenOpenExclusions(entry.Id);
    }

    /// <summary>What visible documents hold in memory, by file name, with the holder's path.</summary>
    private Dictionary<string, string> HoldersByFileName()
    {
        var holders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (held, holder) in _host.ReferencedByVisibleDocuments())
        {
            if (Path.GetFileName(held) is { Length: > 0 } name)
                holders.TryAdd(name, holder);
        }
        return holders;
    }

    private void Report(JobFinding finding)
    {
        _log.Event("hidden." + finding.Kind, $"{finding.Path}: {finding.Detail}");
        _options.OnFinding?.Invoke(finding);
    }

    private void Note(string path, string name, string what)
    {
        if (_noted.Add(name + "|" + path))
            _log.Event(name, $"'{path}' {what}");
    }

    private static OpenDocument? Find(IReadOnlyList<OpenDocument> listing, string path) =>
        listing.Where(d => d.Path.Equals(path, StringComparison.OrdinalIgnoreCase)).Select(d => (OpenDocument?)d).FirstOrDefault();

    private static bool SameFileName(OpenDocument doc, string path)
    {
        var name = Path.GetFileName(path);
        if (doc.Path.Length > 0)
            return Path.GetFileName(doc.Path).Equals(name, StringComparison.OrdinalIgnoreCase);
        return doc.Title.Equals(name, StringComparison.OrdinalIgnoreCase)
            || doc.Title.Equals(Path.GetFileNameWithoutExtension(path), StringComparison.OrdinalIgnoreCase);
    }

    private static HashSet<string> FileNames(IEnumerable<OpenDocument> docs) => FileNames(docs.Where(d => d.Path.Length > 0).Select(d => d.Path));

    private static HashSet<string> FileNames(IEnumerable<string> paths) =>
        new(paths.Where(p => p.Length > 0).Select(Path.GetFileName).OfType<string>(), StringComparer.OrdinalIgnoreCase);

    /// <summary>Every name a document could answer to: its path and title, and the file name and the name without extension of each.</summary>
    private static HashSet<string> ProtectedNames(IEnumerable<OpenDocument> docs) => new(
        docs.SelectMany(d => new[] { d.Path, d.Title })
            .Where(n => n.Length > 0)
            .SelectMany(n => new[] { n, Path.GetFileName(n), Path.GetFileNameWithoutExtension(n) })
            .Where(n => n.Length > 0),
        StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The names SolidWorks might match a close request against: a full path and its file name; for a
    /// bare title also the name without extension.
    /// </summary>
    private static string[] AnswerKeys(string name) => Path.IsPathFullyQualified(name)
        ? [name, Path.GetFileName(name)]
        : [name, Path.GetFileName(name), Path.GetFileNameWithoutExtension(name)];
}
