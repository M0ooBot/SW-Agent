using System.ComponentModel;
using System.Diagnostics;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Core.Tests.Paths;

/// <summary>
/// A file system that does not answer must not stall path identity. The fake blocks paths meant
/// to hang on a gate that opens only when the test ends, so a hang is certain; paths meant to answer
/// return at once. The only timing assumption is that a thread hand-off takes far less than the
/// 2 s limit; checks that only need an answer use the gate's fresh probe with a 30 s limit instead.
/// </summary>
public sealed class TimeBoundedPathSystemTests : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);
    private static readonly string[] HangingPaths = [@"\\dead\share\one", @"C:\Vault\two"];
    private readonly GatedPathSystem _inner = new();
    private readonly ManualClock _clock = new();
    private readonly List<TimeBoundedPathSystem> _systems = [];

    [Fact]
    public void Stuck_share_gives_an_incomplete_identity_without_further_probes()
    {
        var c = new PathCanonicalizer(Bounded());
        Assert.Equal(new CanonicalPath(@"\\dead\share\lib\a.sldprt", false), c.Resolve(@"\\dead\share\lib\.\a.sldprt"));
        Assert.Equal(1, _inner.ProbesOf(@"\\dead\"));
    }

    [Fact]
    public void Stuck_share_is_skipped_until_its_time_is_up()
    {
        var bounded = Bounded();
        Assert.Equal(FinalPathProbe.Unresponsive, bounded.ProbeFinalPath(@"\\dead\share\a"));
        Assert.Equal(FinalPathProbe.Unresponsive, bounded.ProbeFinalPath(@"\\DEAD\share\b"));
        Assert.Equal(1, _inner.ProbesOf(@"\\dead\")); // the second answer came from the skip list

        _clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(FinalPathProbe.Unresponsive, bounded.ProbeFinalPath(@"\\dead\share\c"));
        Assert.Equal(2, _inner.ProbesOf(@"\\dead\"));
    }

    [Fact]
    public void Other_shares_and_drives_are_not_skipped_after_a_stuck_share()
    {
        var bounded = Bounded();
        Assert.Equal(FinalPathProbe.Unresponsive, bounded.ProbeFinalPath(@"\\dead\share\a"));
        Assert.Equal(FinalPathProbe.Found(@"\\?\C:\x"), bounded.ProbeFinalPath(@"C:\x"));
        Assert.Equal(FinalPathProbe.Found(@"\\?\UNC\alive\share\x"), bounded.ProbeFinalPath(@"\\alive\share\x"));
        Assert.Equal(FinalPathProbe.Found(@"\\?\UNC\dead\other\x"), bounded.ProbeFinalPath(@"\\dead\other\x"));
    }

    [Fact]
    public void Files_under_a_stuck_junction_cost_one_timeout_per_folder()
    {
        // C:\Vault is a junction to a share that does not answer; lookups go through the canonicalizer.
        var c = new PathCanonicalizer(Bounded());
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 20; i++)
            Assert.False(c.Resolve($@"C:\Vault\lib\part{i}.sldprt").Complete);
        Assert.Equal(1, _inner.ProbesOf(@"C:\Vault")); // the folder C:\Vault\lib was skipped after the first
        Assert.True(watch.Elapsed < Limit * 10, $"took {watch.Elapsed}");

        Assert.True(c.Resolve(@"C:\Work\a.sldprt").Complete); // the rest of C: is unaffected
        Assert.True(c.Resolve(@"C:\Vaults\a.sldprt").Complete);
    }

    [Fact]
    public async Task Two_concurrent_hangs_leave_a_working_probe_thread()
    {
        var bounded = Bounded();
        var callers = HangingPaths
            .Select(p => Task.Factory.StartNew(() => bounded.ProbeFinalPath(p), TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default))
            .ToArray();
        Assert.All(await Task.WhenAll(callers), r => Assert.Equal(FinalPathProbe.Unresponsive, r));

        for (var i = 0; i < 50; i++)
            Assert.Equal(FinalPathProbe.Found($@"\\?\C:\x{i}"), bounded.ProbeFinalPath($@"C:\x{i}"));
    }

    [Fact]
    public void Probe_thread_is_replaced_after_a_hang_and_keeps_answering()
    {
        var bounded = Bounded();
        Assert.Equal(FinalPathProbe.Unresponsive, bounded.ProbeFinalPath(@"\\dead\share\a"));
        for (var i = 0; i < 100; i++)
            Assert.Equal(FinalPathProbe.Found($@"\\?\C:\x{i}"), bounded.ProbeFresh($@"C:\x{i}", Generous));
    }

    [Fact]
    public void Fresh_probe_neither_reads_nor_feeds_the_skip_list()
    {
        var bounded = Bounded();
        Assert.Equal(FinalPathProbe.Unresponsive, bounded.ProbeFinalPath(@"\\dead\share\a"));
        Assert.Equal(FinalPathProbe.Unresponsive, bounded.ProbeFresh(@"\\dead\share\a", Limit));
        Assert.Equal(2, _inner.ProbesOf(@"\\dead\")); // the fresh probe really asked

        Assert.Equal(FinalPathProbe.Unresponsive, bounded.ProbeFresh(@"C:\Vault\x", Limit));
        Assert.Equal(FinalPathProbe.Found(@"\\?\C:\other"), bounded.ProbeFinalPath(@"C:\other"));
        Assert.Equal(FinalPathProbe.Unresponsive, bounded.ProbeFinalPath(@"C:\Vault\y"));
        Assert.Equal(2, _inner.ProbesOf(@"C:\Vault")); // not skipped: the fresh probe recorded nothing
    }

    [Fact]
    public void Gate_resolves_through_a_bounded_system()
    {
        var c = new PathCanonicalizer(Bounded());
        Assert.Equal(new CanonicalPath(@"C:\Work\a.sldprt", true), c.ResolveForGate(@"C:\Work\a.sldprt"));
        Assert.Equal(new CanonicalPath(@"\\alive\share\lib\a.sldprt", true), c.ResolveForGate(@"Z:\lib\a.sldprt"));
    }

    [Fact]
    public void Gate_names_the_prefix_that_did_not_answer_even_when_lookups_skip_it()
    {
        var bounded = Bounded();
        var c = new PathCanonicalizer(bounded);
        Assert.False(c.Resolve(@"\\dead\share\lib\a.sldprt").Complete); // the lookup put the share on the skip list

        var gate = c.ResolveForGate(@"\\dead\share\lib\a.sldprt", TimeSpan.FromSeconds(1));
        Assert.False(gate.Complete);
        Assert.Equal(@"\\dead\share\lib\a.sldprt", gate.Unreachable);
        Assert.Equal(2, _inner.ProbesOf(@"\\dead\")); // the gate probed afresh
    }

    [Fact]
    public void Gate_refuses_a_share_that_fails_fast()
    {
        // A share that refuses at once (ERROR_BAD_NETPATH) must not walk down to its root and
        // come back as the input text, verified.
        var c = new PathCanonicalizer(Bounded());
        var gate = c.ResolveForGate(@"\\refused\share\lib\a.sldprt");
        Assert.False(gate.Complete);
        Assert.Equal(@"\\refused\share\lib\a.sldprt", gate.Unreachable);
        Assert.Contains("Win32 error 53", gate.Problem, StringComparison.Ordinal);

        var lookup = c.Resolve(@"\\refused\share\lib\a.sldprt");
        Assert.Equal(@"\\refused\share\lib\a.sldprt", lookup.Path);
        Assert.False(lookup.Complete);
    }

    [Fact]
    public void Access_denied_part_way_down_is_never_verified()
    {
        // C:\Locked exists; what is below it cannot be opened (ERROR_ACCESS_DENIED).
        var c = new PathCanonicalizer(Bounded());
        var gate = c.ResolveForGate(@"C:\Locked\sub\a.sldprt");
        Assert.False(gate.Complete);
        Assert.Equal(@"C:\Locked\sub\a.sldprt", gate.Unreachable);
        Assert.Contains("Win32 error 5", gate.Problem, StringComparison.Ordinal);

        var lookup = c.Resolve(@"C:\Locked\sub\a.sldprt");
        Assert.Equal(@"C:\Locked\sub\a.sldprt", lookup.Path); // the lexical tail on the found prefix
        Assert.False(lookup.Complete);
    }

    [Fact]
    public void Missing_names_under_a_found_folder_are_verified()
    {
        var c = new PathCanonicalizer(Bounded());
        Assert.Equal(new CanonicalPath(@"C:\Work\new\a.sldprt", true), c.ResolveForGate(@"C:\Work\new\a.sldprt"));
        Assert.True(c.Resolve(@"C:\Work\new\a.sldprt").Complete);
    }

    [Fact]
    public void Root_that_cannot_be_opened_is_never_a_verified_identity()
    {
        var c = new PathCanonicalizer(Bounded());
        var gate = c.ResolveForGate(@"Q:\lib\a.sldprt");
        Assert.False(gate.Complete);
        Assert.Equal(@"Q:\", gate.Unreachable);
        Assert.Contains("does not exist", gate.Problem, StringComparison.Ordinal);
        Assert.False(c.Resolve(@"Q:\lib\a.sldprt").Complete);
    }

    [Fact]
    public void Gate_budget_covers_the_whole_walk()
    {
        var c = new PathCanonicalizer(Bounded());
        var watch = Stopwatch.StartNew();
        var gate = c.ResolveForGate(@"C:\Vault\a\b\c\d.sldprt", TimeSpan.FromSeconds(1));
        Assert.False(gate.Complete);
        Assert.Equal(@"C:\Vault\a\b\c\d.sldprt", gate.Unreachable);
        Assert.True(watch.Elapsed < Generous, $"took {watch.Elapsed}");
    }

    [Fact]
    public void Throwing_probe_is_an_error_not_missing()
    {
        var bounded = Bounded();
        Assert.Equal(FinalPathOutcome.Error, bounded.ProbeFresh(@"\\broken\share\x", Generous).Outcome);
        Assert.Equal(FinalPathProbe.Found(@"\\?\C:\after"), bounded.ProbeFresh(@"C:\after", Generous));
    }

    [Fact]
    public void Throwing_probe_keeps_the_win32_code_it_carries()
    {
        var bounded = Bounded();
        Assert.Equal(FinalPathProbe.Error(1231), bounded.ProbeFresh(@"\\win32\share\x", Generous));
        Assert.Equal(FinalPathProbe.Error(67), bounded.ProbeFresh(@"\\hresult\share\x", Generous));

        var gate = new PathCanonicalizer(Bounded()).ResolveForGate(@"\\hresult\share\a.sldprt");
        Assert.False(gate.Complete);
        Assert.Contains("Win32 error 67", gate.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void Throwing_probe_without_a_win32_code_reports_the_exception_not_a_code()
    {
        var probe = Bounded().ProbeFresh(@"\\broken\share\x", Generous);
        Assert.Equal(0, probe.ErrorCode);
        Assert.Equal("IOException: the network path was not found", probe.ErrorMessage);

        var gate = new PathCanonicalizer(Bounded()).ResolveForGate(@"\\broken\share\a.sldprt");
        Assert.False(gate.Complete);
        Assert.Contains("could not be opened: IOException: the network path was not found", gate.Problem, StringComparison.Ordinal);
        Assert.DoesNotContain("Win32", gate.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void Drive_lookups_pass_through()
    {
        var bounded = Bounded();
        Assert.Equal(@"C:\subst", bounded.GetSubstTarget('S'));
        Assert.Equal(@"\\alive\share", bounded.GetNetworkDriveTarget('Z'));
    }

    [Fact]
    public void Disposed_system_refuses_probes()
    {
        var bounded = Bounded();
        bounded.Dispose();
        Assert.Throws<ObjectDisposedException>(() => bounded.ProbeFinalPath(@"C:\x"));
        Assert.Throws<ObjectDisposedException>(() => bounded.ProbeFresh(@"C:\x", Generous));
    }

    public void Dispose()
    {
        _inner.Dispose();
        foreach (var s in _systems)
            s.Dispose();
    }

    private TimeBoundedPathSystem Bounded()
    {
        var system = new TimeBoundedPathSystem(_inner, Limit, TimeSpan.FromMinutes(1), _clock);
        _systems.Add(system);
        return system;
    }

    /// <summary>
    /// "\\dead\share\…" and "C:\Vault…" (not "C:\Vaults") hang until the test ends; "\\broken\…" throws an
    /// exception with no Win32 code, "\\win32\…" a Win32Exception and "\\hresult\…" one with an HRESULT_FROM_WIN32;
    /// "\\refused\…" fails with ERROR_BAD_NETPATH and anything below "C:\Locked" with ERROR_ACCESS_DENIED;
    /// "C:\Work\new…" and drive Q: are missing; everything else is found at once.
    /// </summary>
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
            if (windowsPath.StartsWith(@"\\win32\", StringComparison.OrdinalIgnoreCase))
                throw new Win32Exception(1231); // ERROR_NETWORK_UNREACHABLE
            if (windowsPath.StartsWith(@"\\hresult\", StringComparison.OrdinalIgnoreCase))
                throw new IOException("the network name cannot be found", unchecked((int)0x80070043)); // HRESULT_FROM_WIN32(ERROR_BAD_NET_NAME)
            if (windowsPath.StartsWith(@"\\refused\", StringComparison.OrdinalIgnoreCase))
                return FinalPathProbe.Error(53); // ERROR_BAD_NETPATH, at once
            if (windowsPath.StartsWith(@"C:\Locked\", StringComparison.OrdinalIgnoreCase))
                return FinalPathProbe.Error(5); // ERROR_ACCESS_DENIED
            if (windowsPath.StartsWith(@"C:\Work\new", StringComparison.OrdinalIgnoreCase)
                || windowsPath.StartsWith("Q:", StringComparison.OrdinalIgnoreCase))
                return FinalPathProbe.Missing;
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
