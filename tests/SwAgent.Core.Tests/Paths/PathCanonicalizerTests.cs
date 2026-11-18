using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Core.Tests.Paths;

/// <summary>Canonical identity (DESIGN.md §9): case, subst drives, junctions, mapped drives ↔ UNC.</summary>
public sealed class PathCanonicalizerTests
{
    [Fact]
    public void Plain_path_that_does_not_exist_is_its_normalised_form()
    {
        var c = new PathCanonicalizer(new FakePathSystem());
        Assert.Equal(@"C:\Work\a.sldprt", c.Canonicalize(@"c:/Work/./a.sldprt"));
    }

    [Fact]
    public void Identity_ignores_case()
    {
        var c = new PathCanonicalizer(new FakePathSystem());
        Assert.True(c.AreSame(@"C:\Work\Bracket.SLDPRT", @"c:\work\bracket.sldprt"));
        Assert.False(c.AreSame(@"C:\Work\a.sldprt", @"C:\Work\b.sldprt"));
    }

    [Fact]
    public void Subst_drive_resolves_to_its_target()
    {
        var fs = new FakePathSystem();
        fs.Subst['S'] = @"C:\Projects\Lib";
        var c = new PathCanonicalizer(fs);
        Assert.Equal(@"C:\Projects\Lib\a.sldprt", c.Canonicalize(@"S:\a.sldprt"));
        Assert.True(c.AreSame(@"S:\a.sldprt", @"C:\projects\lib\A.SLDPRT"));
    }

    [Fact]
    public void Subst_onto_a_subst_drive_resolves_all_the_way()
    {
        var fs = new FakePathSystem();
        fs.Subst['T'] = @"S:\inner";
        fs.Subst['S'] = @"C:\Projects";
        var c = new PathCanonicalizer(fs);
        Assert.Equal(@"C:\Projects\inner\a.sldprt", c.Canonicalize(@"T:\a.sldprt"));
    }

    [Fact]
    public void Subst_onto_a_unc_path_resolves_to_unc()
    {
        var fs = new FakePathSystem();
        fs.Subst['S'] = @"\\server\share\lib";
        var c = new PathCanonicalizer(fs);
        Assert.Equal(@"\\server\share\lib\a.sldprt", c.Canonicalize(@"S:\a.sldprt"));
    }

    [Fact]
    public void Mapped_drive_resolves_to_unc_both_ways()
    {
        var fs = new FakePathSystem();
        fs.Network['Z'] = @"\\server\share";
        var c = new PathCanonicalizer(fs);
        Assert.Equal(@"\\server\share\lib\a.sldprt", c.Canonicalize(@"Z:\lib\a.sldprt"));
        Assert.True(c.AreSame(@"Z:\lib\a.sldprt", @"\\SERVER\share\lib\a.sldprt"));
    }

    [Fact]
    public void Subst_onto_a_mapped_drive_resolves_to_unc()
    {
        var fs = new FakePathSystem();
        fs.Subst['S'] = @"Z:\lib";
        fs.Network['Z'] = @"\\server\share";
        var c = new PathCanonicalizer(fs);
        Assert.Equal(@"\\server\share\lib\a.sldprt", c.Canonicalize(@"S:\a.sldprt"));
    }

    [Fact]
    public void Junction_in_an_existing_prefix_resolves_and_the_rest_is_kept()
    {
        var fs = new FakePathSystem();
        // C:\Link is a junction to D:\Real; "new.sldprt" does not exist yet.
        fs.Final[@"C:\Link"] = @"\\?\D:\Real";
        fs.Final[@"C:\"] = @"\\?\C:\";
        var c = new PathCanonicalizer(fs);
        Assert.Equal(@"D:\Real\sub\new.sldprt", c.Canonicalize(@"C:\Link\sub\new.sldprt"));
        Assert.True(c.AreSame(@"C:\link\sub\new.sldprt", @"D:\Real\sub\NEW.sldprt"));
    }

    [Fact]
    public void Longest_existing_prefix_wins()
    {
        var fs = new FakePathSystem();
        fs.Final[@"C:\"] = @"\\?\C:\";
        fs.Final[@"C:\A"] = @"\\?\C:\A";
        fs.Final[@"C:\A\B"] = @"\\?\E:\Target";
        var c = new PathCanonicalizer(fs);
        Assert.Equal(@"E:\Target\c.sldprt", c.Canonicalize(@"C:\A\B\c.sldprt"));
    }

    [Fact]
    public void Final_path_supplies_on_disk_case_and_unc_form()
    {
        var fs = new FakePathSystem();
        fs.Final[@"Z:\LIB\A.SLDPRT"] = @"\\?\UNC\server\share\Lib\a.SLDPRT";
        var c = new PathCanonicalizer(fs);
        Assert.Equal(@"\\server\share\Lib\a.SLDPRT", c.Canonicalize(@"z:\LIB\A.SLDPRT"));
    }

    [Fact]
    public void Wsl_dollar_host_becomes_wsl_localhost()
    {
        var c = new PathCanonicalizer(new FakePathSystem());
        Assert.Equal(@"\\wsl.localhost\Ubuntu\home\me\a.sldprt", c.Canonicalize(@"\\wsl$\Ubuntu\home\me\a.sldprt"));
        Assert.True(c.AreSame(@"\\wsl$\Ubuntu\home\me\a.sldprt", @"\\wsl.localhost\Ubuntu\home\me\a.sldprt"));
    }

    [Fact]
    public void Subst_chain_that_loops_stops()
    {
        var fs = new FakePathSystem();
        fs.Subst['S'] = @"T:\x";
        fs.Subst['T'] = @"S:\y";
        var c = new PathCanonicalizer(fs);
        // Windows cannot create such a loop; the canonicalizer must still terminate.
        Assert.StartsWith(@"S:\", c.Canonicalize(@"S:\a"), StringComparison.Ordinal);
    }

    [Fact]
    public void Refuses_a_relative_path() =>
        Assert.Throws<PathFormatException>(() => new PathCanonicalizer(new FakePathSystem()).Canonicalize(@"Work\a.sldprt"));

    private sealed class FakePathSystem : IPathSystem
    {
        public Dictionary<char, string> Subst { get; } = [];

        public Dictionary<char, string> Network { get; } = [];

        public Dictionary<string, string> Final { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string? GetSubstTarget(char driveLetter) => Subst.GetValueOrDefault(driveLetter);

        public string? GetNetworkDriveTarget(char driveLetter) => Network.GetValueOrDefault(driveLetter);

        public string? TryGetFinalPath(string windowsPath) => Final.GetValueOrDefault(windowsPath);
    }
}
