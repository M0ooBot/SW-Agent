using System.Text.Json;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Core.Tests.Ipc;

public sealed class UpgradeTargetInspectionTests
{
    [Fact]
    public void The_inspection_carries_only_normalized_native_targets()
    {
        using var source = JsonDocument.Parse("""
            {"targets":["C:/workspace/part.SLDPRT","c:/workspace/PART.sldprt","C:/workspace/assy.SLDASM"]}
            """);
        var payload = UpgradeTargetInspection.Bind(source.RootElement, CallerInfo.Windows);
        Assert.Equal("targets", Assert.Single(payload.EnumerateObject()).Name);
        Assert.Equal([@"C:\workspace\part.SLDPRT", @"C:\workspace\assy.SLDASM"], UpgradeTargetInspection.Parse(payload));
    }

    [Theory]
    [InlineData("""{"targets":[]}""")]
    [InlineData("""{"targets":["part.SLDPRT"]}""")]
    [InlineData("""{"targets":["C:/workspace/part.step"]}""")]
    [InlineData("""{"targets":["C:/workspace/part.SLDPRT"],"code":"anything"}""")]
    public void The_worker_rejects_non_native_relative_or_extraneous_scope(string json)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Throws<ArgumentException>(() => UpgradeTargetInspection.Parse(document.RootElement));
    }
}
