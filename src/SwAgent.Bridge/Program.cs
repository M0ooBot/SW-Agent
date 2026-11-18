using System.ComponentModel;
using System.IO;
using System.Windows;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Tray;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;

namespace SwAgent.Bridge;

/// <summary>
/// The bridge's entry point (SPEC/01 §5.1, §11): <c>--dump-tools &lt;file&gt;</c> writes the tool list and
/// exits before the mutex, the tray or the worker; otherwise the bridge takes its single-instance mutex
/// (a second bridge exits at once), starts the worker and the agent pipe, and shows the tray icon until
/// Quit.
/// </summary>
internal static class Program
{
    /// <summary>Runs the bridge.</summary>
    /// <param name="args">The command line (<see cref="BridgeOptions"/>).</param>
    /// <returns>0, or 1 when the bridge could not run (or lost its pipe), or 2 for a bad command line.</returns>
    [STAThread]
    private static int Main(string[] args)
    {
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
        {
            try
            {
                ToolCatalog.Dump(dump);
                return 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                Console.Error.WriteLine($"--dump-tools failed: {ex.Message}");
                return 1;
            }
        }

        var log = new FileBridgeLog(DataRoot.ForCurrentUser(options.Instance).LogsDir);
        using var instance = SingleInstance.TryAcquire(Endpoints.BridgeMutexName(CurrentUser.Sid(), options.Instance));
        if (instance is null)
        {
            log.Event("bridge.alreadyRunning", "another bridge holds the mutex; exiting");
            return 0;
        }

        BridgeHost host;
        try
        {
            host = new BridgeHost(BridgeConfig.ForProduct(options, log));
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            log.Event("bridge.failed", ex.ToString());
            if (!options.TestHeadless) // a headless test bridge never waits on a dialog: the log and the exit code say it
                MessageBox.Show($"SW-Agent could not start: {ex.Message}", "SW-Agent", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var pipe = host.Start();
        int exitCode;
        using (options.TestHeadless ? QuitWhenInputCloses(app, log) : new TrayIcon(host, options.Instance, app.Shutdown))
        {
            _ = pipe.ContinueWith(
                t => app.Dispatcher.BeginInvoke(() =>
                {
                    var why = $"SW-Agent cannot open its agent pipe: {t.Exception?.GetBaseException().Message}. Is another SW-Agent running?";
                    log.Event("bridge.pipeFailed", why);
                    if (!options.TestHeadless)
                        MessageBox.Show(why, "SW-Agent", MessageBoxButton.OK, MessageBoxImage.Error);
                    app.Shutdown(1);
                }),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
            exitCode = app.Run();
        }

        // Off the UI thread: the stop awaits work that may post back to it.
        Task.Run(async () => await host.DisposeAsync().ConfigureAwait(false)).GetAwaiter().GetResult();
        log.Event("bridge.exit", $"code={exitCode}");
        return exitCode;
    }

    /// <summary>
    /// <c>--test-headless</c> (Debug builds): no tray icon; the standard input stands in for the tray's
    /// Quit, so a test that started the bridge stops it cleanly by closing it.
    /// </summary>
    private static IDisposable? QuitWhenInputCloses(Application app, FileBridgeLog log)
    {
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
            app.Dispatcher.BeginInvoke(() => app.Shutdown());
        })
        {
            IsBackground = true,
            Name = "SwAgent headless quit",
        };
        reader.Start();
        return null;
    }
}
