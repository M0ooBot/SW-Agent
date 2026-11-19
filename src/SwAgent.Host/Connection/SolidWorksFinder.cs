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
internal sealed record AttachedInstance(int Pid, DateTimeOffset Started, string Revision, object App);

/// <summary>Finds the SolidWorks to attach to. Called on the STA thread.</summary>
internal interface ISolidWorksFinder
{
    /// <summary>Probes the running instances and binds the one to attach to.</summary>
    /// <param name="pinnedPid">The only process id allowed (<c>--sw-pid</c>), or null to rank.</param>
    /// <returns>The instance, owned by the caller; or null with the reason when none is usable.</returns>
    (AttachedInstance? Instance, string Reason) Find(int? pinnedPid);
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
internal sealed class SolidWorksFinder(IWorkerLog log, SelectionState? selection = null, ProbeFacts? facts = null, Func<int, DateTimeOffset, bool?>? isRunning = null) : ISolidWorksFinder
{
    private readonly SelectionState _selection = selection ?? new SelectionState();
    private readonly Func<int, DateTimeOffset, bool?> _isRunning = isRunning ?? Core.Processes.ProcessIdentity.IsRunning;
    private string? _lastNote;

    /// <inheritdoc/>
    public (AttachedInstance? Instance, string Reason) Find(int? pinnedPid)
    {
        var entries = RunningObjectTable.SolidWorksEntries();
        var plan = InstanceRanking.ToBind([.. entries.Select(e => (e.Pid, StartTimeOf(e.Pid)))], _selection.Current, pinnedPid, _isRunning);
        if (plan.Note != _lastNote && plan.Note is not null)
            log.Event("attach.selection", plan.Note);
        _lastNote = plan.Note;
        if (plan.WaitingReason is { } waiting)
            return (null, waiting);
        var wanted = entries.Where(e => plan.Pids.Contains(e.Pid)).ToList();

        var candidates = new List<InstanceCandidate>(wanted.Count);
        var apps = new Dictionary<int, ISldWorks>();
        try
        {
            foreach (var entry in wanted)
            {
                var (candidate, app) = Probe(entry);
                candidates.Add(candidate);
                facts?.Record(candidate);
                if (app is not null)
                    apps[entry.Pid] = app;
                log.Event("attach.candidate", $"moniker '{entry.DisplayName}' pid={candidate.Pid} revision={candidate.Revision ?? "-"} activeDocument={candidate.HasActiveDocument} stillStarting={candidate.StillStarting} started={candidate.Started:O} problem={candidate.Problem ?? "-"}");
            }

            var choice = InstanceRanking.Choose(candidates, plan.PinnedPid, plan.PinnedBy);
            if (choice.Chosen is not { } chosen || !apps.Remove(chosen.Pid, out var chosenApp))
                return (null, choice.Reason);
            log.Event("attach.chosen", $"pid={chosen.Pid} revision={chosen.Revision} ({choice.Reason})");
            return (new AttachedInstance(chosen.Pid, chosen.Started!.Value, chosen.Revision!, chosenApp), choice.Reason);
        }
        finally
        {
            foreach (var app in apps.Values)
                ComObjects.ReleaseFinal(app);
        }
    }

    private static (InstanceCandidate Candidate, ISldWorks? App) Probe(RunningObjectTable.Entry entry)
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
