using System.Diagnostics;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Core.Tests.Paths;

/// <summary>
/// A file system that does not answer must not stall path identity. The fake blocks on a gate the
/// test controls, so nothing depends on timing: paths meant to answer get a generous timeout, and
/// paths meant to hang never answer until the test ends.
/// </summary>
public sealed class TimeBoundedPathSystemTests : IDisposable
{
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);
    private readonly GatedPathSystem _inner = new();
    private readonly ManualClock _clock = new();
    private readonly List<TimeBoundedPathSystem> _systems = [];

    [Fact]
    public void Stuck_share_gives_an_incomplete_identity_without_further_probes()
    {
        var c = new PathCanonicalizer(Bounded(Short));
        var watch = Stopwatch.StartNew();
        Assert.Equal(new CanonicalPath(@"\\dead\share\lib\a.sldprt", false), c.Resolve(@"\\dead\share\lib\.\a.sldprt"));
        Assert.True(watch.Elapsed < Long, $"took {watch.Elapsed}");
        Assert.Equal(1, _inner.ProbesOf(@"\\dead\"));
    }

    [Fact]
    public void Stuck_share_is_skipped_until_its_time_is_up()
    {
        var bounded = Bounded(Short);
        Assert.Equal(FinalPathProbe.Unresponsive, bounded.ProbeFinalPath(@"\\dead\share\a"));
        Assert.Equal(FinalPathProbe.Unresponsive, bounded.ProbeFinalPath(@"\\DEAD\share\b"));
        Assert.Equal(1, _inner.ProbesOf(@"\\dead\")); // the second answer came from the skip list

        _clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(FinalPathProbe.Unresponsive, bounded.ProbeFinalPath(@"\\dead\share\c"));
        Assert.Equal(2, _inner.ProbesOf(@"\\dead\"));
    }

    [Fact]
    public void Other_shares_and_drives_are_unaffected_by_a_stuck_share()
    {
        var bounded = Bounded(Short);
        Assert.Equal(FinalPathProbe.Unresponsive, bounded.ProbeFinalPath(@"\\dead\share\a"));
        Assert.Equal(FinalPathProbe.Found(@"\\?\C:\x"), bounded.ProbeFinalPath(@"C:\x"));
        Assert.Equal(FinalPathProbe.Found(@"\\?\UNC\alive\share\x"), bounded.ProbeFinalPath(@"\\alive\share\x"));
        Assert.Equal(FinalPathProbe.Found(@"\\?\UNC\dead\other\x"), bounded.ProbeFinalPath(@"\\dead\other\x"));
    }

    [Fact]
    public void Stuck_junction_on_a_drive_skips_only_that_folder()
    {
        // C:\Vault is a junction to a share that does not answer.
        var bounded = Bounded(Short);
        Assert.Equal(FinalPathProbe.Unresponsive, bounded.ProbeFinalPath(@"C:\Vault"));
        Assert.Equal(FinalPathProbe.Unresponsive, bounded.ProbeFinalPath(@"C:\vault\lib\a.sldprt"));
        Assert.Equal(1, _inner.ProbesOf(@"C:\Vault"));

        Assert.Equal(FinalPathProbe.Found(@"\\?\C:\Vaults"), bounded.ProbeFinalPath(@"C:\Vaults"));
        Assert.Equal(FinalPathProbe.Found(@"\\?\C:\Work\a.sldprt"), bounded.ProbeFinalPath(@"C:\Work\a.sldprt"));
        Assert.Equal(FinalPathProbe.Found(@"\\?\C:\"), bounded.ProbeFinalPath(@"C:\"));
    }

    [Fact]
    public void Probe_thread_is_replaced_after_a_hang_and_keeps_answering()
    {
        var bounded = Bounded(Short);
        Assert.Equal(FinalPathProbe.Unresponsive, bounded.ProbeFinalPath(@"\\dead\share\a"));
        for (var i = 0; i < 100; i++)
            Assert.Equal(FinalPathProbe.Found($@"\\?\C:\x{i}"), bounded.ProbeFinalPath($@"C:\x{i}"));
    }

    [Fact]
    public void Failing_probe_is_missing()
    {
        var bounded = Bounded(Long);
        Assert.Equal(FinalPathProbe.Missing, bounded.ProbeFinalPath(@"\\broken\share\x"));
        Assert.Equal(FinalPathProbe.Found(@"\\?\C:\after"), bounded.ProbeFinalPath(@"C:\after"));
    }

    [Fact]
    public void Drive_lookups_pass_through()
    {
        var bounded = Bounded(Long);
        Assert.Equal(@"C:\subst", bounded.GetSubstTarget('S'));
        Assert.Equal(@"\\alive\share", bounded.GetNetworkDriveTarget('Z'));
    }

    [Fact]
    public void Disposed_system_refuses_probes()
    {
        var bounded = Bounded(Long);
        bounded.Dispose();
        Assert.Throws<ObjectDisposedException>(() => bounded.ProbeFinalPath(@"C:\x"));
    }

    public void Dispose()
    {
        _inner.Dispose();
        foreach (var s in _systems)
            s.Dispose();
    }

    private TimeBoundedPathSystem Bounded(TimeSpan timeout)
    {
        var system = new TimeBoundedPathSystem(_inner, timeout, TimeSpan.FromMinutes(1), _clock);
        _systems.Add(system);
        return system;
    }

    /// <summary>"\\dead\share\…" and "C:\Vault…" (not "C:\Vaults") hang until the test ends; "\\broken\…" throws; the rest answer at once.</summary>
    private sealed class GatedPathSystem : IPathSystem, IDisposable
    {
        private readonly ManualResetEventSlim _released = new(false);
        private readonly Dictionary<string, int> _probes = new(StringComparer.OrdinalIgnoreCase);

        public int ProbesOf(string prefix)
        {
            lock (_probes)
                return _probes.Where(p => p.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).Sum(p => p.Value);
        }

        public string? GetSubstTarget(char driveLetter) => driveLetter == 'S' ? @"C:\subst" : null;

        public string? GetNetworkDriveTarget(char driveLetter) => driveLetter == 'Z' ? @"\\alive\share" : null;

        public FinalPathProbe ProbeFinalPath(string windowsPath)
        {
            lock (_probes)
                _probes[windowsPath] = _probes.GetValueOrDefault(windowsPath) + 1;
            var hangs = windowsPath.StartsWith(@"\\dead\share\", StringComparison.OrdinalIgnoreCase)
                || windowsPath.Equals(@"C:\Vault", StringComparison.OrdinalIgnoreCase)
                || windowsPath.StartsWith(@"C:\Vault\", StringComparison.OrdinalIgnoreCase);
            if (hangs)
            {
                _released.Wait();
                return FinalPathProbe.Missing;
            }
            if (windowsPath.StartsWith(@"\\broken\", StringComparison.OrdinalIgnoreCase))
                throw new IOException("the network path was not found");
            return FinalPathProbe.Found(windowsPath.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + windowsPath[2..] : @"\\?\" + windowsPath);
        }

        public void Dispose() => _released.Set();
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 18, 8, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
