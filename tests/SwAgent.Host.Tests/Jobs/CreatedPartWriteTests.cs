using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class CreatedPartWriteTests
{
    [Fact]
    public void The_renamed_identity_must_still_be_present_and_unambiguous()
    {
        var original = new UiDocument("", "Part1", Guid.NewGuid());
        var renamed = original with { Title = "Renamed" };
        var bystander = new UiDocument("", "Part2", Guid.NewGuid());
        CreatedPartWrite.ResolveCloseTitle([renamed, bystander], renamed);
        Assert.Throws<IOException>(() => CreatedPartWrite.ResolveCloseTitle([renamed, bystander], original));
        Assert.Throws<IOException>(() => CreatedPartWrite.ResolveCloseTitle([renamed, bystander with { Title = "renamed.SLDPRT" }], renamed));
        Assert.Throws<IOException>(() => CreatedPartWrite.ResolveCloseTitle([renamed with { Identity = Guid.NewGuid() }, bystander], renamed));
    }
}
