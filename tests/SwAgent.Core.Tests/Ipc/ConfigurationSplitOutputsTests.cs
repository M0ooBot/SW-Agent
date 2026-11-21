using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Core.Tests.Ipc;

public sealed class ConfigurationSplitOutputsTests
{
    [Fact]
    public void Formats_each_independent_configuration_once()
    {
        var rows = ConfigurationSplitOutputs.Plan("beam", "{name}-{config}", ["Wide", "Default"]);
        Assert.Equal(new ConfigurationSplitOutputs.Row("Default", "beam-Default.SLDPRT"), rows[0]);
        Assert.Equal(new ConfigurationSplitOutputs.Row("Wide", "beam-Wide.SLDPRT"), rows[1]);
    }

    [Theory]
    [InlineData("{config}", "A/B", "A\\B")]
    [InlineData("{config}", "Small", "small")]
    [InlineData("{name}", "Small", "Wide")]
    [InlineData("{unknown}", "Small", "Wide")]
    public void Unsafe_or_ambiguous_destinations_fail_before_writing(string format, string first, string second)
    {
        Assert.Throws<ArgumentException>(() => ConfigurationSplitOutputs.Plan("beam", format, [first, second]));
    }
}
