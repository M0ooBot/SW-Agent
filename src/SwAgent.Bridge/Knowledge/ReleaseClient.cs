using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SwAgent.Bridge.Knowledge;

/// <summary>
/// Where releases come from (SPEC/03 §13.2, §13.5, §13.6): GitHub's API for <c>releases/latest</c> and its direct
/// download URL for the pinned asset; or, in a Debug bridge started with <c>--test-knowledge-feed</c>, the fake feed on
/// <c>http://localhost:&lt;port&gt;</c>, which replaces <c>https://api.github.com/repos/MoZ200701/SW-Macro-Database</c> and
/// serves the pinned download under <c>releases/download/</c>.
/// </summary>
/// <param name="ApiBase">The repository's API URL, ending in <c>/</c>.</param>
/// <param name="DownloadBase">The release downloads' URL, ending in <c>/</c>: the tag and asset name follow.</param>
/// <param name="Pin">The pinned release.</param>
/// <param name="TestFeed">Whether this is the fake feed: plain HTTP to its own origin is then accepted.</param>
internal sealed record KnowledgeSource(Uri ApiBase, Uri DownloadBase, KnowledgePin Pin, bool TestFeed)
{
    /// <summary>The database repository's API URL.</summary>
    public static readonly Uri GitHubApi = new("https://api.github.com/repos/MoZ200701/SW-Macro-Database/");

    /// <summary>The database's release downloads (no API, SPEC/03 §13.5).</summary>
    public static readonly Uri GitHubDownloads = new("https://github.com/MoZ200701/SW-Macro-Database/releases/download/");

    /// <summary><c>releases/latest</c>.</summary>
    public Uri LatestUrl => new(ApiBase, "releases/latest");

    /// <summary>The pinned asset's direct URL: <c>&lt;downloads&gt;/&lt;tag&gt;/sw-macro-database-&lt;version&gt;.zip</c>.</summary>
    public Uri PinnedUrl => new(DownloadBase, Uri.EscapeDataString(Pin.Tag) + "/" + Pin.AssetName);

    /// <summary>GitHub, with this pin.</summary>
    /// <param name="pin">The pin.</param>
    /// <returns>The source.</returns>
    public static KnowledgeSource GitHub(KnowledgePin pin) => new(GitHubApi, GitHubDownloads, pin, TestFeed: false);

    /// <summary>The fake feed at a <c>http://localhost:&lt;port&gt;</c> URL (<see cref="IsFeedUrl"/>), with a test pin.</summary>
    /// <param name="feed">The feed's URL.</param>
    /// <param name="pin">The pin.</param>
    /// <returns>The source.</returns>
    public static KnowledgeSource Feed(Uri feed, KnowledgePin pin)
    {
        ArgumentNullException.ThrowIfNull(feed);
        if (!IsFeedUrl(feed))
            throw new ArgumentException($"A knowledge test feed is http://localhost:<port> (got '{feed}').", nameof(feed));
        return new(new Uri(feed, "/"), new Uri(feed, "/releases/download/"), pin, TestFeed: true);
    }

    /// <summary>
    /// The source a bridge or CLI mode uses (SPEC/03 §2, §13.2): the fake feed when one is named; else GitHub for the
    /// product; else (a test instance without a feed) none, so it never makes an HTTP request.
    /// </summary>
    /// <param name="instance">The test instance, or null for the product.</param>
    /// <param name="feed">The fake feed's URL, or null.</param>
    /// <param name="testPin">The test pin (<c>--test-knowledge-pin</c>), or null for the compiled one.</param>
    /// <returns>The source, or null.</returns>
    public static KnowledgeSource? For(string? instance, Uri? feed, KnowledgePin? testPin) =>
        feed is not null ? Feed(feed, testPin ?? KnowledgePin.Compiled)
        : instance is null ? GitHub(KnowledgePin.Compiled)
        : null;

    /// <summary>Whether a URL names a fake feed: <c>http://localhost:&lt;port&gt;</c>, nothing else.</summary>
    /// <param name="url">The URL.</param>
    /// <returns>Whether it is one.</returns>
    public static bool IsFeedUrl(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        return url.IsAbsoluteUri && url.Scheme == Uri.UriSchemeHttp && url.Host == "localhost" && !url.IsDefaultPort
            && url.AbsolutePath == "/" && url.Query.Length == 0 && url.Fragment.Length == 0 && url.UserInfo.Length == 0;
    }

    /// <summary>Whether a URL (a download, a redirect's target) may be fetched: HTTPS, or the fake feed's own origin.</summary>
    /// <param name="url">The URL.</param>
    /// <returns>Whether it may.</returns>
    public bool Allows(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!url.IsAbsoluteUri)
            return false;
        if (url.Scheme == Uri.UriSchemeHttps)
            return true;
        return TestFeed && Uri.Compare(url, ApiBase, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;
    }
}

/// <summary><c>releases/latest</c>'s answer: a release, or <c>304</c> (<see cref="Release"/> null).</summary>
/// <param name="Release">The release, or null for nothing new.</param>
/// <param name="ETag">The answer's ETag, or null.</param>
internal sealed record LatestAnswer(ReleaseInfo? Release, string? ETag);

/// <summary>A downloaded file in staging, hashed as it was written.</summary>
/// <param name="Path">The file.</param>
/// <param name="Size">Its size.</param>
/// <param name="Sha256">Its SHA-256, 64 lower-case hex digits.</param>
internal sealed record Downloaded(string Path, long Size, string Sha256);

/// <summary>
/// The HTTP side of SPEC/03 §13.2–§13.3 step 1: <c>GET releases/latest</c> (<c>Accept: application/vnd.github+json</c>,
/// <c>User-Agent: SW-Agent/&lt;bridge version&gt;</c> and nothing about the user or machine, <c>If-None-Match</c>, 30 s, no
/// credentials) and downloads, hashing as they go. Redirects are followed by hand, only to URLs the source allows
/// (HTTPS; the fake feed's own origin). Every failure is a <see cref="KnowledgeTransientException"/>.
/// </summary>
internal sealed class ReleaseClient : IDisposable
{
    /// <summary>The API request's timeout.</summary>
    public static readonly TimeSpan ApiTimeout = TimeSpan.FromSeconds(30);

    /// <summary>A download's timeout.</summary>
    public static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(10);

    private const int MaxRedirects = 5;

    private readonly KnowledgeSource _source;
    private readonly HttpClient _http;
    private readonly string _userAgent;

    /// <summary>A client of a source.</summary>
    /// <param name="source">The source.</param>
    /// <param name="handler">The HTTP handler (redirects off; disposed with the client).</param>
    /// <param name="bridgeVersion">The bridge's version, for the User-Agent.</param>
    public ReleaseClient(KnowledgeSource source, HttpMessageHandler handler, string bridgeVersion)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        ArgumentNullException.ThrowIfNull(handler);
        _http = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        _userAgent = "SW-Agent/" + bridgeVersion;
    }

    /// <summary>The handler the product uses: no automatic redirects, no cookies, no credentials.</summary>
    /// <returns>A new handler.</returns>
    public static HttpMessageHandler NewHandler() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        Credentials = null,
        PreAuthenticate = false,
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = TimeSpan.FromSeconds(30),
    };

    /// <summary>Asks for the latest release.</summary>
    /// <param name="etag">The stored ETag, sent as <c>If-None-Match</c>, or null.</param>
    /// <param name="cancellationToken">Stops it.</param>
    /// <returns>The answer.</returns>
    /// <exception cref="KnowledgeTransientException">The request failed.</exception>
    public async Task<LatestAnswer> LatestAsync(string? etag, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(ApiTimeout);
        try
        {
            using var response = await SendAsync(_source.LatestUrl, etag, "application/vnd.github+json", limit.Token, cancellationToken).ConfigureAwait(false);
            var answerTag = response.Headers.ETag?.ToString();
            if (response.StatusCode == HttpStatusCode.NotModified)
                return new LatestAnswer(null, answerTag ?? etag);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new KnowledgeTransientException($"{_source.LatestUrl} answered HTTP {(int)response.StatusCode}{RateLimit(response)}");
            await response.Content.LoadIntoBufferAsync(1 << 20, limit.Token).ConfigureAwait(false);
            var bytes = await response.Content.ReadAsByteArrayAsync(limit.Token).ConfigureAwait(false);
            return new LatestAnswer(ParseRelease(bytes), answerTag);
        }
        catch (Exception ex) when (Transient(ex, cancellationToken) is { } why)
        {
            throw new KnowledgeTransientException($"{_source.LatestUrl}: {why}", ex);
        }
    }

    /// <summary>
    /// Downloads a URL into a new file in a folder, hashing as it goes (SPEC/03 §13.3 step 1): more bytes than
    /// <paramref name="size"/> (or <paramref name="maxBytes"/>), or fewer when the stream ends, is transient.
    /// </summary>
    /// <param name="url">The URL.</param>
    /// <param name="size">The size the release says, or null (the pinned download).</param>
    /// <param name="maxBytes">The most bytes accepted.</param>
    /// <param name="folder">The folder (<c>skills.staging\</c>).</param>
    /// <param name="cancellationToken">Stops it.</param>
    /// <returns>The file, its size and hash.</returns>
    /// <exception cref="KnowledgeTransientException">The download failed or was cut short.</exception>
    public async Task<Downloaded> DownloadAsync(Uri url, long? size, long maxBytes, string folder, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!_source.Allows(url))
            throw new KnowledgeTransientException($"{url}: not an HTTPS URL; not downloaded");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".download");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(DownloadTimeout);
        var most = Math.Min(size ?? maxBytes, maxBytes);
        try
        {
            using var response = await SendAsync(url, null, "application/octet-stream", limit.Token, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new KnowledgeTransientException($"{url} answered HTTP {(int)response.StatusCode}{RateLimit(response)}");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            var input = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
            await using (input.ConfigureAwait(false))
            {
                var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous);
                await using (output.ConfigureAwait(false))
                {
                    var buffer = new byte[1 << 16];
                    int read;
                    while ((read = await input.ReadAsync(buffer, limit.Token).ConfigureAwait(false)) > 0)
                    {
                        total += read;
                        if (total > most)
                            throw new KnowledgeTransientException($"{url} sent more than {most} bytes");
                        hash.AppendData(buffer, 0, read);
                        await output.WriteAsync(buffer.AsMemory(0, read), limit.Token).ConfigureAwait(false);
                    }
                }
            }
            if (size is { } expected && total < expected)
                throw new KnowledgeTransientException($"{url}: the download ended after {total} of {expected} bytes");
            return new Downloaded(path, total, Convert.ToHexStringLower(hash.GetHashAndReset()));
        }
        catch (Exception ex) when (ex is not KnowledgeTransientException && Transient(ex, cancellationToken) is { } why)
        {
            TryDelete(path);
            throw new KnowledgeTransientException($"{url}: {why}", ex);
        }
        catch
        {
            TryDelete(path);
            throw;
        }
    }

    /// <inheritdoc/>
    public void Dispose() => _http.Dispose();

    /// <summary>Reads <c>releases/latest</c>'s JSON (the fields SPEC/03 §13.2 needs).</summary>
    /// <param name="bytes">The body.</param>
    /// <returns>The release.</returns>
    /// <exception cref="KnowledgeTransientException">It is not a release.</exception>
    internal static ReleaseInfo ParseRelease(byte[] bytes)
    {
        try
        {
            var json = JsonNode.Parse(bytes) as JsonObject ?? throw new JsonException("not an object");
            var assets = new List<ReleaseAsset>();
            foreach (var item in json["assets"] as JsonArray ?? [])
            {
                if (item is not JsonObject asset)
                    continue;
                assets.Add(new ReleaseAsset(
                    Text(asset, "name") ?? "",
                    Text(asset, "state") ?? "",
                    asset["size"] is JsonValue s && s.TryGetValue<long>(out var size) ? size : -1,
                    Text(asset, "digest"),
                    Text(asset, "browser_download_url") ?? ""));
            }
            return new ReleaseInfo(Text(json, "tag_name") ?? throw new JsonException("'tag_name' is missing"), Text(json, "body"), Text(json, "published_at"), assets);
        }
        catch (JsonException ex)
        {
            throw new KnowledgeTransientException($"releases/latest is not a release ({ex.Message})", ex);
        }
    }

    private static string? Text(JsonObject json, string name) => json[name] is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;

    // Follows redirects only to allowed URLs; the caller disposes the final response.
    private async Task<HttpResponseMessage> SendAsync(Uri url, string? etag, string accept, CancellationToken limit, CancellationToken cancellationToken)
    {
        for (var hop = 0; ; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
            if (etag is not null)
                request.Headers.TryAddWithoutValidation("If-None-Match", etag);
            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit).ConfigureAwait(false);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308))
                return response;
            var location = response.Headers.Location;
            response.Dispose();
            if (location is null || hop >= MaxRedirects)
                throw new KnowledgeTransientException($"{url}: a redirect without a usable Location, or too many redirects");
            var next = location.IsAbsoluteUri ? location : new Uri(url, location);
            if (!_source.Allows(next))
                throw new KnowledgeTransientException($"{url} redirects to {next}, which is not HTTPS; not followed");
            cancellationToken.ThrowIfCancellationRequested();
            url = next;
        }
    }

    private static string RateLimit(HttpResponseMessage response) =>
        (int)response.StatusCode is 403 or 429 ? " (rate limited, or refused)" : "";

    // Why a failure is transient, or null when it is the caller's cancellation (the bridge is stopping).
    private static string? Transient(Exception ex, CancellationToken cancellationToken) => ex switch
    {
        OperationCanceledException when cancellationToken.IsCancellationRequested => null,
        OperationCanceledException => "timed out",
        HttpRequestException http => http.Message,
        IOException io => io.Message,
        UnauthorizedAccessException access => access.Message,
        _ => null,
    };

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Staging is emptied at the next start of a knowledge operation.
        }
    }
}
