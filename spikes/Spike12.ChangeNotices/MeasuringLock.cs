using System.Diagnostics;
using System.Globalization;

namespace SwAgent.Spikes.Spike12;

/// <summary>
/// The lock the benchmark's timed rounds and this spike's runs take turns with (tools/write-speed-bench.py). Created only when
/// absent, holding this process's id and start time; removed only while it still says so. A run longer than
/// <see cref="Longest"/> gives it up between cases and leaves it free for <see cref="Free"/> before asking again.
/// </summary>
internal sealed class MeasuringLock(string path, JsonLog log) : IDisposable
{
    private static readonly TimeSpan Longest = TimeSpan.FromMinutes(22), Free = TimeSpan.FromMinutes(2.5), Poll = TimeSpan.FromSeconds(10);
    private readonly Stopwatch _held = new();
    private string? _mine;

    public async Task Take(CancellationToken cancel)
    {
        var waiting = Stopwatch.StartNew();
        var said = false;
        while (true)
        {
            var mine = string.Create(CultureInfo.InvariantCulture,
                $"spike12 pid {System.Environment.ProcessId} since {DateTimeOffset.Now:yyyy-MM-ddTHH:mm:sszzz}\n");
            try
            {
                using var file = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
                _mine = mine;
                file.Write(mine);
                _held.Restart();
                log.Event("lock.taken", new { path, mine = mine.Trim(), waitedSeconds = Math.Round(waiting.Elapsed.TotalSeconds) });
                return;
            }
            catch (IOException) when (File.Exists(path))
            {
                if (!said)
                    log.Event("lock.waiting", new { path, holder = Read() });
                said = true;
                await Task.Delay(Poll, cancel).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Between cases: hands the lock over when this run has had it long enough.</summary>
    public async Task YieldIfDue(CancellationToken cancel)
    {
        if (_mine is null || _held.Elapsed < Longest)
            return;
        Dispose();
        await Task.Delay(Free, cancel).ConfigureAwait(false);
        await Take(cancel).ConfigureAwait(false);
    }

    private string? Read()
    {
        try { return File.ReadAllText(path).Trim(); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public void Dispose()
    {
        if (_mine is null)
            return;
        if (Read() == _mine.Trim())
        {
            File.Delete(path);
            log.Event("lock.released", new { heldMinutes = Math.Round(_held.Elapsed.TotalMinutes, 1) });
        }
        else
        {
            log.Event("lock.notOurs", new { holder = Read() });
        }
        _mine = null;
    }
}
