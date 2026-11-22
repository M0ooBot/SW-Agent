using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SwAgent.Host.Logging;
using SwAgent.Internal;

namespace SwAgent.Host.Connection;

/// <summary>A SolidWorks the worker is attached to. <see cref="App"/> is used on the STA thread only.</summary>
/// <param name="Pid">The process id.</param>
/// <param name="Started">The process start time (the journal is keyed by it with the process id).</param>
/// <param name="Revision">Its <c>RevisionNumber</c>.</param>
/// <param name="App">Its <c>ISldWorks</c> (a runtime-callable wrapper the connection releases).</param>
internal sealed record AttachedInstance(int Pid, DateTimeOffset Started, string Revision, object App)
{
    internal SelectionState? Selection { get; init; }
}

/// <summary>Finds the SolidWorks to attach to. Called on the STA thread.</summary>
internal interface ISolidWorksFinder
{
    /// <summary>Probes the running instances and binds the one to attach to.</summary>
    /// <param name="pinnedPid">The only process id allowed (<c>--sw-pid</c>), or null to rank.</param>
    /// <param name="current">
    /// The instance the worker is attached to, when it ranks again while attached (a cleared pin, SPEC/02
    /// §9.2): it is a candidate as it is, never bound a second time, and handed back as the same object
    /// when it is chosen; null when not attached.
    /// </param>
    /// <returns>The instance, owned by the caller (or <paramref name="current"/> itself); or null with the reason when none is usable.</returns>
    (AttachedInstance? Instance, string Reason) Find(int? pinnedPid, AttachedInstance? current = null);
}

/// <summary>
/// What the finder reads and binds: the Running Object Table's SolidWorks monikers, process start
/// times, and the probe of a bound SolidWorks. The real one is <see cref="RotSolidWorksSource"/>; tests
/// give their own. STA thread only.
/// </summary>
internal interface ISolidWorksSource
{
    /// <summary>The SolidWorks monikers in the Running Object Table, by name only: nothing is bound.</summary>
    /// <returns>The entries, one per process id.</returns>
    IReadOnlyList<RunningObjectTable.Entry> Entries();

    /// <summary>A process's start time, or null when it is gone or unreadable.</summary>
    /// <param name="pid">The process id.</param>
    /// <returns>The start time, or null.</returns>
    DateTimeOffset? StartTimeOf(int pid);

    /// <summary>Binds one moniker and asks the object what ranking needs.</summary>
    /// <param name="entry">The moniker.</param>
    /// <returns>The candidate, and the bound object when it may be attached to (the caller owns it from then on); otherwise null, already released.</returns>
    (InstanceCandidate Candidate, object? App) Probe(RunningObjectTable.Entry entry);

    /// <summary>Asks the attached instance's own object what ranking needs; nothing is bound and nothing released.</summary>
    /// <param name="instance">The attached instance.</param>
    /// <returns>The candidate.</returns>
    InstanceCandidate ProbeAttached(AttachedInstance instance);

    /// <summary>Releases a bound object the finder does not hand back.</summary>
    /// <param name="app">The object.</param>
    void Release(object app);
}

/// <summary>The real <see cref="ISolidWorksSource"/>: the Running Object Table and Windows' process reads.</summary>
internal sealed class RotSolidWorksSource : ISolidWorksSource
{
    /// <summary>The one instance.</summary>
    public static RotSolidWorksSource Instance { get; } = new();

    /// <inheritdoc/>
    public IReadOnlyList<RunningObjectTable.Entry> Entries() => RunningObjectTable.SolidWorksEntries();

    /// <inheritdoc/>
    public DateTimeOffset? StartTimeOf(int pid) => SolidWorksFinder.StartTimeOf(pid);

    /// <inheritdoc/>
    public (InstanceCandidate Candidate, object? App) Probe(RunningObjectTable.Entry entry) => SolidWorksFinder.Probe(entry);

    /// <inheritdoc/>
    public InstanceCandidate ProbeAttached(AttachedInstance instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        try
        {
            return SolidWorksFinder.ProbeApp(instance.Pid, (ISldWorks)instance.App, SolidWorksFinder.StartTimeOf).Candidate;
        }
        catch (Exception ex) when (ex is COMException or InvalidComObjectException or InvalidCastException)
        {
            return new InstanceCandidate(instance.Pid, null, false, null, $"{ex.GetType().Name} {ComErrors.Hex(ex.HResult)}: {ex.Message}");
        }
    }

    /// <inheritdoc/>
    public void Release(object app) => ComObjects.ReleaseFinal(app);
}

/// <summary>
/// The real finder (SPEC/01 §5.2, SPEC/02 §9): reads the SolidWorks monikers in the Running Object
/// Table, decides from the slot's selection which of them may be bound at all
/// (<see cref="InstanceRanking.ToBind"/>: never another slot's instance, never one outside a Debug
/// allow list, only the pinned one while a pin holds), binds and probes those (process id,
/// <c>RevisionNumber</c>, start-up completed, active document, process start time), ranks them with
/// <see cref="InstanceRanking"/>, keeps the chosen one and releases the rest. With a pinned process
/// id only that moniker is bound: no other instance is ever asked anything. What each probe read is
/// kept in <see cref="ProbeFacts"/> for the instances scan.
/// </summary>
/// <param name="log">The worker log.</param>
/// <param name="selection">The slot's instance choice; null for none.</param>
/// <param name="facts">Where probes are recorded; null records nowhere.</param>
/// <param name="isRunning">Whether a process with that id and start time runs (null: cannot tell); null asks Windows.</param>
/// <param name="source">The Running Object Table and the probes; null reads the real ones.</param>
internal sealed class SolidWorksFinder(IWorkerLog log, SelectionState? selection = null, ProbeFacts? facts = null, Func<int, DateTimeOffset, bool?>? isRunning = null, ISolidWorksSource? source = null) : ISolidWorksFinder
{
    private readonly SelectionState _selection = selection ?? new SelectionState();
    private readonly Func<int, DateTimeOffset, bool?> _isRunning = isRunning ?? Core.Processes.ProcessIdentity.IsRunning;
    private readonly ISolidWorksSource _source = source ?? RotSolidWorksSource.Instance;
    private string? _lastNote;

    /// <inheritdoc/>
    public (AttachedInstance? Instance, string Reason) Find(int? pinnedPid, AttachedInstance? current = null)
    {
        var entries = _source.Entries();
        var selection = _selection.Current;
        var plan = InstanceRanking.ToBind([.. entries.Select(e => (e.Pid, _source.StartTimeOf(e.Pid)))], selection, pinnedPid, _isRunning);
        var pinnedGeneration = plan.PinnedBy == InstanceRanking.ByTray && plan.PinnedPid is not null ? selection.Pinned : null;
        var constrained = selection.AllowedOnly is not null || selection.Excluded.Count != 0 || pinnedGeneration is not null;
        if (plan.Note != _lastNote && plan.Note is not null)
            log.Event("attach.selection", plan.Note);
        _lastNote = plan.Note;
        if (plan.WaitingReason is { } waiting)
            return (null, waiting);
        var wanted = entries.Where(e => plan.Pids.Contains(e.Pid)).ToList();

        var candidates = new List<InstanceCandidate>(wanted.Count);
        var apps = new Dictionary<int, object>();
        try
        {
            foreach (var entry in wanted)
            {
                if (constrained && !StillAdmitted(entry.Pid, _source.StartTimeOf(entry.Pid)))
                    continue;

                // The attached instance is asked through the object the worker holds: binding its moniker
                // again would hand back the same wrapper, which releasing would take from the connection.
                var attached = current is not null && entry.Pid == current.Pid;
                var (candidate, app) = attached ? (_source.ProbeAttached(current!), null) : _source.Probe(entry);
                candidates.Add(candidate);
                facts?.Record(candidate);
                if (app is not null)
                    apps[entry.Pid] = app;
                log.Event("attach.candidate", $"moniker '{entry.DisplayName}'{(attached ? " (attached)" : "")} pid={candidate.Pid} revision={candidate.Revision ?? "-"} activeDocument={candidate.HasActiveDocument} stillStarting={candidate.StillStarting} started={candidate.Started:O} problem={candidate.Problem ?? "-"}");
            }

            var choice = InstanceRanking.Choose(candidates, plan.PinnedPid, plan.PinnedBy);
            if (choice.Chosen is not { } chosen)
                return (null, choice.Reason);
            // The process may have disappeared or reused a PID during the ROT probe. The connector
            // only receives the selected, still-allowed generation. Rejected wrappers are released below.
            if (!StillAdmitted(chosen.Pid, chosen.Started) ||
                (constrained && _source.StartTimeOf(chosen.Pid) != chosen.Started))
                return (null, $"PID {chosen.Pid} no longer identifies an allowed SolidWorks process generation.");
            if (current is not null && chosen.Pid == current.Pid)
            {
                if (chosen.Started != current.Started)
                    return (null, $"PID {chosen.Pid} is no longer the process attached to (started {current.Started:O})");
                log.Event("attach.chosen", $"pid={chosen.Pid} revision={chosen.Revision}, the instance already attached ({choice.Reason})");
                return (current, choice.Reason);
            }
            if (!apps.Remove(chosen.Pid, out var chosenApp))
                return (null, choice.Reason);
            log.Event("attach.chosen", $"pid={chosen.Pid} revision={chosen.Revision} ({choice.Reason})");
            return (new AttachedInstance(chosen.Pid, chosen.Started!.Value, chosen.Revision!, chosenApp) { Selection = _selection }, choice.Reason);
        }
        finally
        {
            foreach (var app in apps.Values)
                _source.Release(app);
        }

        bool StillAdmitted(int pid, DateTimeOffset? start) =>
            selection.Admits(pid, start) && _selection.Current.Admits(pid, start) &&
            (pinnedGeneration is not { } pin || (pin.Pid == pid && pin.Start == start));
    }

    /// <summary>Binds one moniker and probes it (<see cref="ProbeApp"/>); what is not handed back is released.</summary>
    /// <param name="entry">The moniker.</param>
    /// <returns>The candidate, and the bound object when it may be attached to.</returns>
    internal static (InstanceCandidate Candidate, object? App) Probe(RunningObjectTable.Entry entry)
    {
        object? bound = null;
        try
        {
            bound = RunningObjectTable.TryBind(entry.Pid);
            if (bound is null)
                return (new InstanceCandidate(entry.Pid, null, false, null, "its moniker left the Running Object Table"), null);
            if (bound is not ISldWorks app)
                return (new InstanceCandidate(entry.Pid, null, false, null, "its object does not answer for ISldWorks (still starting?)"), null);

            var probed = ProbeApp(entry.Pid, app, StartTimeOf);
            if (probed.App is not null)
                bound = null; // handed to the caller
            return probed;
        }
        catch (Exception ex) when (ex is COMException or InvalidComObjectException or InvalidCastException)
        {
            return (new InstanceCandidate(entry.Pid, null, false, null, $"{ex.GetType().Name} {ComErrors.Hex(ex.HResult)}: {ex.Message}"), null);
        }
        finally
        {
            ComObjects.ReleaseFinal(bound);
        }
    }

    /// <summary>
    /// Asks a bound instance what ranking needs, in an order that asks a SolidWorks still starting
    /// as little as possible: its process id, its revision, then, for 2024 or newer only, whether
    /// its start-up has completed. One still starting is asked nothing more (not even its active
    /// document: work asked of SolidWorks 2026 before its start-up completed hung it, spike runs
    /// 2026-11-18) and is not handed back; the worker looks again at its next poll.
    /// </summary>
    /// <param name="pid">The process id its moniker names.</param>
    /// <param name="app">The bound application object; the caller releases it unless it is handed back.</param>
    /// <param name="startTimeOf">Reads a process's start time.</param>
    /// <returns>The candidate, and <paramref name="app"/> when it may be attached to (owned by the caller from then on); otherwise null.</returns>
    internal static (InstanceCandidate Candidate, ISldWorks? App) ProbeApp(int pid, ISldWorks app, Func<int, DateTimeOffset?> startTimeOf)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(startTimeOf);
        var comPid = app.GetProcessID();
        if (comPid != pid)
            return (new InstanceCandidate(pid, null, false, null, $"its moniker names PID {pid} but it answers as PID {comPid}"), null);
        var revision = app.RevisionNumber();
        if (InstanceRanking.ParseRevision(revision) is not [>= InstanceRanking.MinimumMajor, ..])
            return (new InstanceCandidate(pid, revision, false, startTimeOf(pid)), null); // unusable; ranking says why
        if (!app.StartupProcessCompleted)
            return (new InstanceCandidate(pid, revision, false, null, StillStarting: true), null);
        var active = app.ActiveDoc;
        var hasActive = active is not null;
        ComObjects.ReleaseFinal(active);
        return (new InstanceCandidate(pid, revision, hasActive, startTimeOf(pid)), app);
    }

    /// <summary>
    /// The process start time, or null when the process is gone or not readable. Read on a
    /// <c>PROCESS_QUERY_LIMITED_INFORMATION</c> handle, so an elevated SolidWorks's is readable too, in
    /// the form <c>Process.StartTime</c> gives (the journal's keys).
    /// </summary>
    internal static DateTimeOffset? StartTimeOf(int pid) => Win32.Processes.ProcessScan.StartTimeOf(pid);
}
