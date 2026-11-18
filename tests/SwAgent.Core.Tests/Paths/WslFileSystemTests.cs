using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Core.Tests.Paths;

/// <summary>
/// Whether a path is on the WSL file system (DESIGN.md §9, spike 8): as written, or through what it
/// leads to (a mapped or subst drive, a link); an identity the lookup cannot verify is probed again by
/// the gate's fresh probe, and one that stays unverified is reported so (the caller refuses it).
/// </summary>
public sealed class WslFileSystemTests : IDisposable
{
    private readonly FakeSystem _fs = new();
    private readonly List<TimeBoundedPathSystem> _bounded = [];

    [Theory]
    [InlineData(@"\\wsl.localhost\Ubuntu\home\me\a.sldprt")]
    [InlineData(@"\\wsl$\Ubuntu\home\me\a.sldprt")]
    public void A_path_written_on_the_wsl_host_is_on_it_without_a_probe(string path)
    {
        Assert.Equal(WslCheckOutcome.OnWsl, Check(path).Outcome);
        Assert.Equal(0, _fs.Probes);
    }

    [Theory]
    [InlineData(@"\\wsl.localhost\Ubuntu")]
    [InlineData(@"\\wsl$\Ubuntu")]
    public void A_drive_mapped_to_the_wsl_host_leads_there(string target)
    {
        _fs.Network['Z'] = target;

        var check = Check(@"Z:\home\me\a.sldprt");

        Assert.Equal(WslCheckOutcome.OnWsl, check.Outcome);
        Assert.Equal(@"\\wsl.localhost\Ubuntu\home\me\a.sldprt", check.Location);
    }

    [Fact]
    public void A_subst_drive_onto_the_wsl_host_leads_there()
    {
        _fs.Subst['S'] = @"\\wsl.localhost\Ubuntu\proj";
        Assert.Equal(@"\\wsl.localhost\Ubuntu\proj\a.sldasm", Check(@"S:\a.sldasm").Location);
    }

    [Fact]
    public void A_link_into_the_wsl_file_system_leads_there()
    {
        _fs.Final[@"C:\Link"] = @"\\?\UNC\wsl.localhost\Ubuntu\home";
        _fs.Final[@"C:\"] = @"\\?\C:\";

        var check = Check(@"C:\Link\a.slddrw");

        Assert.Equal(WslCheckOutcome.OnWsl, check.Outcome);
        Assert.Equal(@"\\wsl.localhost\Ubuntu\home\a.slddrw", check.Location);
    }

    [Fact]
    public void A_windows_path_that_resolves_is_not_on_it()
    {
        _fs.Final[@"C:\"] = @"\\?\C:\";
        Assert.Equal(WslCheck.NotOnWsl, Check(@"C:\Work\a.sldprt"));
    }

    [Fact]
    public void A_lookup_that_cannot_verify_is_probed_again_fresh()
    {
        // The lookup meets an error on the way; the gate's fresh probe answers.
        _fs.Final[@"C:\"] = @"\\?\C:\";
        _fs.LookupErrors.Add(@"C:\Flaky");
        _fs.Final[@"C:\Flaky"] = @"\\?\C:\Flaky";

        Assert.Equal(WslCheck.NotOnWsl, Check(@"C:\Flaky\a.sldprt"));
        Assert.True(_fs.FreshProbes > 0);
    }

    [Fact]
    public void A_path_that_is_found_through_a_link_by_the_fresh_probe_only_is_still_seen_on_wsl()
    {
        _fs.LookupErrors.Add(@"C:\Link");
        _fs.Final[@"C:\Link"] = @"\\?\UNC\wsl$\Ubuntu\home";

        var check = Check(@"C:\Link\a.sldprt");

        Assert.Equal(WslCheckOutcome.OnWsl, check.Outcome);
        Assert.Equal(@"\\wsl.localhost\Ubuntu\home\a.sldprt", check.Location);
    }

    [Fact]
    public void A_share_that_never_answers_is_unverified()
    {
        _fs.Network['Z'] = @"\\dead\share";
        _fs.Hung.Add(@"\\dead\share");

        var check = Check(@"Z:\lib\a.sldprt", bounded: true);

        Assert.Equal(WslCheckOutcome.Unverified, check.Outcome);
        Assert.Contains("did not answer", check.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void A_drive_mapped_to_the_wsl_host_is_on_it_even_when_the_share_does_not_answer()
    {
        _fs.Network['Z'] = @"\\wsl.localhost\Ubuntu";
        _fs.Hung.Add(@"\\wsl.localhost\Ubuntu");

        Assert.Equal(WslCheckOutcome.OnWsl, Check(@"Z:\a.sldprt", bounded: true).Outcome);
    }

    [Fact]
    public void A_drive_that_does_not_exist_is_unverified_with_the_reason()
    {
        var check = Check(@"Q:\a.sldprt");
        Assert.Equal(WslCheckOutcome.Unverified, check.Outcome);
        Assert.Contains("does not exist", check.Problem, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        _fs.Dispose();
        foreach (var b in _bounded)
            b.Dispose();
    }

    private WslCheck Check(string path, bool bounded = false)
    {
        IPathSystem system = _fs;
        if (bounded)
        {
            var b = new TimeBoundedPathSystem(_fs, TimeSpan.FromMilliseconds(200));
            _bounded.Add(b);
            system = b;
        }
        return WslFileSystem.Check(path, new PathCanonicalizer(system), TimeSpan.FromMilliseconds(500));
    }

    /// <summary>
    /// A file system the test describes: subst and mapped drives, final paths, lookup-only errors (the
    /// fresh probe answers them), and paths that hang (released when the test ends).
    /// </summary>
    private sealed class FakeSystem : IBoundedPathSystem, IDisposable
    {
        private readonly ManualResetEventSlim _released = new(false);
        private int _probes;
        private int _fresh;

        public Dictionary<char, string> Subst { get; } = [];

        public Dictionary<char, string> Network { get; } = [];

        public Dictionary<string, string> Final { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> LookupErrors { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> Hung { get; } = new(StringComparer.OrdinalIgnoreCase);

        public int Probes => Volatile.Read(ref _probes);

        public int FreshProbes => Volatile.Read(ref _fresh);

        public string? GetSubstTarget(char driveLetter) => Subst.GetValueOrDefault(driveLetter);

        public string? GetNetworkDriveTarget(char driveLetter) => Network.GetValueOrDefault(driveLetter);

        public FinalPathProbe ProbeFinalPath(string windowsPath)
        {
            Interlocked.Increment(ref _probes);
            return LookupErrors.Contains(windowsPath) ? FinalPathProbe.Error(5) : Answer(windowsPath);
        }

        public FinalPathProbe ProbeFresh(string windowsPath, TimeSpan timeout)
        {
            Interlocked.Increment(ref _fresh);
            return Hung.Any(h => windowsPath.StartsWith(h, StringComparison.OrdinalIgnoreCase)) ? FinalPathProbe.Unresponsive : Answer(windowsPath);
        }

        public void Dispose() => _released.Set();

        private FinalPathProbe Answer(string windowsPath)
        {
            if (Hung.Any(h => windowsPath.StartsWith(h, StringComparison.OrdinalIgnoreCase)))
            {
                _released.Wait(TimeSpan.FromSeconds(30));
                return FinalPathProbe.Missing;
            }
            return Final.TryGetValue(windowsPath, out var final) ? FinalPathProbe.Found(final) : FinalPathProbe.Missing;
        }
    }
}
