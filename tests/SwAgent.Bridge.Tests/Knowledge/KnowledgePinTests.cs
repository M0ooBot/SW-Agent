using SwAgent.Bridge.Knowledge;
using Xunit;

namespace SwAgent.Bridge.Tests.Knowledge;

/// <summary>knowledge.pin (SPEC/03 §13.5): "&lt;tag&gt; &lt;digest&gt;", compiled into the bridge.</summary>
public sealed class KnowledgePinTests
{
    private const string Hex = "83ef6f9de027bc1d5267168de907190a2d72c50995d85734bddf18c26b7aa456";

    [Fact]
    public void The_pin_file_is_one_line_the_bridge_carries()
    {
        var text = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "knowledge.pin"));
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(lines);
        var pin = KnowledgePin.Parse(lines[0].TrimEnd('\r'));
        Assert.Equal(pin.ToString(), KnowledgePin.Compiled.ToString());
        Assert.Equal("v" + pin.Version.Text, pin.Tag);
    }

    [Fact]
    public void A_pin_names_its_tag_version_digest_and_asset()
    {
        var pin = KnowledgePin.Parse("v2.0.0 sha256:" + Hex);

        Assert.Equal(("v2.0.0", "2.0.0", Hex), (pin.Tag, pin.Version.Text, pin.Sha256));
        Assert.Equal("sha256:" + Hex, pin.Digest);
        Assert.Equal("sw-macro-database-2.0.0.zip", pin.AssetName);
        Assert.Equal("https://github.com/MoZ200701/SW-Macro-Database/releases/download/v2.0.0/sw-macro-database-2.0.0.zip", KnowledgeSource.GitHub(pin).PinnedUrl.ToString());
        Assert.Equal("http://localhost:4242/releases/download/v2.0.0/sw-macro-database-2.0.0.zip", KnowledgeSource.Feed(new Uri("http://localhost:4242"), pin).PinnedUrl.ToString());
        Assert.Equal("https://api.github.com/repos/MoZ200701/SW-Macro-Database/releases/latest", KnowledgeSource.GitHub(pin).LatestUrl.ToString());
        Assert.Equal("http://localhost:4242/releases/latest", KnowledgeSource.Feed(new Uri("http://localhost:4242/"), pin).LatestUrl.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("v2.0.0")]
    [InlineData("2.0.0 sha256:" + Hex)]
    [InlineData("v2.0 sha256:" + Hex)]
    [InlineData("v2.0.0  sha256:" + Hex)]
    [InlineData("v2.0.0 sha256:" + Hex + " ")]
    [InlineData("v2.0.0 sha1:" + Hex)]
    [InlineData("v2.0.0 sha256:83EF6F9DE027BC1D5267168DE907190A2D72C50995D85734BDDF18C26B7AA456")]
    [InlineData("v2.0.0 sha256:83ef6f9d")]
    [InlineData("ddb14e8aa98490c167a3261983fe476e36cb2f04")]
    public void Anything_else_is_not_a_pin(string text) =>
        Assert.Throws<FormatException>(() => KnowledgePin.Parse(text));

    [Theory]
    [InlineData("http://localhost:4242", true)]
    [InlineData("http://localhost:4242/", true)]
    [InlineData("http://localhost/", false)]
    [InlineData("https://localhost:4242/", false)]
    [InlineData("http://127.0.0.1:4242/", false)]
    [InlineData("http://localhost:4242/feed", false)]
    [InlineData("http://example.com:4242/", false)]
    public void Only_http_localhost_with_a_port_is_a_feed(string url, bool feed) =>
        Assert.Equal(feed, KnowledgeSource.IsFeedUrl(new Uri(url)));

    [Fact]
    public void Github_takes_https_only_and_the_feed_also_its_own_origin()
    {
        var pin = KnowledgePin.Parse("v2.0.0 sha256:" + Hex);
        var github = KnowledgeSource.GitHub(pin);
        var feed = KnowledgeSource.Feed(new Uri("http://localhost:4242"), pin);

        Assert.True(github.Allows(new Uri("https://objects.githubusercontent.com/a.zip")));
        Assert.False(github.Allows(new Uri("http://github.com/a.zip")));
        Assert.False(github.Allows(new Uri("http://localhost:4242/a.zip")));
        Assert.True(feed.Allows(new Uri("http://localhost:4242/releases/download/v2.0.0/a.zip")));
        Assert.False(feed.Allows(new Uri("http://localhost:4243/a.zip")));
        Assert.True(feed.Allows(new Uri("https://example.com/a.zip")));
    }

    [Fact]
    public void A_test_instance_without_a_feed_has_no_source()
    {
        Assert.Null(KnowledgeSource.For("e2e", null, null));
        Assert.Equal(KnowledgeSource.GitHubApi, KnowledgeSource.For(null, null, null)!.ApiBase);
        Assert.True(KnowledgeSource.For("e2e", new Uri("http://localhost:4242"), null)!.TestFeed);
    }
}
