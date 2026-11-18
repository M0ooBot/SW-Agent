using Xunit;

namespace SwAgent.Host.Tests;

/// <summary>SwPath: conversions, caller rendering and canonical equality (SPEC/01 §8.1).</summary>
public sealed class SwPathTests
{
    private static readonly CallerContext Ubuntu = CallerContext.Wsl("Ubuntu");

    [Fact]
    public void Wsl_forms_convert_to_windows_paths()
    {
        Assert.Equal(@"C:\Work\a.SLDPRT", SwPath.From("/mnt/c/Work/a.SLDPRT", Ubuntu).WindowsPath);
        Assert.Equal(@"\\wsl.localhost\Ubuntu\home\me\a.sldprt", (string)SwPath.From("/home/me/a.sldprt", Ubuntu));
    }

    [Fact]
    public void Outside_a_job_strings_are_read_as_a_windows_caller()
    {
        SwPath gitBash = "/c/Work/a.SLDPRT";
        Assert.Equal(@"C:\Work\a.SLDPRT", gitBash.ToString());
        Assert.ThrowsAny<ArgumentException>(() => (SwPath)"/home/me/a.sldprt");
        Assert.ThrowsAny<ArgumentException>(() => SwPath.FromString(@"Work\a.sldprt"));
    }

    [Fact]
    public void Null_converts_to_null()
    {
        string? none = null;
        SwPath? path = none;
        string? back = path;
        Assert.Null(path);
        Assert.Null(back);
    }

    [Fact]
    public void Renders_in_the_callers_style()
    {
        var path = SwPath.From(@"C:\Work\a.SLDPRT", CallerContext.Windows);
        Assert.Equal("/mnt/c/Work/a.SLDPRT", path.ToString(Ubuntu));
        Assert.Equal(@"C:\Work\a.SLDPRT", path.ToString(CallerContext.Windows));
        Assert.Equal("a.SLDPRT", path.Name);
        Assert.Equal(".SLDPRT", path.Extension);
    }

    [Fact]
    public void Equality_is_canonical_and_ignores_case()
    {
        var temp = Path.GetTempPath();
        var a = SwPath.From(Path.Combine(temp, "SwAgent-a.sldprt"), CallerContext.Windows);
        var b = SwPath.From(Path.Combine(temp.ToUpperInvariant(), "SWAGENT-A.SLDPRT"), CallerContext.Windows);
        var wsl = SwPath.From(PosixFormOf(Path.Combine(temp, "SwAgent-a.sldprt")), Ubuntu);

        Assert.Equal(a, b);
        Assert.True(a == b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.Equal(a, wsl);
        Assert.NotEqual(a, SwPath.From(Path.Combine(temp, "SwAgent-b.sldprt"), CallerContext.Windows));
        Assert.True(a != null);
    }

    [Fact]
    public void Names_windows_would_change_keep_their_verbatim_form_and_compare_without_throwing()
    {
        var odd = SwPath.From(@"\\?\C:\SwAgent-no-such-folder \a.", CallerContext.Windows);
        var plain = SwPath.From(@"C:\SwAgent-no-such-folder\a", CallerContext.Windows);
        Assert.Equal(@"\\?\C:\SwAgent-no-such-folder \a.", odd.WindowsPath);
        Assert.NotEqual(odd, plain);
        Assert.Equal(odd, SwPath.From(@"\\?\c:\SWAGENT-NO-SUCH-FOLDER \A.", CallerContext.Windows));
        _ = odd.GetHashCode();
    }

    [Fact]
    public void Caller_context_validates_wsl_fields()
    {
        Assert.Throws<ArgumentException>(() => CallerContext.Wsl(""));
        Assert.Throws<ArgumentException>(() => CallerContext.Wsl("Ubuntu", "mnt"));
        Assert.Equal(CallerKind.Wsl, Ubuntu.Kind);
        Assert.Equal("/mnt", Ubuntu.AutomountRoot);
    }

    [Fact]
    public void Kit_read_outside_a_job_fails_clearly()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Kit.Read.OpenDocuments());
        Assert.Contains("only inside a SW-Agent job", ex.Message, StringComparison.Ordinal);
    }

    private static string PosixFormOf(string windowsPath) =>
        "/mnt/" + char.ToLowerInvariant(windowsPath[0]) + windowsPath[2..].Replace('\\', '/');
}
