using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Velopack;

namespace SwAgent.Bridge.Updates;

internal sealed record AppRelease(long ReleaseId, long FeedId, long AssetId, string Version, string FileName,
    long Size, string Sha256, Uri Notes, Uri Download);

internal interface IAppReleaseFeed
{
    Task<AppRelease?> CheckAsync(CancellationToken cancel);

    Task DownloadAsync(AppRelease release, string path, CancellationToken cancel);
}

internal sealed class ReleaseFeed(HttpClient http, SemanticVersion current) : IAppReleaseFeed
{
    internal const string PackageId = "SwAgentRelease";
    internal const string Channel = "win";
    private const string Repository = "M0ooBot/SW-Agent-Releases";
    private static readonly Uri Latest = new($"https://api.github.com/repos/{Repository}/releases/latest");

    public async Task<AppRelease?> CheckAsync(CancellationToken cancel)
    {
        using var response = await http.GetAsync(Latest, cancel).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();
        var release = await response.Content.ReadFromJsonAsync<GitHubRelease>(cancellationToken: cancel).ConfigureAwait(false)
            ?? throw new InvalidDataException("GitHub returned no release metadata.");
        if (release.Draft || release.Prerelease)
            return null;
        var manifest = release.Assets.SingleOrDefault(asset => asset.Name == $"releases.{Channel}.json");
        if (manifest is null)
            return null;
        // Bind the offer to the latest public release and the actual asset ids on that release.
        var notes = ReleaseUri(release.HtmlUrl, "tag");
        var json = await http.GetStringAsync(ReleaseUri(manifest.Download, "download"), cancel).ConfigureAwait(false);
        var packages = VelopackAssetFeed.FromJson(json).Assets
            .Where(asset => asset.Type == VelopackAssetType.Full && asset.PackageId == PackageId &&
                !asset.Version.IsPrerelease && asset.Version > current)
            .OrderByDescending(asset => asset.Version);
        foreach (var package in packages)
        {
            var asset = release.Assets.SingleOrDefault(asset => asset.Name == package.FileName);
            if (asset is null)
                continue; // cumulative feed entries may point at older GitHub releases
            if (string.IsNullOrWhiteSpace(package.FileName) || Path.GetFileName(package.FileName) != package.FileName ||
                package.Size <= 0 || package.Size != asset.Size || package.SHA256 is not { Length: 64 } sha256 ||
                sha256.Any(c => !Uri.IsHexDigit(c)) ||
                (asset.Digest is not null && !string.Equals(asset.Digest, $"sha256:{sha256}", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("The release package has inconsistent size or SHA-256 metadata.");
            return new AppRelease(release.Id, manifest.Id, asset.Id, package.Version.ToString(), package.FileName,
                package.Size, sha256.ToUpperInvariant(), notes, ReleaseUri(asset.Download, "download"));
        }
        return null;
    }

    public async Task DownloadAsync(AppRelease release, string path, CancellationToken cancel)
    {
        using var response = await http.GetAsync(release.Download, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false);
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        long size = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, cancel).ConfigureAwait(false)) != 0)
        {
            size += read;
            if (size > release.Size)
                throw new InvalidDataException("The app package exceeds the offered size.");
            sha256.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), cancel).ConfigureAwait(false);
        }
        if (size != release.Size || Convert.ToHexString(sha256.GetHashAndReset()) != release.Sha256)
            throw new InvalidDataException("The app package did not match the offered SHA-256 and size.");
        await output.FlushAsync(cancel).ConfigureAwait(false);
        output.Flush(flushToDisk: true);
    }

    private static Uri ReleaseUri(string value, string action)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.Host != "github.com" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            !uri.AbsolutePath.StartsWith($"/{Repository}/releases/{action}/", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The release metadata pointed outside the configured feed.");
        return uri;
    }

    private sealed record GitHubRelease([property: JsonPropertyName("id")] long Id,
        [property: JsonPropertyName("html_url")] string HtmlUrl, bool Draft, bool Prerelease, GitHubAsset[] Assets);

    private sealed record GitHubAsset([property: JsonPropertyName("id")] long Id,
        string Name, long Size, string? Digest, [property: JsonPropertyName("browser_download_url")] string Download);
}
