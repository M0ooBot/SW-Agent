using System.Diagnostics;
using Microsoft.Extensions.Time.Testing;

namespace SwAgent.Bridge.Tests.Support;

/// <summary>
/// Lets a fake clock run at the real rate until disposed, so no wait of the bridge can stall on it, and a test can still
/// advance it past a deadline.
/// </summary>
internal sealed class RunningClock : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _running;

    public RunningClock(FakeTimeProvider clock) => _running = Task.Run(async () =>
    {
        var real = Stopwatch.StartNew();
        var advanced = TimeSpan.Zero;
        while (!_stop.IsCancellationRequested)
        {
            await Task.Delay(50);
            var elapsed = real.Elapsed;
            clock.Advance(elapsed - advanced);
            advanced = elapsed;
        }
    });

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _running;
        _stop.Dispose();
    }
}
