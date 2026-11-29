using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using SwAgent.Bridge.Knowledge;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Release;
using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Tray;
using SwAgent.Bridge.Updates;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;

namespace SwAgent.Bridge;

/// <summary>
/// The bridge's entry point (SPEC/01 §5.1, §11; SPEC/02 §11): <c>--dump-tools &lt;file&gt;</c> and
/// <c>--write-tools-json &lt;file&gt;</c> write their file and exit before the mutex, the tray or the worker, as the
/// knowledge CLI modes (<c>--install-pinned-knowledge</c>, Debug <c>--install-knowledge-zip</c>, SPEC/03 §13.5) do their work;
/// otherwise the bridge takes its single-instance mutex (a second bridge exits at once), creates its quit
/// event, registers for a restart after a crash, starts the worker and the agent pipe, listens on the quit
/// event, and shows the tray icon until Quit.
/// </summary>
internal static class Program
{
    /// <summary>Runs the bridge.</summary>
    /// <param name="args">The command line (<see cref="BridgeOptions"/>).</param>
    /// <returns>0, or 1 when the bridge could not run (or lost its pipe), or 2 for a bad command line.</returns>
    [STAThread]
    private static int Main(string[] args)
    {
        if (ReleaseLifecycle.IsPackaged)
        {
            ReleaseLifecycle.CreateVelopackApp().Run();
            if (!ReleaseLifecycle.IsInstalled(DataRoot.ForCurrentUser(null)))
            {
                const string message = "Start SW-Agent from its Windows installer or Start menu shortcut.";
                if (args.Length == 0)
                    MessageBox.Show(message, "SW-Agent", MessageBoxButton.OK, MessageBoxImage.Information);
                else
                    Console.Error.WriteLine(message);
                return 1;
            }
            args = ReleaseLifecycle.WithFirstRunSetup(args);
        }
        if (args is ["--activate-notification", var uri])
            return DesktopNotifications.Activate(uri);

        BridgeOptions options;
        try
        {
            options = BridgeOptions.Parse(args, BridgeOptions.TestSwitchesAllowed);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine(BridgeOptions.Usage);
            return 2;
        }

        if (options.DumpToolsPath is { } dump)
            return WriteFile("--dump-tools", () => ToolCatalog.Dump(dump));
        if (options.WriteToolsJsonPath is { } toolsJson)
            return WriteFile("--write-tools-json", () => ToolsJson.Write(toolsJson, BridgeVersions.Current().Bridge, DateTimeOffset.UtcNow));
        // SPEC/03 §13.5: before the mutex, so they work beside a running bridge; the knowledge lock orders them with it.
        if (options.InstallPinnedKnowledge || options.InstallKnowledgeZipPath is not null || options.GeneratePlugin)
            return KnowledgeCli.Run(options);

        var dataRoot = DataRoot.ForCurrentUser(options.Instance);
        var log = new FileBridgeLog(dataRoot.LogsDir);
        // Only the packaged release runs VelopackApp, so only it can ask Velopack about its install. A development
        // install's bridge reading VelopackLocator.Current throws and crashes at every start.
        var activation = options.Instance is null && ReleaseLifecycle.IsPackaged ? ReleaseActivation.ForProduct(dataRoot) : null;
        string? trial = null;
        if (activation is { IsPending: true })
        {
            try
            {
                trial = activation.ReadTrial();
                if (trial is null)
                {
                    log.Event("appUpdate.awaitingRestart", "The update helper owns this restart.");
                    return 0;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                log.Event("appUpdate.trialRefused", ex.Message);
                return 1;
            }
        }
        bool migrateDev;
        try
        {
            if (trial is null)
                ReleaseLifecycle.RecoverInterruptedStartup(dataRoot);
            if (!ReleaseLifecycle.ConfirmMigration(options, dataRoot, out migrateDev))
                return 0;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            log.Event("release.recoveryFailed", ex.Message);
            StartFailed(options, dataRoot, log, $"SW-Agent could not restore its startup configuration: {ex.Message}");
            return 1;
        }
        var sid = CurrentUser.Sid();
        using var instance = SingleInstance.TryAcquire(Endpoints.BridgeMutexName(sid, options.Instance));
        if (instance is null)
        {
            log.Event("bridge.alreadyRunning", "another bridge holds the mutex; exiting");
            if (migrateDev)
                MessageBox.Show("Quit the development tray, then launch the packaged SW-Agent again.",
                    "SW-Agent", MessageBoxButton.OK, MessageBoxImage.Information);
            return 0;
        }

        // Right after the mutex: whoever finds the mutex (the dev install, a test) finds the event within moments.
        QuitEvent quitEvent;
        try
        {
            quitEvent = QuitEvent.Create(Endpoints.BridgeQuitEventName(sid, options.Instance), log);
        }
        catch (Exception ex) when (QuitEvent.IsCreateFailure(ex))
        {
            log.Event("bridge.failed", "quit event: " + ex);
            if (trial is null)
                StartFailed(options, dataRoot, log, $"SW-Agent could not create its quit event: {ex.Message}");
            return 1;
        }
        using var quitEventLease = quitEvent;
        RegisterRestart(options, args, log);

        BridgeHost host;
        try
        {
            if (trial is null)
                ReleaseLifecycle.Prepare(dataRoot, migrateDev);
            var approvals = options.TestHeadless ? null : new WriteApprovalPresenter(Dispatcher.CurrentDispatcher);
#if DEBUG
            if (approvals is not null && options.TestApproveWrites)
                approvals.TestApprovalTarget = options.TestAllow![0];
#endif
            host = new BridgeHost(BridgeConfig.ForProduct(options, log) with { WriteApprovalPresenter = approvals });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            log.Event("bridge.failed", ex.ToString());
            if (trial is null)
                StartFailed(options, dataRoot, log, $"SW-Agent could not start: {ex.Message}");
            return 1;
        }

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        // The host stops while the tray still shows: a kill waiting for a SolidWorks dialog (a held call at Quit, SPEC/02 §6)
        // tells the user in the tray which one to answer. The application ends once it has stopped.
        host.QuitRequested += _ => Task.Run(async () =>
        {
            try
            {
                await host.StopAsync().ConfigureAwait(false);
            }
            finally
            {
                await app.Dispatcher.BeginInvoke(() => app.Shutdown());
            }
        });
        using var review = new KnowledgeReviewController(host.Knowledge, app.Dispatcher, !options.TestDialogNoActivate, log);
        int exitCode;
        quitEvent.Listen(() => host.RequestQuit("the quit event"));
        using (var updater = options.TestHeadless ? null : activation?.CreateUpdater(host, log))
        using (options.TestHeadless ? QuitWhenInputCloses(host, log) : null)
        using (CrashLater(options, log))
        {
            TrayIcon? tray = null;
            void StartTray()
            {
                if (!options.TestHeadless)
                    tray = new TrayIcon(host, options.Instance, host.QuitByUser, log, updater);
                updater?.Start();
                if (options.FirstRunAgentSetup)
                    tray?.OpenAgentSetup(firstRun: true);
            }

            try
            {
                if (trial is null)
                    StartTray();
                var pipe = host.Start(updateTrial: trial is not null);
                if (trial is not null && activation is not null)
                    _ = activation.CompleteTrialAsync(trial, host, log, () =>
                    {
                        ReleaseLifecycle.Prepare(dataRoot, migrate: false, updateTrial: trial);
                        host.CompleteStartup(updateTrial: true);
                    }, () =>
                    {
                        host.CommitStartup();
                        _ = app.Dispatcher.BeginInvoke(StartTray);
                    });
                _ = pipe.ContinueWith(
                    t => app.Dispatcher.BeginInvoke(() =>
                    {
                        var why = $"SW-Agent cannot open its agent pipe: {t.Exception?.GetBaseException().Message}. Is another SW-Agent running?";
                        log.Event("bridge.pipeFailed", why);
                        if (trial is null)
                            StartFailed(options, dataRoot, log, why);
                        app.Shutdown(1);
                    }),
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted,
                    TaskScheduler.Default);
                exitCode = app.Run();
            }
            finally
            {
                tray?.Dispose();
            }
        }
        quitEvent.StopListening(); // no quit through the event while the host stops


        // Off the UI thread: the stop awaits work that may post back to it.
        Task.Run(async () => await host.DisposeAsync().ConfigureAwait(false)).GetAwaiter().GetResult();
        log.Event("bridge.exit", $"code={exitCode}");
        return exitCode;
    }

    private static int WriteFile(string what, Action write)
    {
        try
        {
            write();
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Console.Error.WriteLine($"{what} failed: {ex.Message}");
            return 1;
        }
    }

    /// <summary>
    /// A start that failed (SPEC/02 §11.6): written to <c>start-failed.json</c>, so shims stop starting a broken
    /// install, and shown in a message box unless nobody asked for the bridge on screen (the task started it
    /// for a shim) or it is a headless test bridge.
    /// </summary>
    private static void StartFailed(BridgeOptions options, DataRoot dataRoot, FileBridgeLog log, string why)
    {
        var path = dataRoot.StartFailedPath;
        try
        {
            BridgeStartMarkers.WriteStartFailed(path, DateTimeOffset.UtcNow, why);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Event("bridge.startFailedNotWritten", $"{path}: {ex.Message}");
        }
        if (!options.StartedByTask && !options.TestHeadless)
            MessageBox.Show(why, "SW-Agent", MessageBoxButton.OK, MessageBoxImage.Error);
    }

    /// <summary>
    /// <c>RegisterApplicationRestart</c> (SPEC/02 §11.5): Windows restarts a bridge that crashed after running
    /// 60 s, with its own arguments; a kill is not a crash. A test instance registers only with
    /// <c>--test-crash-after</c>.
    /// </summary>
    private static void RegisterRestart(BridgeOptions options, string[] args, FileBridgeLog log)
    {
        if (!options.RegistersRestart)
            return;
        var commandLine = BridgeOptions.RestartCommandLine(args);
        var hr = BridgeNative.RegisterRestart(commandLine, BridgeNative.RestartNoPatch | BridgeNative.RestartNoReboot);
        log.Event("bridge.restartRegistered", hr == 0 ? $"args={commandLine}" : $"failed hr=0x{hr:X8}");
    }

    /// <summary><c>--test-crash-after</c> (Debug builds): fails fast after the given time, so Windows Error Reporting sees a crash.</summary>
    private static System.Threading.Timer? CrashLater(BridgeOptions options, FileBridgeLog log)
    {
        if (options.TestCrashAfter is not { } after)
            return null;
        log.Event("bridge.crashScheduled", after.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture) + " s");
        return new System.Threading.Timer(_ =>
        {
            log.Event("bridge.crashing", "--test-crash-after");
            Environment.FailFast("SW-Agent test crash (--test-crash-after).");
        }, null, after, Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// <c>--test-headless</c> (Debug builds): no tray icon. Besides the quit event, the standard input stands in
    /// for the tray's Quit, so a test that started the bridge stops it by closing it, but only when the bridge
    /// was started with one (SPEC/02 §11.3): a task-started bridge has none, and in a WinExe
    /// <c>Console.OpenStandardInput()</c> is then <c>Stream.Null</c>, which would read as an immediate end.
    /// </summary>
    private static IDisposable? QuitWhenInputCloses(BridgeHost host, FileBridgeLog log)
    {
        if (!BridgeNative.HasStandardInput())
        {
            log.Event("bridge.headless", "no standard input: quits on its quit event only");
            return null;
        }
        var reader = new Thread(() =>
        {
            try
            {
                using var input = Console.OpenStandardInput();
                var buffer = new byte[256];
                while (input.Read(buffer, 0, buffer.Length) > 0)
                {
                }
            }
            catch (IOException)
            {
                // closed: quit as well
            }
            log.Event("bridge.quit", "standard input closed (--test-headless)");
            host.RequestQuit("standard input closed (--test-headless)");
        })
        {
            IsBackground = true,
            Name = "SwAgent headless quit",
        };
        reader.Start();
        return null;
    }
}
