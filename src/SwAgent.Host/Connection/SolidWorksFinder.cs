using System.ComponentModel;
using System.Diagnostics;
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
/// The real finder (SPEC/01 §5.2): reads the SolidWorks monikers in the Running Object Table, binds
/// and probes each (process id, <c>RevisionNumber</c>, start-up completed, active document, process start time),
/// ranks them with <see cref="InstanceRanking"/>, keeps the chosen one and releases the rest. With
/// a pinned process id only that moniker is bound: no other instance is ever asked anything.
/// </summary>
internal sealed class SolidWorksFinder(IWorkerLog log) : ISolidWorksFinder
{
    /// <inheritdoc/>
    public (AttachedInstance? Instance, string Reason) Find(int? pinnedPid)
    {
        var entries = RunningObjectTable.SolidWorksEntries();
        var wanted = pinnedPid is { } pin ? entries.Where(e => e.Pid == pin).ToList() : entries.ToList();

        var candidates = new List<InstanceCandidate>(wanted.Count);
        var apps = new Dictionary<int, ISldWorks>();
        try
        {
            foreach (var entry in wanted)
            {
                var (candidate, app) = Probe(entry);
                candidates.Add(candidate);
                if (app is not null)
                    apps[entry.Pid] = app;
                log.Event("attach.candidate", $"moniker '{entry.DisplayName}' pid={candidate.Pid} revision={candidate.Revision ?? "-"} activeDocument={candidate.HasActiveDocument} stillStarting={candidate.StillStarting} started={candidate.Started:O} problem={candidate.Problem ?? "-"}");
            }

            var choice = InstanceRanking.Choose(candidates, pinnedPid);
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

            var comPid = app.GetProcessID();
            if (comPid != entry.Pid)
                return (new InstanceCandidate(entry.Pid, null, false, null, $"its moniker names PID {entry.Pid} but it answers as PID {comPid}"), null);
            var revision = app.RevisionNumber();
            var stillStarting = !app.StartupProcessCompleted;
            var active = app.ActiveDoc;
            var hasActive = active is not null;
            ComObjects.ReleaseFinal(active);
            var candidate = new InstanceCandidate(entry.Pid, revision, hasActive, StartTimeOf(entry.Pid), StillStarting: stillStarting);
            bound = null; // handed to the caller
            return (candidate, app);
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

    /// <summary>The process start time, or null when the process is gone or not readable (elevated).</summary>
    internal static DateTimeOffset? StartTimeOf(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }
}
