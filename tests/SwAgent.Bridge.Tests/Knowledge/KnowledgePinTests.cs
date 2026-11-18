using SwAgent.Bridge.Knowledge;
using Xunit;

namespace SwAgent.Bridge.Tests.Knowledge;

public sealed class KnowledgePinTests
{
    [Fact]
    public void The_pin_file_is_one_line_with_a_full_commit_id()
    {
        var text = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "knowledge.pin"));
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(lines);
        Assert.True(KnowledgePin.IsCommitId(lines[0].TrimEnd('\r')), $"knowledge.pin holds '{text}'.");
    }

    [Fact]
    public void The_bridge_carries_the_pin_and_names_its_package_after_it()
    {
        var pin = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "knowledge.pin")).Trim();
        Assert.Equal(pin, KnowledgePin.Commit);
        Assert.Equal("0.0.0+" + pin[..7], KnowledgePin.PackageVersion);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ddb14e8")]
    [InlineData("DDB14E8AA98490C167A3261983FE476E36CB2F04")]
    [InlineData("ddb14e8aa98490c167a3261983fe476e36cb2f04\n")]
    public void Only_a_full_lower_case_commit_id_names_a_version(string commit) =>
        Assert.Throws<ArgumentException>(() => KnowledgePin.VersionFor(commit));

    [Fact]
    public void The_version_is_the_short_sha_after_0_0_0() =>
        Assert.Equal("0.0.0+ddb14e8", KnowledgePin.VersionFor("ddb14e8aa98490c167a3261983fe476e36cb2f04"));
}
