using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Core.Tests.Ipc;

public sealed class NativePartVersionTests
{
    [Fact]
    public void Uses_the_last_saved_version_and_detects_a_no_op()
    {
        Assert.Equal(new NativePartVersion(14000, 19000), NativePartVersion.Read(["11000[2018/134]", "14000[2021/85]"], 19000));
        Assert.True(NativePartVersion.Read(["19000[2026/0]"], 19000).IsCurrent);
    }

    [Theory]
    [InlineData(19000, "20000[2027/0]")]
    [InlineData(19000, "2026 current")]
    [InlineData(0, "19000[2026/0]")]
    public void Unknown_or_future_versions_are_refused(int latest, string history)
    {
        Assert.Throws<ArgumentException>(() => NativePartVersion.Read([history], latest));
    }
}
