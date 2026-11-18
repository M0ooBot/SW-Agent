using System.Diagnostics;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Core.Tests.Paths;

/// <summary>A share that does not answer must not stall path identity (review finding 1).</summary>
public sealed class TimeBoundedPathSystemTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(200);
    private readonly HangingPathSystem _inner = new();
    private readonly ManualClock _clock = new();

    [Fact]
    public void Stuck_probe_gives_the_lexical_form_within_the_timeout()
    {
        var c = new PathCanonicalizer(new TimeBoundedPathSystem(_inner, Timeout, TimeSpan.FromMinutes(1), _clock));
        var watch = Stopwatch.StartNew();
        Assert.Equal(@"\\dead\share\lib\a.sldprt", c.Canonicalize(@"\\dead\share\lib\.\a.sldprt"));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
        Assert.Equal(1, _inner.Probes); // the shorter prefixes skip the stuck share
    }

    [Fact]
    public void Unresponsive_share_is_skipped_until_its_time_is_up()
    {
        var bounded = new TimeBoundedPathSystem(_inner, Timeout, TimeSpan.FromMinutes(1), _clock);
        Assert.Null(bounded.TryGetFinalPath(@"\\dead\share\a"));
        Assert.Equal(1, _inner.Probes);

        var watch = Stopwatch.StartNew();
        Assert.Null(bounded.TryGetFinalPath(@"\\DEAD\share\b"));
        Assert.True(watch.Elapsed < Timeout, "a remembered share must answer at once");
        Assert.Equal(1, _inner.Probes);

        _clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Null(bounded.TryGetFinalPath(@"\\dead\share\c"));
        Assert.Equal(2, _inner.Probes);
    }

    [Fact]
    public void Other_roots_are_unaffected()
    {
        var bounded = new TimeBoundedPathSystem(_inner, Timeout, TimeSpan.FromMinutes(1), _clock);
        Assert.Null(bounded.TryGetFinalPath(@"\\dead\share\a"));
        Assert.Equal(@"\\?\C:\x", bounded.TryGetFinalPath(@"C:\x"));
        Assert.Equal(@"\\?\UNC\alive\share\x", bounded.TryGetFinalPath(@"\\alive\share\x"));
    }

    [Fact]
    public void Failing_probe_is_not_resolvable()
    {
        var bounded = new TimeBoundedPathSystem(_inner, Timeout, TimeSpan.FromMinutes(1), _clock);
        Assert.Null(bounded.TryGetFinalPath(@"\\broken\share\x"));
    }

    [Fact]
    public void Drive_lookups_pass_through()
    {
        var bounded = new TimeBoundedPathSystem(_inner, Timeout, null, _clock);
        Assert.Equal(@"C:\subst", bounded.GetSubstTarget('S'));
        Assert.Equal(@"\\alive\share", bounded.GetNetworkDriveTarget('Z'));
    }

    public void Dispose() => _inner.Dispose();

    private sealed class HangingPathSystem : IPathSystem, IDisposable
    {
        private readonly ManualResetEventSlim _never = new(false);
        private int _probes;

        public int Probes => Volatile.Read(ref _probes);

        public string? GetSubstTarget(char driveLetter) => driveLetter == 'S' ? @"C:\subst" : null;

        public string? GetNetworkDriveTarget(char driveLetter) => driveLetter == 'Z' ? @"\\alive\share" : null;

        public string? TryGetFinalPath(string windowsPath)
        {
            if (windowsPath.StartsWith(@"\\dead\", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref _probes);
                _never.Wait(TimeSpan.FromSeconds(10)); // an SMB connect that does not answer
                return null;
            }
            if (windowsPath.StartsWith(@"\\broken\", StringComparison.OrdinalIgnoreCase))
                throw new IOException("the network path was not found");
            return windowsPath.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + windowsPath[2..] : @"\\?\" + windowsPath;
        }

        public void Dispose()
        {
            _never.Set();
            _never.Dispose();
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 18, 8, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
