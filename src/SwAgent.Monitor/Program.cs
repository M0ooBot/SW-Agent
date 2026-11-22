using System.Runtime.InteropServices;
using System.Text;
using SwAgent.Core;
using SwAgent.Core.Ipc;

namespace SwAgent.Monitor;

internal static partial class Program
{
    private const int VirtualTerminal = 4;

    public static async Task<int> Main(string[] args)
    {
        string? instance = null;
        if (args is ["--instance", var name] && InstanceName.IsValid(name))
            instance = name;
        else if (args.Length != 0)
        {
            Console.Error.WriteLine("Usage: SwAgent.Monitor [--instance name]");
            return 2;
        }

        var output = GetStdHandle(-11);
        if (Console.IsInputRedirected || Console.IsOutputRedirected
            || !GetConsoleMode(output, out var mode) || !SetConsoleMode(output, mode | VirtualTerminal))
        {
            Console.Error.WriteLine("SW-Agent Monitor needs an interactive terminal.");
            return 1;
        }

        Console.OutputEncoding = new UTF8Encoding(false);
        using var cancellation = new CancellationTokenSource();
        var view = new MonitorView();
        var watcher = MonitorPipe.WatchAsync(Endpoints.AgentPipeName(CurrentUser.Sid(), instance), view, cancellation.Token);
        Console.CancelKeyPress += Cancel;
        Console.Write("\u001b[?1049h\u001b[?25l");
        try
        {
            string? displayed = null;
            var size = (Width: 0, Height: 0);
            var screen = new MonitorScreen("");
            while (!cancellation.IsCancellationRequested)
            {
                while (Console.KeyAvailable)
                {
                    var key = Console.ReadKey(intercept: true).Key;
                    if (key == ConsoleKey.Q)
                        return 0;
                    view.OnKey(key, screen.DetailMax, screen.DetailPage);
                }
                var nextSize = (Console.WindowWidth, Console.WindowHeight);
                screen = MonitorRender.Draw(view.Frame(), nextSize.Item1, nextSize.Item2);
                if (screen.Text != displayed || size != nextSize)
                {
                    Console.Write("\u001b[H" + screen.Text + "\u001b[J");
                    displayed = screen.Text;
                    size = nextSize;
                }
                await Task.Delay(100, cancellation.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            await cancellation.CancelAsync().ConfigureAwait(false);
            try { await watcher.ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            Console.Write("\u001b[0m\u001b[?25h\u001b[?1049l");
            _ = SetConsoleMode(output, mode);
            Console.CancelKeyPress -= Cancel;
        }
        return 0;

        void Cancel(object? sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            cancellation.Cancel();
        }
    }

    [LibraryImport("kernel32")]
    private static partial nint GetStdHandle(int handle);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetConsoleMode(nint handle, out int mode);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetConsoleMode(nint handle, int mode);
}
