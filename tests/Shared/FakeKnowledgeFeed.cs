using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace SwAgent.Tests.Shared;

/// <summary>An asset the fake feed serves (SPEC/03 §13.6), with its release-level faults.</summary>
/// <param name="Name">The file name.</param>
/// <param name="Bytes">Its content.</param>
internal sealed record FeedAsset(string Name, byte[] Bytes)
{
    /// <summary>GitHub's state: <c>uploaded</c>, or another for an asset not uploaded yet.</summary>
    public string State { get; init; } = "uploaded";

    /// <summary>The digest the release states; null for the true one (a wrong one is a fault).</summary>
    public string? Digest { get; init; }

    /// <summary>A short download: only this many bytes are sent (the release states the whole size); null sends all.</summary>
    public int? ServeBytes { get; init; }

    /// <summary>Lie about the HTTP Content-Length so the client sees a connection cut off mid-body.</summary>
    public bool CutConnection { get; init; }

    /// <summary>The digest the release states.</summary>
    public string StatedDigest => Digest ?? "sha256:" + TestPackageBuilder.Sha256(Bytes);
}

/// <summary>A release the fake feed serves as <c>releases/latest</c>.</summary>
/// <param name="Tag">Its tag.</param>
/// <param name="Notes">Its body.</param>
/// <param name="Assets">Its assets.</param>
internal sealed record FeedRelease(string Tag, string Notes, IReadOnlyList<FeedAsset> Assets)
{
    /// <summary>When it was published.</summary>
    public string PublishedAt { get; init; } = "2026-11-20T09:00:00Z";

    /// <summary>A release of a test package: tag <c>v&lt;version&gt;</c>, its zip as <c>sw-macro-database-&lt;version&gt;.zip</c>.</summary>
    /// <param name="builder">The package.</param>
    /// <param name="notes">The notes.</param>
    /// <returns>The release.</returns>
    public static FeedRelease Of(TestPackageBuilder builder, string notes = "## Changes\n\n- A test release.\n")
    {
        ArgumentNullException.ThrowIfNull(builder);
        return new FeedRelease("v" + builder.Version, notes, [new FeedAsset($"sw-macro-database-{builder.Version}.zip", builder.ZipBytes())]);
    }
}

/// <summary>One request the fake feed answered.</summary>
/// <param name="Path">The path asked for.</param>
/// <param name="IfNoneMatch">Its <c>If-None-Match</c>, or null.</param>
/// <param name="UserAgent">Its <c>User-Agent</c>, or null.</param>
/// <param name="Accept">Its <c>Accept</c>, or null.</param>
/// <param name="Status">The status answered.</param>
internal sealed record FeedRequest(string Path, string? IfNoneMatch, string? UserAgent, string? Accept, int Status);

/// <summary>
/// The fake release feed (SPEC/03 §13.6): a small HTTP/1.1 server on <c>http://localhost:&lt;port&gt;</c> (both loopbacks
/// only, one request per connection) that a Debug bridge's <c>--test-knowledge-feed</c> points at. It serves <c>releases/latest</c>
/// (<see cref="Latest"/>, with an ETag and <c>304</c> for a matching <c>If-None-Match</c>), each asset of it and every
/// other added download under <c>releases/download/&lt;tag&gt;/&lt;name&gt;</c> (the pinned path), a <c>500</c> for everything
/// while <see cref="FailWith500"/> is set, and a log of the requests.
/// </summary>
internal sealed class FakeKnowledgeFeed : IAsyncDisposable
{
    private readonly TcpListener[] _listeners;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task[] _accepting;
    private readonly Lock _gate = new();
    private readonly List<FeedRequest> _requests = [];
    private readonly Dictionary<string, FeedAsset> _downloads = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TimeSpan> _delays = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _redirects = new(StringComparer.Ordinal);
    private volatile bool _failWith500;
    private FeedRelease? _latest;

    private FakeKnowledgeFeed()
    {
        _listeners = ListenOnBothLoopbacks();
        Url = new Uri($"http://localhost:{((IPEndPoint)_listeners[0].LocalEndpoint).Port}/");
        _accepting = [.. _listeners.Select(l => Task.Run(() => AcceptAsync(l)))];
    }

    // "localhost" resolves to ::1 first: a feed on 127.0.0.1 alone costs every connection Windows' two-second wait for a
    // refused ::1, so it listens on both, on one port (loopback only: no firewall prompt).
    private static TcpListener[] ListenOnBothLoopbacks()
    {
        for (var attempt = 1; ; attempt++)
        {
            var v4 = new TcpListener(IPAddress.Loopback, 0);
            v4.Start();
            TcpListener? v6 = null;
            try
            {
                v6 = new TcpListener(IPAddress.IPv6Loopback, ((IPEndPoint)v4.LocalEndpoint).Port);
                v6.Start();
                return [v4, v6];
            }
            catch (SocketException ex)
            {
                v6?.Stop();
                if (ex.SocketErrorCode != SocketError.AddressAlreadyInUse)
                    return [v4];
                v4.Stop();
                if (attempt == 20)
                    throw;
            }
        }
    }

    /// <summary>Starts a feed on a free port.</summary>
    /// <returns>The feed.</returns>
    public static FakeKnowledgeFeed Start(string? githubRepository = null) => new() { GitHubRepository = githubRepository };

    /// <summary>The feed's URL, <c>http://localhost:&lt;port&gt;/</c>.</summary>
    public Uri Url { get; }

    /// <summary>Optional GitHub repository identity for extension release fixtures.</summary>
    public string? GitHubRepository { get; init; }

    /// <summary>The URL as <c>--test-knowledge-feed</c> takes it.</summary>
    public string Argument => Url.GetLeftPart(UriPartial.Authority);

    /// <summary>What <c>releases/latest</c> answers; null answers <c>404</c>.</summary>
    public FeedRelease? Latest
    {
        get
        {
            lock (_gate)
                return _latest;
        }
        set
        {
            lock (_gate)
            {
                _latest = value;
                foreach (var asset in value?.Assets ?? [])
                    _downloads[DownloadPath(value!.Tag, asset.Name)] = asset;
            }
        }
    }

    /// <summary>While set, every request is answered <c>500</c>.</summary>
    public bool FailWith500
    {
        get => _failWith500;
        set => _failWith500 = value;
    }

    /// <summary>The requests answered, in order.</summary>
    public IReadOnlyList<FeedRequest> Requests
    {
        get
        {
            lock (_gate)
                return [.. _requests];
        }
    }

    /// <summary>Serves a download (such as the pinned package) under <c>releases/download/&lt;tag&gt;/&lt;name&gt;</c>.</summary>
    /// <param name="tag">The tag.</param>
    /// <param name="asset">The asset.</param>
    public void AddDownload(string tag, FeedAsset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        lock (_gate)
            _downloads[DownloadPath(tag, asset.Name)] = asset;
    }

    /// <summary>Makes a request to the path return a redirect.</summary>
    public void Redirect(string path, string location)
    {
        lock (_gate)
            _redirects[path] = location;
    }

    /// <summary>Delays writing a matched response after the request is logged.</summary>
    public void DelayResponse(string path, TimeSpan delay)
    {
        lock (_gate)
            _delays[path] = delay;
    }

    /// <summary>The <c>releases/latest</c> ETag of the current <see cref="Latest"/>.</summary>
    /// <returns>The quoted ETag, or null.</returns>
    public string? LatestETag()
    {
        var latest = Latest;
        return latest is null ? null : ETag(LatestJson(latest));
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        foreach (var listener in _listeners)
            listener.Stop();
        try
        {
            await Task.WhenAll(_accepting);
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // stopped
        }
        _stop.Dispose();
    }

    private static string DownloadPath(string tag, string name) => $"/releases/download/{tag}/{name}";

    private async Task AcceptAsync(TcpListener listener)
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var (path, headers) = await ReadHeadAsync(stream);
                var (status, body, extra, length) = Answer(path, headers);
                TimeSpan delay;
                lock (_gate)
                {
                    _requests.Add(new FeedRequest(path, headers.GetValueOrDefault("if-none-match"), headers.GetValueOrDefault("user-agent"), headers.GetValueOrDefault("accept"), status));
                    delay = _delays.GetValueOrDefault(path);
                }
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, _stop.Token);
                var head = new StringBuilder();
                head.Append(System.Globalization.CultureInfo.InvariantCulture, $"HTTP/1.1 {status} {Reason(status)}\r\n");
                head.Append(System.Globalization.CultureInfo.InvariantCulture, $"Content-Length: {length ?? body.Length}\r\n");
                head.Append("Connection: close\r\n");
                foreach (var (name, value) in extra)
                    head.Append(System.Globalization.CultureInfo.InvariantCulture, $"{name}: {value}\r\n");
                head.Append("\r\n");
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), _stop.Token);
                await stream.WriteAsync(body, _stop.Token);
                await stream.FlushAsync(_stop.Token);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException or InvalidDataException)
            {
                // the client went away, or the feed stopped
            }
        }
    }

    private (int Status, byte[] Body, List<(string, string)> Headers, int? Length) Answer(string path, Dictionary<string, string> headers)
    {
        if (FailWith500)
            return (500, "{\"message\":\"Server Error\"}"u8.ToArray(), [], null);
        lock (_gate)
        {
            if (_redirects.TryGetValue(path, out var location))
                return (302, [], [("Location", location)], null);
        }
        if (path == "/releases/latest" || (GitHubRepository is not null && Latest is { } current &&
            path == $"/releases/tags/{current.Tag}"))
        {
            if (Latest is not { } latest)
                return (404, "{\"message\":\"Not Found\"}"u8.ToArray(), [], null);
            var json = LatestJson(latest);
            var etag = ETag(json);
            if (headers.GetValueOrDefault("if-none-match") == etag)
                return (304, [], [("ETag", etag)], null);
            return (200, json, [("ETag", etag), ("Content-Type", "application/json; charset=utf-8")], null);
        }
        FeedAsset? asset;
        lock (_gate)
            asset = _downloads.GetValueOrDefault(path);
        if (asset is null)
            return (404, "Not Found"u8.ToArray(), [], null);
        var bytes = asset.ServeBytes is { } n ? asset.Bytes[..n] : asset.Bytes;
        return (200, bytes, [("Content-Type", "application/octet-stream")], asset.CutConnection ? asset.Bytes.Length : null);
    }

    private byte[] LatestJson(FeedRelease release) => Encoding.UTF8.GetBytes(new JsonObject
    {
        ["tag_name"] = release.Tag,
        ["html_url"] = GitHubRepository is null ? null : $"https://github.com/{GitHubRepository}/releases/tag/{release.Tag}",
        ["name"] = release.Tag,
        ["body"] = release.Notes,
        ["published_at"] = release.PublishedAt,
        ["assets"] = new JsonArray([.. release.Assets.Select(a => (JsonNode?)new JsonObject
        {
            ["name"] = a.Name,
            ["state"] = a.State,
            ["size"] = a.Bytes.Length,
            ["digest"] = a.StatedDigest,
            ["browser_download_url"] = GitHubRepository is null ? new Uri(Url, DownloadPath(release.Tag, a.Name).TrimStart('/')).ToString() :
                $"https://github.com/{GitHubRepository}{DownloadPath(release.Tag, a.Name)}",
        })]),
    }.ToJsonString());

    private static string ETag(byte[] json) => "\"" + TestPackageBuilder.Sha256(json)[..16] + "\"";

    private static async Task<(string Path, Dictionary<string, string> Headers)> ReadHeadAsync(NetworkStream stream)
    {
        var bytes = new List<byte>();
        var one = new byte[1];
        while (bytes.Count < 4 || !(bytes[^4] == '\r' && bytes[^3] == '\n' && bytes[^2] == '\r' && bytes[^1] == '\n'))
        {
            if (await stream.ReadAsync(one) == 0 || bytes.Count > 16384)
                throw new InvalidDataException("not an HTTP request");
            bytes.Add(one[0]);
        }
        var lines = Encoding.ASCII.GetString([.. bytes]).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var request = lines[0].Split(' ');
        if (request.Length != 3 || request[0] != "GET")
            throw new InvalidDataException("only GET is served");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon > 0)
                headers[line[..colon].Trim().ToLowerInvariant()] = line[(colon + 1)..].Trim();
        }
        return (Uri.UnescapeDataString(request[1]), headers);
    }

    private static string Reason(int status) => status switch
    {
        200 => "OK",
        302 => "Found",
        304 => "Not Modified",
        404 => "Not Found",
        _ => "Server Error",
    };
}
