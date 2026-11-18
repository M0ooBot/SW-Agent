using System.Globalization;
using System.IO;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Knowledge;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Timing;
using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Worker;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;

namespace SwAgent.Bridge;

/// <summary>
/// The bridge without its tray (DESIGN.md §4, SPEC/01 §5): the agent pipe and its MCP sessions, the job
/// queue, the worker supervisor, the knowledge tools, <c>kit_help</c>, the result cap and the timing
/// log, wired together. UI-free: the tray shows <see cref="Supervisor"/>'s state and calls
/// <see cref="Retry"/> and <see cref="StopAsync"/>; tests build it with a fake worker and their own
/// pipe name.
/// </summary>
internal sealed class BridgeHost : IAsyncDisposable
{
    /// <summary>Results older than this are pruned at start (SPEC/01 §5.1).</summary>
    public static readonly TimeSpan ResultRetention = TimeSpan.FromDays(7);

    private readonly IBridgeLog _log;
    private readonly WorkerJob? _job; // disposed last: it ends any worker still running
    private readonly JobScheduler _scheduler;
    private readonly KnowledgeService _knowledge;
    private readonly AgentPipeServer _pipeServer;
    private readonly CancellationTokenSource _stop = new();
    private readonly DataRoot _dataRoot;
    private readonly TimeProvider _time;
    private Task? _pipeTask;
    private Task? _knowledgeLoad;
    private int _stopped;

    /// <summary>Builds the bridge.</summary>
    /// <param name="config">What to build it from.</param>
    public BridgeHost(BridgeConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        _dataRoot = config.DataRoot;
        _log = config.Log;
        _time = config.Time;
        _job = config.UseJobObject ? new WorkerJob() : null;
        Supervisor = new WorkerSupervisor(config.Supervisor, _job, _log, config.Time);
        var cut = new ResultCut(_dataRoot.ResultsDir, config.Drives);
        _scheduler = new JobScheduler(Supervisor, _log, config.Drives, cut, config.Time, config.Scheduler);
        _knowledge = config.Knowledge;
        var versions = BridgeVersions.Current(_knowledge.PackageVersion);
        Versions = versions;
        var dispatcher = new ToolDispatcher(new DispatcherServices(
            config.Catalog,
            _scheduler,
            Supervisor.Snapshot,
            _knowledge,
            config.KitHelp,
            cut,
            new TimingLog(_dataRoot, _log),
            versions,
            config.Drives,
            _log,
            config.Dispatcher));
        var sessions = new McpSessionHost(config.Catalog, dispatcher, versions.Bridge);
        _pipeServer = new AgentPipeServer(config.PipeName, sessions.ServeAsync, _log);
    }

    /// <summary>The worker supervisor (state for the tray).</summary>
    public WorkerSupervisor Supervisor { get; }

    /// <summary>The versions <c>sw_status</c> reports.</summary>
    public BridgeVersions Versions { get; }

    /// <summary>The data root.</summary>
    public string DataRootPath => _dataRoot.Root;

    /// <summary>What the last Quit may have left in SolidWorks when it had to kill the worker (<see cref="QuitReport"/>), read at <see cref="Start"/>; null when nothing.</summary>
    public QuitReportFound? QuitReportAtStart { get; private set; }

    /// <summary>Starts the worker, the pipe server, and (in the background) the knowledge package.</summary>
    /// <returns>The pipe server's task: it faults when the pipe name cannot be taken.</returns>
    public Task Start()
    {
        _log.Event("bridge.start", $"version={Versions.Bridge} dataRoot={_dataRoot.Root}");
        QuitReportAtStart = QuitReport.Take(_dataRoot, _log);
        PruneResults();
        _knowledgeLoad = Task.Run(() =>
        {
            if (!_knowledge.TryLoad(out var problem))
                _log.Event("knowledge.notLoaded", problem ?? "");
            else
                _log.Event("knowledge.loaded", _knowledge.PackageVersion);
        });
        Supervisor.Start();
        _pipeTask = Task.Run(() => _pipeServer.RunAsync(_stop.Token));
        _pipeTask.ContinueWith(
            t => _log.Event("pipe.failed", t.Exception?.GetBaseException().Message ?? "unknown"),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
        return _pipeTask;
    }

    /// <summary>Tray Retry.</summary>
    public void Retry() => Supervisor.Retry();

    /// <summary>Stops sessions, then the worker (asked to shut down, 30 s).</summary>
    /// <returns>A task that ends when stopped.</returns>
    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
            return;
        _log.Event("bridge.stop");
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_pipeTask is { } pipe)
        {
            try
            {
                await pipe.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                _log.Event("bridge.pipeStop", ex.GetType().Name);
            }
        }
        await Supervisor.StopAsync().ConfigureAwait(false);
        if (Supervisor.KilledAtStop)
            QuitReport.WriteIfNeeded(_dataRoot, _log, _time);
        if (_knowledgeLoad is { } load)
        {
            try
            {
                await load.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _log.Event("bridge.knowledgeStillLoading");
            }
        }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _scheduler.Dispose();
        await Supervisor.DisposeAsync().ConfigureAwait(false);
        _knowledge.Dispose();
        _job?.Dispose(); // ends any worker still running
        _stop.Dispose();
    }

    private void PruneResults()
    {
        try
        {
            if (!Directory.Exists(_dataRoot.ResultsDir))
                return;
            var cutoff = DateTime.UtcNow - ResultRetention;
            var pruned = 0;
            foreach (var path in Directory.EnumerateFiles(_dataRoot.ResultsDir, "*.json"))
            {
                if (File.GetLastWriteTimeUtc(path) < cutoff)
                {
                    File.Delete(path);
                    pruned++;
                }
            }
            if (pruned > 0)
                _log.Event("results.pruned", pruned.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Event("results.pruneFailed", ex.Message);
        }
    }
}

/// <summary>What a <see cref="BridgeHost"/> is built from; <see cref="ForProduct"/> gives the real one.</summary>
/// <param name="DataRoot">The data root.</param>
/// <param name="PipeName">The agent pipe name.</param>
/// <param name="Catalog">The tools.</param>
/// <param name="Supervisor">The worker settings.</param>
/// <param name="Knowledge">The knowledge tools.</param>
/// <param name="KitHelp">The Kit reference.</param>
/// <param name="Log">The bridge log.</param>
/// <param name="Drives">Mapped-drive answers for rendering paths for WSL callers.</param>
/// <param name="Time">The clock.</param>
/// <param name="Scheduler">The queue timings.</param>
/// <param name="Dispatcher">The inline window.</param>
/// <param name="UseJobObject">Whether workers go into a kill-on-close job object (always, in the product).</param>
internal sealed record BridgeConfig(
    DataRoot DataRoot,
    string PipeName,
    ToolCatalog Catalog,
    SupervisorOptions Supervisor,
    KnowledgeService Knowledge,
    KitHelp KitHelp,
    IBridgeLog Log,
    IPathSystem? Drives,
    TimeProvider Time,
    SchedulerOptions Scheduler,
    DispatcherOptions Dispatcher,
    bool UseJobObject = true)
{
    /// <summary>The worker's file name.</summary>
    public const string WorkerFileName = "SwAgent.Host.exe";

    /// <summary>
    /// The worker's folder under the bridge's: the worker is a self-contained app with its own
    /// runtime set, which must not share files with the bridge's (SPEC/01 §3, §10).
    /// </summary>
    public const string WorkerFolderName = "worker";

    /// <summary>The worker executable for a bridge in <paramref name="bridgeDirectory"/>: <c>worker\SwAgent.Host.exe</c> under it.</summary>
    /// <param name="bridgeDirectory">The bridge's folder.</param>
    /// <returns>The path.</returns>
    public static string WorkerExePath(string bridgeDirectory) => Path.Combine(bridgeDirectory, WorkerFolderName, WorkerFileName);

    /// <summary>The product's configuration for these options.</summary>
    /// <param name="options">The command line.</param>
    /// <param name="log">The bridge log.</param>
    /// <returns>The configuration.</returns>
    public static BridgeConfig ForProduct(BridgeOptions options, IBridgeLog log)
    {
        ArgumentNullException.ThrowIfNull(options);
        var dataRoot = DataRoot.ForCurrentUser(options.Instance);
        var drives = new WindowsPathSystem();
        return new BridgeConfig(
            dataRoot,
            Endpoints.AgentPipeName(CurrentUser.Sid(), options.Instance),
            ToolCatalog.ForBridge(options.TestSleepJob),
            new SupervisorOptions(
                new WorkerLaunch(WorkerExePath(AppContext.BaseDirectory), options.WorkerArguments()),
                KillGate.Spike1Settled),
            KnowledgeService.ForPinnedPackage(dataRoot),
            KitHelp.NextToBridge(drives),
            log,
            drives,
            TimeProvider.System,
            SchedulerOptions.Default,
            DispatcherOptions.Default);
    }
}
