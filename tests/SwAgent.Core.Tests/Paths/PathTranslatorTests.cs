using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Core.Tests.Paths;

/// <summary>Every DESIGN.md §9 path form, both ways (SPEC/01 §13, §14 item 12).</summary>
public sealed class PathTranslatorTests
{
    private static readonly CallerInfo Ubuntu = CallerInfo.Wsl("Ubuntu");
    private static readonly CallerInfo UbuntuRootMount = CallerInfo.Wsl("Ubuntu", "/");
    private static readonly CallerInfo UbuntuCustomMount = CallerInfo.Wsl("Ubuntu", "/win/");
    private static readonly CallerInfo Windows = CallerInfo.Windows;

    // ---- Inputs: Windows forms are taken as is from any caller ------------------------------

    [Theory]
    [InlineData(@"C:\Work\bracket.SLDPRT", @"C:\Work\bracket.SLDPRT")]
    [InlineData(@"c:\Work\bracket.SLDPRT", @"C:\Work\bracket.SLDPRT")]
    [InlineData(@"C:/Work/bracket.SLDPRT", @"C:\Work\bracket.SLDPRT")]
    [InlineData(@"C:\Work\\sub\.\..\bracket.SLDPRT\", @"C:\Work\bracket.SLDPRT")]
    [InlineData(@"C:\", @"C:\")]
    [InlineData(@"C:\..\..", @"C:\")]
    [InlineData(@"\\server\share\lib\a.sldasm", @"\\server\share\lib\a.sldasm")]
    [InlineData(@"\\server\share", @"\\server\share")]
    [InlineData(@"\\server\share\", @"\\server\share")]
    [InlineData(@"\\server\share\..\x", @"\\server\share\x")]
    [InlineData(@"\\wsl.localhost\Ubuntu\home\me\a.sldprt", @"\\wsl.localhost\Ubuntu\home\me\a.sldprt")]
    [InlineData(@"\\wsl$\Ubuntu\home\me\a.sldprt", @"\\wsl$\Ubuntu\home\me\a.sldprt")]
    [InlineData(@"\\?\C:\Work\a.sldprt", @"C:\Work\a.sldprt")]
    [InlineData(@"\\.\C:\Work\a.sldprt", @"C:\Work\a.sldprt")]
    [InlineData(@"\\?\UNC\server\share\a.sldprt", @"\\server\share\a.sldprt")]
    [InlineData(@"C:\Program Files\SOLIDWORKS Corp\a b.SLDPRT", @"C:\Program Files\SOLIDWORKS Corp\a b.SLDPRT")]
    public void Windows_forms_are_taken_as_is_from_every_caller(string input, string expected)
    {
        Assert.Equal(expected, PathTranslator.ToWindows(input, Windows));
        Assert.Equal(expected, PathTranslator.ToWindows(input, Ubuntu));
    }

    [Fact]
    public void Forward_slash_unc_is_unc_from_windows_but_posix_from_wsl()
    {
        Assert.Equal(@"\\server\share\a.sldprt", PathTranslator.ToWindows("//server/share/a.sldprt", Windows));
        Assert.Equal(@"\\wsl.localhost\Ubuntu\server\share\a.sldprt", PathTranslator.ToWindows("//server/share/a.sldprt", Ubuntu));
    }

    // ---- Inputs: WSL automount paths become drive paths --------------------------------------

    [Theory]
    [InlineData("/mnt/c/Work/bracket.SLDPRT", @"C:\Work\bracket.SLDPRT")]
    [InlineData("/mnt/d/a b/c.sldasm", @"D:\a b\c.sldasm")]
    [InlineData("/mnt/c", @"C:\")]
    [InlineData("/mnt/c/", @"C:\")]
    [InlineData("/mnt/C/Work", @"C:\Work")]
    [InlineData("/mnt//c/./Work/../Lib/x.sldprt", @"C:\Lib\x.sldprt")]
    [InlineData("/mnt/c/../d/x.sldprt", @"D:\x.sldprt")]
    public void Wsl_automount_paths_become_drive_paths(string input, string expected) =>
        Assert.Equal(expected, PathTranslator.ToWindows(input, Ubuntu));

    [Theory]
    [InlineData("/c/Work/x.sldprt", @"C:\Work\x.sldprt")]
    [InlineData("/c", @"C:\")]
    [InlineData("/mnt/c/Work", @"\\wsl.localhost\Ubuntu\mnt\c\Work")]
    public void Wsl_automount_root_slash(string input, string expected) =>
        Assert.Equal(expected, PathTranslator.ToWindows(input, UbuntuRootMount));

    [Theory]
    [InlineData("/win/e/x.sldprt", @"E:\x.sldprt")]
    [InlineData("/mnt/c/x.sldprt", @"\\wsl.localhost\Ubuntu\mnt\c\x.sldprt")]
    public void Wsl_custom_automount_root(string input, string expected) =>
        Assert.Equal(expected, PathTranslator.ToWindows(input, UbuntuCustomMount));

    // ---- Inputs: other WSL POSIX paths become \\wsl.localhost paths --------------------------

    [Theory]
    [InlineData("/home/me/models/a.sldprt", @"\\wsl.localhost\Ubuntu\home\me\models\a.sldprt")]
    [InlineData("/", @"\\wsl.localhost\Ubuntu")]
    [InlineData("/mnt", @"\\wsl.localhost\Ubuntu\mnt")]
    [InlineData("/mnt/wsl/x", @"\\wsl.localhost\Ubuntu\mnt\wsl\x")]
    [InlineData("/mnt/cd/x", @"\\wsl.localhost\Ubuntu\mnt\cd\x")]
    [InlineData("/mnt/c/..", @"\\wsl.localhost\Ubuntu\mnt")]
    [InlineData("/home/me/../../..", @"\\wsl.localhost\Ubuntu")]
    public void Other_wsl_paths_go_through_wsl_localhost(string input, string expected) =>
        Assert.Equal(expected, PathTranslator.ToWindows(input, Ubuntu));

    [Fact]
    public void Wsl_paths_use_the_callers_distro() =>
        Assert.Equal(@"\\wsl.localhost\Debian\srv\a.sldprt", PathTranslator.ToWindows("/srv/a.sldprt", CallerInfo.Wsl("Debian")));

    // ---- Inputs: Git Bash drive paths from Windows -------------------------------------------

    [Theory]
    [InlineData("/c/Users/me/a.sldprt", @"C:\Users\me\a.sldprt")]
    [InlineData("/D/x", @"D:\x")]
    [InlineData("/c", @"C:\")]
    public void Git_bash_drive_paths_from_windows(string input, string expected) =>
        Assert.Equal(expected, PathTranslator.ToWindows(input, Windows));

    // ---- Refused inputs -----------------------------------------------------------------------

    [Theory]
    [InlineData("a.sldprt")]
    [InlineData(@"Work\a.sldprt")]
    [InlineData(@".\a.sldprt")]
    [InlineData(@"..\a.sldprt")]
    [InlineData("C:a.sldprt")]
    [InlineData("C:")]
    [InlineData(@"\Work\a.sldprt")]
    [InlineData("~/a.sldprt")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(@"\\server")]
    [InlineData(@"\\server\")]
    [InlineData(@"\\?\Volume{0b2c3d4e-0000-0000-0000-100000000000}\x")]
    [InlineData(@"\\.\pipe\x")]
    [InlineData(@"C:\a|b.sldprt")]
    [InlineData(@"C:\a.sldprt:stream")]
    [InlineData("C:\\a\x01.sldprt")]
    public void Relative_and_malformed_paths_are_refused(string input)
    {
        Assert.Throws<PathFormatException>(() => PathTranslator.ToWindows(input, Windows));
        Assert.Throws<PathFormatException>(() => PathTranslator.ToWindows(input, Ubuntu));
    }

    [Theory]
    [InlineData("/home/me/a.sldprt")]
    [InlineData("/mnt/c/a.sldprt")]
    [InlineData("/")]
    public void Posix_paths_other_than_git_bash_drives_are_refused_from_windows(string input)
    {
        var ex = Assert.Throws<PathFormatException>(() => PathTranslator.ToWindows(input, Windows));
        Assert.Contains("Git Bash", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/home/me/a:b.sldprt")]
    [InlineData("/home/me/a?.sldprt")]
    [InlineData(@"/home/me\a.sldprt")]
    public void Wsl_names_windows_cannot_hold_are_refused(string input) =>
        Assert.Throws<PathFormatException>(() => PathTranslator.ToWindows(input, Ubuntu));

    [Fact]
    public void Try_form_reports_the_reason()
    {
        Assert.False(PathTranslator.TryToWindows("a.sldprt", Windows, out var path, out var error));
        Assert.Null(path);
        Assert.Contains("relative", error, StringComparison.Ordinal);

        Assert.True(PathTranslator.TryToWindows("/mnt/c/x", Ubuntu, out path, out error));
        Assert.Equal(@"C:\x", path);
        Assert.Null(error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Ub/untu")]
    [InlineData(@"Ub\untu")]
    public void Wsl_caller_needs_a_distro(string? distro)
    {
        var caller = new CallerInfo(CallerPlatform.Wsl, distro);
        Assert.Throws<ArgumentException>(() => PathTranslator.ToWindows("/home", caller));
    }

    [Fact]
    public void Wsl_caller_needs_an_absolute_automount_root()
    {
        Assert.Throws<ArgumentException>(() => CallerInfo.Wsl("Ubuntu", "mnt"));
        Assert.Throws<ArgumentException>(() => PathTranslator.ToWindows("/home", new CallerInfo(CallerPlatform.Wsl, "Ubuntu", "mnt")));
    }

    [Fact]
    public void Wsl_caller_without_automount_uses_mnt() =>
        Assert.Equal(@"C:\x", PathTranslator.ToWindows("/mnt/c/x", new CallerInfo(CallerPlatform.Wsl, "Ubuntu")));

    // ---- Outputs: rendered in the caller's style -----------------------------------------------

    [Theory]
    [InlineData(@"C:\Work\bracket.SLDPRT", "/mnt/c/Work/bracket.SLDPRT")]
    [InlineData(@"c:/Work/bracket.SLDPRT", "/mnt/c/Work/bracket.SLDPRT")]
    [InlineData(@"C:\", "/mnt/c")]
    [InlineData(@"Z:\lib\a.sldprt", "/mnt/z/lib/a.sldprt")]
    [InlineData(@"\\wsl.localhost\Ubuntu\home\me\a.sldprt", "/home/me/a.sldprt")]
    [InlineData(@"\\wsl$\Ubuntu\home\me\a.sldprt", "/home/me/a.sldprt")]
    [InlineData(@"\\WSL.LOCALHOST\ubuntu\home\me", "/home/me")]
    [InlineData(@"\\wsl.localhost\Ubuntu", "/")]
    [InlineData(@"\\wsl.localhost\Debian\home\me", @"\\wsl.localhost\Debian\home\me")]
    [InlineData(@"\\server\share\a.sldprt", @"\\server\share\a.sldprt")]
    public void Wsl_callers_see_posix_paths_where_wsl_reaches_them(string windowsPath, string expected) =>
        Assert.Equal(expected, PathTranslator.ToCaller(windowsPath, Ubuntu));

    [Theory]
    [InlineData(@"C:\Work\x", "/c/Work/x")]
    [InlineData(@"C:\", "/c")]
    public void Wsl_rendering_follows_a_slash_automount_root(string windowsPath, string expected) =>
        Assert.Equal(expected, PathTranslator.ToCaller(windowsPath, UbuntuRootMount));

    [Fact]
    public void Wsl_rendering_follows_a_custom_automount_root() =>
        Assert.Equal("/win/e/x", PathTranslator.ToCaller(@"E:\x", UbuntuCustomMount));

    [Theory]
    [InlineData(@"C:\Work\bracket.SLDPRT", @"C:\Work\bracket.SLDPRT")]
    [InlineData(@"c:/Work/./bracket.SLDPRT", @"C:\Work\bracket.SLDPRT")]
    [InlineData(@"\\wsl.localhost\Ubuntu\home\me", @"\\wsl.localhost\Ubuntu\home\me")]
    [InlineData(@"\\server\share\a", @"\\server\share\a")]
    public void Windows_callers_see_normalised_windows_paths(string windowsPath, string expected) =>
        Assert.Equal(expected, PathTranslator.ToCaller(windowsPath, Windows));

    [Fact]
    public void Rendering_refuses_a_non_windows_path() =>
        Assert.Throws<PathFormatException>(() => PathTranslator.ToCaller("/mnt/c/x", Ubuntu));

    [Fact]
    public void Wsl_callers_see_mapped_network_drives_as_windows_paths()
    {
        var drives = new DriveMap { Network = { ['Z'] = @"\\server\share" } };
        Assert.Equal(@"Z:\lib\a.sldprt", PathTranslator.ToCaller(@"Z:\lib\a.sldprt", Ubuntu, drives));
        Assert.Equal("/mnt/c/lib/a.sldprt", PathTranslator.ToCaller(@"C:\lib\a.sldprt", Ubuntu, drives));
        Assert.Equal(@"Z:\lib\a.sldprt", PathTranslator.ToWindows(PathTranslator.ToCaller(@"Z:\lib\a.sldprt", Ubuntu, drives), Ubuntu));
    }

    // ---- UNC names and trailing dots and spaces ----------------------------------------------

    [Theory]
    [InlineData(@"\\server\sh:are\x")]
    [InlineData(@"\\..\x\y")]
    [InlineData(@"\\.\x\y\z")]
    [InlineData(@"\\server\..\y")]
    [InlineData(@"\\ser|ver\share")]
    [InlineData(@"\\server \share")]
    [InlineData(@"\\server\share.\x")]
    [InlineData(@"\\server\share \x")]
    public void Invalid_unc_server_or_share_names_are_refused(string input) =>
        Assert.Throws<PathFormatException>(() => PathTranslator.ToWindows(input, Windows));

    [Theory]
    [InlineData(@"C:\Work.\a.sldprt.", @"C:\Work\a.sldprt")]
    [InlineData(@"C:\Work \a.sldprt  ", @"C:\Work\a.sldprt")]
    [InlineData(@"C:\Work\a.sldprt. . ", @"C:\Work\a.sldprt")]
    [InlineData(@"\\server\share\dir.\a", @"\\server\share\dir\a")]
    [InlineData("/c/Work./a.sldprt", @"C:\Work\a.sldprt")]
    public void Windows_names_lose_trailing_dots_and_spaces(string input, string expected) =>
        Assert.Equal(expected, PathTranslator.ToWindows(input, Windows));

    [Theory]
    [InlineData(@"C:\Work\...\a")]
    [InlineData(@"C:\Work\ . \a")]
    public void Names_made_only_of_dots_and_spaces_are_refused(string input) =>
        Assert.Throws<PathFormatException>(() => PathTranslator.ToWindows(input, Windows));

    [Theory]
    [InlineData("/home/me/a.sldprt.")]
    [InlineData("/home/me/dir /a")]
    [InlineData("/mnt/c/Work./a.sldprt")]
    [InlineData("/home/.../a")]
    public void Wsl_names_with_trailing_dots_or_spaces_are_refused(string input) =>
        Assert.Throws<PathFormatException>(() => PathTranslator.ToWindows(input, Ubuntu));

    private sealed class DriveMap : IPathSystem
    {
        public Dictionary<char, string> Network { get; } = [];

        public string? GetSubstTarget(char driveLetter) => null;

        public string? GetNetworkDriveTarget(char driveLetter) => Network.GetValueOrDefault(driveLetter);

        public string? TryGetFinalPath(string windowsPath) => null;
    }

    // ---- Round trips (SPEC/01 §14 item 12) ---------------------------------------------------

    public static TheoryData<string, CallerInfo> CallerForms => new()
    {
        // WSL caller, automount /mnt
        { "/mnt/c/Work/bracket.SLDPRT", Ubuntu },
        { "/mnt/d/a b/c.sldasm", Ubuntu },
        { "/mnt/c", Ubuntu },
        { "/home/me/models/a.sldprt", Ubuntu },
        { "/", Ubuntu },
        { "/mnt", Ubuntu },
        { "/mnt/wsl/x", Ubuntu },
        { @"\\server\share\lib\a.sldasm", Ubuntu },
        { @"\\wsl.localhost\Debian\home\me\a.sldprt", Ubuntu },
        // WSL caller, other automount roots
        { "/c/Work/x.sldprt", UbuntuRootMount },
        { "/mnt/c/Work", UbuntuRootMount },
        { "/win/e/x.sldprt", UbuntuCustomMount },
        // Windows caller
        { @"C:\Work\bracket.SLDPRT", Windows },
        { @"C:\", Windows },
        { @"\\server\share\lib\a.sldasm", Windows },
        { @"\\server\share", Windows },
        { @"\\wsl.localhost\Ubuntu\home\me\a.sldprt", Windows },
        { @"\\wsl$\Ubuntu\home\me\a.sldprt", Windows },
    };

    [Theory]
    [MemberData(nameof(CallerForms))]
    public void Caller_form_to_windows_and_back_is_the_identity(string form, CallerInfo caller)
    {
        var windows = PathTranslator.ToWindows(form, caller);
        Assert.Equal(form, PathTranslator.ToCaller(windows, caller));
    }

    public static TheoryData<string> WindowsForms => new()
    {
        @"C:\Work\bracket.SLDPRT",
        @"C:\",
        @"Z:\lib\a.sldprt",
        @"\\server\share\lib\a.sldasm",
        @"\\server\share",
        @"\\wsl.localhost\Ubuntu\home\me\a.sldprt",
        @"\\wsl.localhost\Ubuntu",
        @"\\wsl.localhost\Debian\home\me\a.sldprt",
    };

    [Theory]
    [MemberData(nameof(WindowsForms))]
    public void Windows_path_to_every_caller_and_back_is_the_identity(string windowsPath)
    {
        foreach (var caller in new[] { Windows, Ubuntu, UbuntuRootMount, UbuntuCustomMount, CallerInfo.Wsl("Debian") })
        {
            var rendered = PathTranslator.ToCaller(windowsPath, caller);
            Assert.Equal(windowsPath, PathTranslator.ToWindows(rendered, caller));
        }
    }

    [Fact]
    public void Git_bash_form_round_trips_through_windows_rendering()
    {
        var windows = PathTranslator.ToWindows("/c/Users/me/a.sldprt", Windows);
        Assert.Equal(@"C:\Users\me\a.sldprt", PathTranslator.ToCaller(windows, Windows));
        Assert.Equal(windows, PathTranslator.ToWindows(PathTranslator.ToCaller(windows, Windows), Windows));
    }
}
