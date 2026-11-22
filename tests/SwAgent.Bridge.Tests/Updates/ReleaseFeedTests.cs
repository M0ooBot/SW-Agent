using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using SwAgent.Bridge.Updates;
using Velopack;
using Xunit;

namespace SwAgent.Bridge.Tests.Updates;

public sealed class ReleaseFeedTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Metadata_check_does_not_touch_the_package_and_download_verifies_the_bytes()
    {
        using var folder = new TempFolder();
        using var handler = new ReleaseHandler();
        using var client = new HttpClient(handler);
        var source = new ReleaseFeed(client, SemanticVersion.Parse("1.0.0"));
        var release = await source.CheckAsync(Ct);
        Assert.NotNull(release);
        Assert.Equal((11L, 12L, 13L, "2.0.0"), (release.ReleaseId, release.FeedId, release.AssetId, release.Version));
        Assert.Equal(0, handler.PackageRequests);
        Assert.EndsWith("/tag/v2.0.0", release.Notes.AbsoluteUri, StringComparison.Ordinal);
        var path = Path.Combine(folder.Path, "candidate.nupkg");
        await source.DownloadAsync(release, path, Ct);
        Assert.Equal(handler.Package, await File.ReadAllBytesAsync(path, Ct));
        Assert.Equal(1, handler.PackageRequests);
        handler.Package = "xyz"u8.ToArray();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            source.DownloadAsync(release, Path.Combine(folder.Path, "replacement.nupkg"), Ct));
    }

    [Fact]
    public async Task Inconsistent_release_digest_fails_before_any_package_download()
    {
        using var handler = new ReleaseHandler { CorruptMetadata = true };
        using var client = new HttpClient(handler);
        var source = new ReleaseFeed(client, SemanticVersion.Parse("1.0.0"));
        await Assert.ThrowsAsync<InvalidDataException>(() => source.CheckAsync(Ct));
        Assert.Equal(0, handler.PackageRequests);
    }

    private sealed class ReleaseHandler : HttpMessageHandler
    {
        private const string Releases = "https://github.com/M0ooBot/SW-Agent-Releases/releases";
        private const string PackageName = "SwAgentRelease-2.0.0-win-full.nupkg";
        private static readonly string Digest = Convert.ToHexString(SHA256.HashData("abc"u8));
        public byte[] Package { get; set; } = "abc"u8.ToArray();
        public bool CorruptMetadata { get; init; }
        public int PackageRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/latest", StringComparison.Ordinal))
                return Json(new
                {
                    id = 11,
                    html_url = Releases + "/tag/v2.0.0",
                    draft = false,
                    prerelease = false,
                    assets = new[]
                    {
                        new { id = 12, name = "releases.win.json", size = 500, digest = (string?)null,
                            browser_download_url = $"{Releases}/download/v2.0.0/releases.win.json" },
                        new { id = 13, name = PackageName, size = 3, digest = (string?)("sha256:" + (CorruptMetadata ? new string('0', 64) : Digest)),
                            browser_download_url = $"{Releases}/download/v2.0.0/{PackageName}" },
                    },
                });
            if (path.EndsWith("/releases.win.json", StringComparison.Ordinal))
                return Json(new
                {
                    Assets = new[]
                    {
                        new { PackageId = ReleaseFeed.PackageId, Version = "3.0.0", Type = "Full",
                            FileName = "unavailable-on-this-release.nupkg", SHA256 = Digest, Size = 3 },
                        new { PackageId = ReleaseFeed.PackageId, Version = "2.0.0", Type = "Full",
                            FileName = PackageName, SHA256 = Digest, Size = 3 },
                    },
                });
            Assert.EndsWith(PackageName, path, StringComparison.Ordinal);
            PackageRequests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Package) });
        }

        private static Task<HttpResponseMessage> Json<T>(T value) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value)) });
    }
}
