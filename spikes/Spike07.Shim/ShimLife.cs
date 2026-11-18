using System.Diagnostics;

namespace SwAgent.Spikes.Spike07;

/// <summary>
/// The shim's life after the trigger, as DESIGN.md §6.3 has it: it lives until its stdin closes. Every line read is
/// answered on stdout (a relay would write there too, so a dead reader shows as a broken stdout). Logged: stdin's end
/// (EOF or error), stdout breaking, and the parent process exiting (<see cref="ParentWatch"/>), each with the seconds
/// since the shim started, so the WSL-side script can tell which of them, if any, follows a kill on the WSL side and
/// how fast. A lifetime cap keeps an orphaned stand-in from living forever; reaching it is itself a finding.
/// </summary>
internal static class ShimLife
{
    public const int ExitMaxLifetime = 4;

    public static int Run(SpikeLog log, Stopwatch sinceStart, TimeSpan maxLifetime)
    {
        var done = new TaskCompletionSource<(string Reason, int Code)>(TaskCreationOptions.RunContinuationsAsynchronously);
        long bytes = 0, lines = 0;

        var parent = ParentWatch.Open(out string why);
        log.Event("parent.watch", ("parentPid", parent?.Pid), ("image", parent?.Image), ("notWatched", parent is null ? why : null));
        parent?.OnExit(() => log.Event("parent.exited", ("parentPid", parent.Pid), ("aliveSeconds", sinceStart.Elapsed.TotalSeconds)));

        var reader = new Thread(() =>
        {
            using var stdin = Console.OpenStandardInput();
            using var stdout = Console.OpenStandardOutput();
            var buffer = new byte[4096];
            bool stdoutBroken = false;
            try
            {
                while (true)
                {
                    int n = stdin.Read(buffer, 0, buffer.Length);
                    if (n == 0)
                    {
                        done.TrySetResult(("stdin-eof", 0));
                        return;
                    }
                    bytes += n;
                    for (int i = 0; i < n; i++)
                    {
                        if (buffer[i] != (byte)'\n') continue;
                        lines++;
                        if (lines <= 3) log.Event("stdin.line", ("line", lines), ("aliveSeconds", sinceStart.Elapsed.TotalSeconds));
                        if (stdoutBroken) continue;
                        try
                        {
                            stdout.Write(System.Text.Encoding.UTF8.GetBytes($"pong {lines}\n"));
                            stdout.Flush();
                        }
                        catch (IOException ex)
                        {
                            stdoutBroken = true;
                            log.Event("stdout.broken", ("error", ex.Message), ("aliveSeconds", sinceStart.Elapsed.TotalSeconds));
                        }
                    }
                }
            }
            catch (IOException ex)
            {
                done.TrySetResult(($"stdin-error: {ex.Message}", 0));
            }
        })
        {
            IsBackground = true,
            Name = "stdin-relay",
        };
        reader.Start();
        log.Event("shim.waitingOnStdin", ("maxLifetimeMinutes", maxLifetime.TotalMinutes));

        using var cap = new Timer(_ => done.TrySetResult(("max-lifetime", ExitMaxLifetime)), null, maxLifetime, Timeout.InfiniteTimeSpan);
        var (reason, code) = done.Task.GetAwaiter().GetResult();
        log.Event("shim.exit",
            ("reason", reason), ("aliveSeconds", sinceStart.Elapsed.TotalSeconds),
            ("stdinBytes", Interlocked.Read(ref bytes)), ("stdinLines", Interlocked.Read(ref lines)));
        return code;
    }
}
