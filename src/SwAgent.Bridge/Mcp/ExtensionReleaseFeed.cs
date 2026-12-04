using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using SwAgent.Bridge.Knowledge;
using SwAgent.Extensions.Packaging;

namespace SwAgent.Bridge.Mcp;

internal sealed record ExtensionRelease(Uri Source, string Owner, string FileName, long Size, string Digest, Uri Download);

internal sealed class ExtensionReleaseFeed(HttpClient client)
{
    internal static readonly HttpClient DefaultClient = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient(new HttpClientHandler { UseCookies = false, UseDefaultCredentials = false })
        {
            Timeout = TimeSpan.FromMinutes(2),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SW-Agent-Extensions/1");
        return client;
    }

    internal async Task<ExtensionRelease?> FindAsync(string source, string? id, CancellationToken cancel)
    {
        var requested = ReleaseUrl.Parse(source);
        var endpoint = id is not null || requested.Tag is null ? "latest" : $"tags/{Uri.EscapeDataString(requested.Tag)}";
        var api = new Uri($"https://api.github.com/repos/{requested.Owner}/{requested.Repo}/releases/{endpoint}");
        using var response = await client.GetAsync(api, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false);
        using var bytes = new MemoryStream();
        await CopyAsync(stream, bytes, KnowledgeFiles.MaxJsonBytes, cancel).ConfigureAwait(false);
        var release = JsonSerializer.Deserialize<GitHubRelease>(bytes.ToArray(), JsonSerializerOptions.Web)
            ?? throw new InvalidDataException("The release did not supply metadata.");
        var actual = ReleaseUrl.Parse(release.HtmlUrl);
        var moved = id is not null && response.RequestMessage?.RequestUri is { } resolved &&
            api != resolved && resolved.Scheme == Uri.UriSchemeHttps && resolved.Host == api.Host &&
            resolved.IsDefaultPort && resolved.UserInfo.Length == 0;
        if (actual.Tag is null || (!actual.SameRepository(requested) && !moved) || release.Draft ||
            (id is null && requested.Tag is not null && actual.Tag != requested.Tag))
            throw new InvalidDataException("The metadata does not match the public GitHub release.");
        var packageAssets = (release.Assets ?? []).Where(asset => asset is { State: "uploaded", Name: { } name } &&
            name.EndsWith(".swext.zip", StringComparison.Ordinal) &&
            (id is null || (name.StartsWith(id + "-", StringComparison.Ordinal) &&
                SemanticVersion.TryParse(name[(id.Length + 1)..^".swext.zip".Length], out _)))).Take(2).ToArray();
        if (packageAssets.Length == 0)
            return null;
        if (packageAssets.Length != 1)
            throw new InvalidDataException("The GitHub release has more than one matching extension asset.");
        var asset = packageAssets[0];
        if (asset.Digest is not { Length: 71 } digest || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ||
            !digest[7..].All(Uri.IsHexDigit))
            throw new InvalidDataException("The GitHub release asset does not provide a valid SHA-256 digest.");
        if (asset.Size <= 0 || asset.Size > VerifierLimits.Default.MaxAssetBytes ||
            asset.Name is null || PackagePath.Problem(asset.Name) is not null || asset.Name.Contains('/'))
            throw new InvalidDataException("The GitHub release asset has an invalid name or size.");
        var download = new Uri($"https://github.com/{actual.Owner}/{actual.Repo}/releases/download/{Uri.EscapeDataString(actual.Tag)}/{Uri.EscapeDataString(asset.Name)}");
        if (!Uri.TryCreate(asset.Download, UriKind.Absolute, out var browserDownload) || download != browserDownload)
            throw new InvalidDataException("The asset download does not belong to the GitHub release.");
        return new(new Uri(release.HtmlUrl), actual.Owner, asset.Name, asset.Size, digest[7..].ToLowerInvariant(), download);
    }

    internal async Task DownloadAsync(ExtensionRelease release, string path, CancellationToken cancel)
    {
        using var response = await client.GetAsync(release.Download, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false);
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
        await CopyAsync(source, output, release.Size, cancel).ConfigureAwait(false);
    }

    private static async Task CopyAsync(Stream source, Stream output, long limit, CancellationToken cancel)
    {
        var buffer = new byte[65536];
        long size = 0;
        for (int read; (read = await source.ReadAsync(buffer, cancel).ConfigureAwait(false)) > 0;)
        {
            size += read;
            if (size > limit)
                throw new InvalidDataException("The release response exceeded its size limit.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancel).ConfigureAwait(false);
        }
    }

    private sealed record ReleaseUrl(string Owner, string Repo, string? Tag)
    {
        internal static ReleaseUrl Parse(string? value)
        {
            if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
                uri.Host != "github.com" || uri.UserInfo.Length != 0 || !uri.IsDefaultPort ||
                uri.Query.Length != 0 || uri.Fragment.Length != 0)
                throw new InvalidDataException("Enter a public https://github.com release URL.");
            var parts = uri.AbsolutePath.Trim('/').Split('/', 5);
            if (parts.Length < 3 || !Slug(parts[0]) || !Slug(parts[1]) || parts[2] != "releases")
                throw new InvalidDataException("Enter a GitHub URL ending in /releases, /releases/latest or /releases/tag/<tag>.");
            var (owner, repo) = (parts[0], parts[1]);
            return parts switch
            {
                [_, _, "releases"] or [_, _, "releases", "latest"] => new(owner, repo, null),
                [_, _, "releases", "tag", { Length: > 0 } tag] => new(owner, repo, Uri.UnescapeDataString(tag)),
                _ => throw new InvalidDataException("Enter a GitHub URL ending in /releases, /releases/latest or /releases/tag/<tag>."),
            };
        }

        internal bool SameRepository(ReleaseUrl other) =>
            Owner.Equals(other.Owner, StringComparison.OrdinalIgnoreCase) && Repo.Equals(other.Repo, StringComparison.OrdinalIgnoreCase);

        private static bool Slug(string value) => value is { Length: > 0 and <= 100 } &&
            value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') && value is not ("." or "..");
    }

    private sealed record GitHubRelease([property: JsonPropertyName("html_url")] string HtmlUrl, bool Draft, GitHubAsset[] Assets);
    private sealed record GitHubAsset(string Name, string State, long Size, string? Digest, [property: JsonPropertyName("browser_download_url")] string Download);
}
