using System.Runtime.InteropServices;
using SwAgent.Core.Ipc;
using SwAgent.Host.Logging;
using SwAgent.Win32.Processes;
using SwAgent.Win32.Windows;

namespace SwAgent.Host.Connection;

/// <summary>
/// The instances scan (SPEC/02 §9.1): on an MTA thread of its own, every 2 s, the <c>SLDWORKS.exe</c>
/// processes of the worker's session (their start time, image version and token elevation, read on a
/// <c>PROCESS_QUERY_LIMITED_INFORMATION</c> handle), which of them have a moniker in the Running Object
/// Table (display names only, never a bind: a bind to a busy SolidWorks would wait as long as its call),
/// their main window's caption (read without a message), and what the attach last read of them
/// (<see cref="ProbeFacts"/>). Nothing in the scan makes a COM call to SolidWorks. A report goes to the
/// bridge as <c>instances</c> when the list changes. With a Debug allow list only the listed instances
/// are seen. A fact that cannot be read is left out of the report, never thrown.
/// </summary>
internal sealed class InstanceScanner : IDisposable
{
    /// <summary>How often the scan runs.</summary>
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(2);

    /// <summary>The executable the scan looks for, without <c>.exe</c>.</summary>
    public const string ProcessName = "SLDWORKS";

    /// <summary>The reason given for an instance another slot owns.</summary>
    public const string OtherSlot = "used by another slot";

    /// <summary>The reason given for an instance still starting.</summary>
    public const string StillStarting = "still starting";

    /// <summary>The reason given for a SolidWorks older than 2024.</summary>
    public const string TooOld = "older than 2024";

    /// <summary>
    /// The reason given for a SolidWorks whose moniker has just left the Running Object Table (SolidWorks revokes it as it
    /// exits, seconds before the process ends), for <see cref="ExitWait"/>: only one still running after that is unreachable.
    /// </summary>
    public const string Closing = "closing";

    /// <summary>
    /// How long a SolidWorks that had a moniker and lost it is reported <see cref="Closing"/> before the elevation
    /// classifier judges it (SPEC/02 §9.3): an exiting SolidWorks is gone well within it, so it is never reported
    /// <c>not-registered</c> on its way out.
    /// </summary>
    public static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(10);

    private readonly InstanceScanSources _sources;
    private readonly SelectionState _selection;
    private readonly ProbeFacts _facts;
    private readonly Action<IpcMessage> _send;
    private readonly IWorkerLog _log;
    private readonly TimeProvider _time;
    private readonly TimeSpan _interval;
    private readonly ManualResetEventSlim _stop = new(false);
    private Thread? _thread;
    private IReadOnlyList<InstanceInfo>? _last;
    private string? _lastProblem;
    private readonly HashSet<(int Pid, DateTimeOffset? Start)> _registered = [];
    private readonly Dictionary<(int Pid, DateTimeOffset? Start), DateTimeOffset> _leftRot = [];

    /// <summary>Creates the scan; it runs once <see cref="Start"/> is called.</summary>
    /// <param name="sources">Where the facts come from (the real ones by default).</param>
    /// <param name="selection">The slot's instance choice (exclusions, the allow list).</param>
    /// <param name="facts">What the attach last read.</param>
    /// <param name="send">Posts a message to the bridge (never blocks).</param>
    /// <param name="log">The worker log.</param>
    /// <param name="time">The clock.</param>
    /// <param name="interval">How often to scan; <see cref="DefaultInterval"/> when null.</param>
    public InstanceScanner(InstanceScanSources sources, SelectionState selection, ProbeFacts facts, Action<IpcMessage> send, IWorkerLog log, TimeProvider time, TimeSpan? interval = null)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(send);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(time);
        _sources = sources;
        _selection = selection;
        _facts = facts;
        _send = send;
        _log = log;
        _time = time;
        _interval = interval ?? DefaultInterval;
    }

    /// <summary>Starts the scan thread (an MTA thread, not the STA, not the thread pool).</summary>
    public void Start()
    {
        if (_thread is not null)
            return;
        _thread = new Thread(Loop) { IsBackground = true, Name = "SwAgent instances scan" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    /// <summary>Scans once and sends a report when the list differs from the last one sent.</summary>
    /// <returns>The report sent, or null when nothing changed or the scan could not run.</returns>
    public InstancesMessage? ScanOnce()
    {
        IReadOnlyList<ProcessFacts> processes;
        IReadOnlySet<int> inRot;
        IReadOnlyDictionary<int, string> titles;
        try
        {
            processes = _sources.Processes();
            inRot = _sources.RotPids();
            titles = _sources.Titles();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            var problem = $"{ex.GetType().Name}: {ex.Message}";
            if (problem != _lastProblem)
                _log.Event("instances.scanFailed", problem);
            _lastProblem = problem;
            return null;
        }
        _lastProblem = null;
        var now = _time.GetUtcNow();
        TrackRegistrations(processes, inRot, now);
        var list = Build(processes, inRot, titles, _facts, _selection.Current, _sources.SelfElevated, now, _leftRot);
        if (_last is { } last && last.SequenceEqual(list))
            return null;
        _last = list;
        var report = new InstancesMessage(list, now);
        _send(report);
        return report;
    }

    /// <summary>
    /// The report from the facts read (pure, for tests). An instance in the Running Object Table is
    /// usable unless its revision (as the attach read it, else its executable's version) is older
    /// than 2024, it said it is still starting, or it did not answer the attach; one without a moniker
    /// is <see cref="StillStarting"/> for its first 30 s, then unreachable by the elevation classifier
    /// (SPEC/02 §9.3); one whose moniker left the table less than <see cref="ExitWait"/> ago is <see cref="Closing"/>
    /// (an exiting SolidWorks revokes it first). Another slot's instance is listed, not usable; with a Debug allow list,
    /// only the listed instances appear.
    /// </summary>
    /// <param name="processes">The SolidWorks processes of the session.</param>
    /// <param name="inRot">The process ids with a moniker in the Running Object Table.</param>
    /// <param name="titles">Main window captions by process id.</param>
    /// <param name="facts">What the attach last read.</param>
    /// <param name="selection">The slot's instance choice.</param>
    /// <param name="selfElevated">Whether the worker runs elevated.</param>
    /// <param name="now">Now.</param>
    /// <param name="leftRot">When each process (by id and start time) that had a moniker was first seen without it; null: none.</param>
    /// <returns>The list, by process id.</returns>
    public static IReadOnlyList<InstanceInfo> Build(
        IReadOnlyList<ProcessFacts> processes,
        IReadOnlySet<int> inRot,
        IReadOnlyDictionary<int, string> titles,
        ProbeFacts facts,
        InstanceSelection selection,
        bool selfElevated,
        DateTimeOffset now,
        IReadOnlyDictionary<(int Pid, DateTimeOffset? Start), DateTimeOffset>? leftRot = null)
    {
        ArgumentNullException.ThrowIfNull(processes);
        ArgumentNullException.ThrowIfNull(inRot);
        ArgumentNullException.ThrowIfNull(titles);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(selection);
        var list = new List<InstanceInfo>(processes.Count);
        foreach (var process in processes.OrderBy(p => p.Pid))
        {
            if (selection.AllowedOnly is not null && !selection.Admits(process.Pid, process.Start))
                continue; // a Debug allow list: the scan sees nothing else (SPEC/02 §2)
            var registered = inRot.Contains(process.Pid);
            var probe = registered ? facts.For(process.Pid, process.Start) : null;
            var leftAt = leftRot is not null && leftRot.TryGetValue((process.Pid, process.Start), out var at) ? at : (DateTimeOffset?)null;
            var (usable, reason, certain) = Judge(process, registered, probe, selection, selfElevated, now, leftAt);
            var wasRegistered = !registered && leftAt is not null && reason is not null ? true : (bool?)null;
            list.Add(new InstanceInfo(
                process.Pid,
                registered,
                usable,
                process.Start,
                process.ExeVersion,
                probe?.Revision,
                probe?.StartupDone,
                reason,
                certain,
                titles.TryGetValue(process.Pid, out var title) && title.Length > 0 ? title : null,
                wasRegistered));
        }
        return list;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _stop.Set();
        // A scan still running past the wait (a hung window read) keeps the event: the thread waits on it once more and ends.
        if (_thread is null || _thread.Join(TimeSpan.FromSeconds(5)))
            _stop.Dispose();
    }

    private static (bool Usable, string? Reason, bool? Certain) Judge(ProcessFacts process, bool registered, ProbeFact? probe, InstanceSelection selection, bool selfElevated, DateTimeOffset now, DateTimeOffset? leftRot)
    {
        if (process.Start is { } start && selection.Excluded.Contains(new InstanceRef(process.Pid, start)))
            return (false, OtherSlot, null);
        if (!registered && leftRot is { } left && now - left < ExitWait)
            return (false, Closing, null);
        if (!registered)
        {
            return ElevationClassifier.Classify(process, inRot: false, selfElevated, now) is { } unreachable
                ? (false, unreachable.Reason, unreachable.Certain)
                : (false, StillStarting, null);
        }
        var major = InstanceRanking.ParseRevision(probe?.Revision) is [var revisionMajor, ..] ? revisionMajor : process.ExeMajor;
        if (major is { } m && m < InstanceRanking.MinimumMajor)
            return (false, TooOld, null);
        if (probe?.StartupDone == false)
            return (false, StillStarting, null);
        if (probe?.Problem is { } problem)
            return (false, "did not answer: " + problem, null);
        return (true, null, null);
    }

    // Which processes have a moniker now, and since when each that had one is without it (SPEC/02 §9.3: an exiting
    // SolidWorks revokes its moniker seconds before it ends). Processes no longer running are forgotten.
    private void TrackRegistrations(IReadOnlyList<ProcessFacts> processes, IReadOnlySet<int> inRot, DateTimeOffset now)
    {
        var running = processes.Select(p => (p.Pid, p.Start)).ToHashSet();
        _registered.RemoveWhere(key => !running.Contains(key));
        foreach (var key in _leftRot.Keys.Where(key => !running.Contains(key)).ToList())
            _leftRot.Remove(key);
        foreach (var key in running)
        {
            if (inRot.Contains(key.Pid))
            {
                _registered.Add(key);
                _leftRot.Remove(key);
            }
            else if (_registered.Contains(key))
            {
                _leftRot.TryAdd(key, now);
            }
        }
    }

    private void Loop()
    {
        do
        {
            try
            {
                ScanOnce();
            }
#pragma warning disable CA1031 // The scan is a report: a failure is logged and the next scan tried; the worker goes on.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _log.Event("instances.scanFailed", $"{ex.GetType().Name}: {ex.Message}");
            }
        }
        while (!_stop.Wait(_interval));
    }
}

/// <summary>Where the instances scan reads its facts; tests give their own.</summary>
internal sealed class InstanceScanSources
{
    /// <summary>The SolidWorks processes of the worker's session.</summary>
    public Func<IReadOnlyList<ProcessFacts>> Processes { get; init; } = () => ProcessScan.InSession(InstanceScanner.ProcessName);

    /// <summary>The process ids of the SolidWorks monikers in the Running Object Table, by display name only.</summary>
    public Func<IReadOnlySet<int>> RotPids { get; init; } = () => RunningObjectTable.SolidWorksEntries().Select(e => e.Pid).ToHashSet();

    /// <summary>Main window captions by process id.</summary>
    public Func<IReadOnlyDictionary<int, string>> Titles { get; init; } = () => WindowSnapshot.MainWindowTitles(WindowSnapshot.TopLevel());

    /// <summary>Whether the worker runs elevated (read once).</summary>
    public bool SelfElevated { get; init; } = ProcessScan.SelfElevated();
}
