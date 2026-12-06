using SwAgent.Win32.Processes;
using Xunit;

namespace SwAgent.Win32.Tests.Processes;

/// <summary>The private study launches only a released SolidWorks 2026 build.</summary>
public sealed class StudyInstallTests
{
    [Theory]
    [InlineData("34.1.1.0011", true)]
    [InlineData("34.0.0.5015", true)]
    [InlineData("34.2", true)]
    [InlineData("34.1.1.0011 Beta 2", false)]
    [InlineData("35.0.0 PR1", false)]
    [InlineData("34..0", false)]
    [InlineData("34", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_a_plain_numeric_product_version_is_a_release(string? productVersion, bool release) =>
        Assert.Equal(release, StudyInstall.IsReleaseVersion(productVersion));

    [Fact]
    public void An_executable_with_another_name_is_refused() =>
        Assert.False(StudyInstall.IsSupportedExecutable(Environment.ProcessPath!));
}
