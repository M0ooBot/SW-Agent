using Xunit;
using SwAgent.Extensions.Packaging;

namespace SwAgent.Bridge.Tests.Knowledge;

/// <summary>SemVer 2.0 versions and their precedence (SPEC/03 §8.2, §13.2).</summary>
public sealed class SemanticVersionTests
{
    [Theory]
    [InlineData("1.0.0-alpha", "1.0.0-alpha.1")]
    [InlineData("1.0.0-alpha.1", "1.0.0-alpha.beta")]
    [InlineData("1.0.0-alpha.beta", "1.0.0-beta")]
    [InlineData("1.0.0-beta", "1.0.0-beta.2")]
    [InlineData("1.0.0-beta.2", "1.0.0-beta.11")]
    [InlineData("1.0.0-beta.11", "1.0.0-rc.1")]
    [InlineData("1.0.0-rc.1", "1.0.0")]
    [InlineData("1.0.0", "2.0.0")]
    [InlineData("2.0.0", "2.1.0")]
    [InlineData("2.1.0", "2.1.1")]
    [InlineData("2.9.0", "2.10.0")]
    [InlineData("0.0.0+fixture", "2.0.0")]
    [InlineData("9.0.0", "10.0.0")]
    public void Precedence_is_semvers(string older, string newer)
    {
        Assert.True(SemanticVersion.Parse(newer).IsNewerThan(SemanticVersion.Parse(older)));
        Assert.False(SemanticVersion.Parse(older).IsNewerThan(SemanticVersion.Parse(newer)));
    }

    [Fact]
    public void Build_metadata_does_not_order()
    {
        Assert.Equal(0, SemanticVersion.Parse("2.0.0+a").ComparePrecedence(SemanticVersion.Parse("2.0.0+b")));
        Assert.Equal("2.0.0+a", SemanticVersion.Parse("2.0.0+a").Text);
    }

    [Theory]
    [InlineData("")]
    [InlineData("2")]
    [InlineData("2.0")]
    [InlineData("v2.0.0")]
    [InlineData("02.0.0")]
    [InlineData("2.0.0-")]
    [InlineData("2.0.0-01")]
    [InlineData("2.0.0+")]
    [InlineData("2.0.0 ")]
    [InlineData("2.0.0/x")]
    public void Not_semver_is_refused(string text) => Assert.False(SemanticVersion.TryParse(text, out _));
}
