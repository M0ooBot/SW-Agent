using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Core;

namespace SwAgent.Bridge.Knowledge;

/// <summary>A release's content is wrong (SPEC/03 §13.2's refusal): recorded, never retried for this bridge version.</summary>
internal sealed class KnowledgeRefusedException : Exception
{
    public KnowledgeRefusedException(string message)
        : base(message)
    {
    }

    public KnowledgeRefusedException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>
/// A check, download or install failed for a reason that may pass (SPEC/03 §13.2's transient failure: the network, a
/// timeout, an HTTP error or rate limit, a download cut short, the disk, a rename that keeps failing): nothing is
/// recorded as refused, and it is tried again at <c>retryAfter</c>.
/// </summary>
internal sealed class KnowledgeTransientException : Exception
{
    public KnowledgeTransientException(string message)
        : base(message)
    {
    }

    public KnowledgeTransientException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>
/// <c>skills\current.json</c> (SPEC/03 §13.1): the installed package in use, the one before it (rollback's target), and
/// the versions not to offer again (rolled back from, or found unusable). <c>{"schema":1,"current":"2.0.0",
/// "previous":null,"skipped":[]}</c>, written atomically. <see cref="Current"/> is null only while no usable package is
/// installed.
/// </summary>
/// <param name="Current">The current version, or null.</param>
/// <param name="Previous">The previous version, or null.</param>
/// <param name="Skipped">Versions not offered again.</param>
internal sealed record CurrentState(string? Current, string? Previous, IReadOnlyList<string> Skipped)
{
    /// <summary>The file's schema.</summary>
    public const int Schema = 1;

    /// <summary>Nothing installed.</summary>
    public static readonly CurrentState Empty = new(null, null, []);

    /// <summary>The state in words, for the log and for comparing.</summary>
    /// <returns>"current 2.1.0, previous 2.0.0, skipped [1.9.0]".</returns>
    public override string ToString() => $"current {Current ?? "none"}, previous {Previous ?? "none"}, skipped [{string.Join(", ", Skipped)}]";

    /// <summary>Reads the file.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The state, or null when the file does not exist.</returns>
    /// <exception cref="KnowledgePackageException">It exists but cannot be read or is not the format.</exception>
    public static CurrentState? Read(string path)
    {
        byte[] bytes;
        try
        {
            if (!File.Exists(path))
                return null;
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new KnowledgePackageException($"current.json cannot be read ({ex.Message}).", ex);
        }
        try
        {
            var json = JsonNode.Parse(bytes) as JsonObject ?? throw new KnowledgePackageException("current.json is not a JSON object.");
            if (json["schema"] is not JsonValue schema || !schema.TryGetValue<int>(out var number) || number != Schema)
                throw new KnowledgePackageException($"current.json: 'schema' is not {Schema}.");
            var skipped = json["skipped"] as JsonArray ?? throw new KnowledgePackageException("current.json: 'skipped' must be an array.");
            return new CurrentState(
                Version(json, "current"),
                Version(json, "previous"),
                [.. skipped.Select(s => s is JsonValue v && v.TryGetValue<string>(out var text) && IsVersion(text)
                    ? text
                    : throw new KnowledgePackageException("current.json: 'skipped' must hold versions."))]);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new KnowledgePackageException($"current.json is not valid JSON ({ex.Message}).", ex);
        }
    }

    /// <summary>Writes the file atomically.</summary>
    /// <param name="path">The file.</param>
    public void Write(string path)
    {
        var json = new JsonObject
        {
            ["schema"] = Schema,
            ["current"] = Current,
            ["previous"] = Previous,
            ["skipped"] = new JsonArray([.. Skipped.Select(s => (JsonNode?)s)]),
        };
        AtomicFile.Write(path, Encoding.UTF8.GetBytes(json.ToJsonString() + "\n"));
    }

    private static string? Version(JsonObject json, string name) => json[name] switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var text) && IsVersion(text) => text,
        _ => throw new KnowledgePackageException($"current.json: '{name}' must be a version or null."),
    };

    private static bool IsVersion(string text) => SemanticVersion.TryParse(text, out _);
}

/// <summary>A release this bridge version refused (SPEC/03 §13.2): not offered again until the bridge changes.</summary>
/// <param name="Version">The release's version.</param>
/// <param name="Reason">Why.</param>
/// <param name="BridgeVersion">The bridge version that refused it.</param>
internal sealed record RefusedRelease(string Version, string Reason, string BridgeVersion);

/// <summary>
/// <c>cache\knowledge-update.json</c> (SPEC/03 §13.1): what the update check remembers. Read leniently: a missing or
/// broken file is an empty cache (a check is then due), never a failure.
/// </summary>
/// <param name="ETag">The ETag of the last <c>releases/latest</c> answer that reached an end state, or null.</param>
/// <param name="LastCheck">When the last check ended, or null.</param>
/// <param name="LastOutcome">What it came to, in words, or null.</param>
/// <param name="RetryAfter">When to try again after a transient failure, or null.</param>
/// <param name="Refused">The last release refused, or null.</param>
internal sealed record UpdateCache(string? ETag, DateTimeOffset? LastCheck, string? LastOutcome, DateTimeOffset? RetryAfter, RefusedRelease? Refused)
{
    /// <summary>Nothing remembered.</summary>
    public static readonly UpdateCache Empty = new(null, null, null, null, null);

    /// <summary>Reads the file; missing or unreadable is <see cref="Empty"/>.</summary>
    /// <param name="path">The file.</param>
    /// <param name="log">Where an unreadable file is logged.</param>
    /// <returns>The cache.</returns>
    public static UpdateCache Read(string path, IBridgeLog log)
    {
        try
        {
            if (!File.Exists(path))
                return Empty;
            if (JsonNode.Parse(File.ReadAllBytes(path)) is not JsonObject json)
                throw new JsonException("not an object");
            var refused = json["refused"] as JsonObject;
            return new UpdateCache(
                Text(json, "etag"),
                Time(json, "lastCheck"),
                Text(json, "lastOutcome"),
                Time(json, "retryAfter"),
                refused is null || Text(refused, "version") is not { } version
                    ? null
                    : new RefusedRelease(version, Text(refused, "reason") ?? "", Text(refused, "bridgeVersion") ?? ""));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
        {
            log.Event("knowledge.cacheUnreadable", $"{path}: {ex.Message}; a check is due");
            return Empty;
        }
    }

    /// <summary>Writes the file atomically.</summary>
    /// <param name="path">The file.</param>
    public void Write(string path)
    {
        var json = new JsonObject
        {
            ["etag"] = ETag,
            ["lastCheck"] = LastCheck?.ToString("O", CultureInfo.InvariantCulture),
            ["lastOutcome"] = LastOutcome,
            ["retryAfter"] = RetryAfter?.ToString("O", CultureInfo.InvariantCulture),
            ["refused"] = Refused is { } r ? new JsonObject { ["version"] = r.Version, ["reason"] = r.Reason, ["bridgeVersion"] = r.BridgeVersion } : null,
        };
        AtomicFile.Write(path, Encoding.UTF8.GetBytes(json.ToJsonString() + "\n"));
    }

    private static string? Text(JsonObject json, string name) => json[name] is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;

    private static DateTimeOffset? Time(JsonObject json, string name) =>
        Text(json, name) is { } text ? DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind) : null;
}

/// <summary>A release's asset, as <c>releases/latest</c> describes it (SPEC/03 §13.2).</summary>
/// <param name="Name">The file name.</param>
/// <param name="State">GitHub's state: <c>uploaded</c> once complete.</param>
/// <param name="Size">The size in bytes.</param>
/// <param name="Digest">GitHub's digest, <c>sha256:&lt;hex&gt;</c>, or null.</param>
/// <param name="Url">Its <c>browser_download_url</c>.</param>
internal sealed record ReleaseAsset(string Name, string State, long Size, string? Digest, string Url);

/// <summary>A release, as <c>releases/latest</c> describes it (SPEC/03 §13.2).</summary>
/// <param name="Tag">Its tag.</param>
/// <param name="Notes">Its body (the release notes), or null.</param>
/// <param name="PublishedAt">When it was published, as GitHub writes it, or null.</param>
/// <param name="Assets">Its assets.</param>
internal sealed record ReleaseInfo(string Tag, string? Notes, string? PublishedAt, IReadOnlyList<ReleaseAsset> Assets);

/// <summary>
/// <c>skills.pending\&lt;version&gt;.release.json</c> (SPEC/03 §13.1, §13.3): the release a pending package came from (tag,
/// notes, asset) and the SHA-256 of its <c>package.json</c>, which the review shows and Install must name.
/// </summary>
/// <param name="Version">The package version.</param>
/// <param name="Release">The release.</param>
/// <param name="Asset">The asset that was downloaded.</param>
/// <param name="PackageSha256">The SHA-256 of the package's <c>package.json</c>.</param>
internal sealed record PendingRelease(string Version, ReleaseInfo Release, ReleaseAsset Asset, string PackageSha256)
{
    /// <summary>The file's schema.</summary>
    public const int Schema = 1;

    /// <summary>Reads the file.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The record.</returns>
    /// <exception cref="KnowledgePackageException">It cannot be read.</exception>
    public static PendingRelease Read(string path)
    {
        try
        {
            var json = JsonNode.Parse(File.ReadAllBytes(path)) as JsonObject ?? throw new JsonException("not an object");
            var asset = json["asset"] as JsonObject ?? throw new JsonException("'asset' is missing");
            var release = new ReleaseInfo(Required(json, "tag"), (string?)json["notes"], (string?)json["publishedAt"], []);
            var size = asset["size"] is JsonValue s && s.TryGetValue<long>(out var bytes) ? bytes : throw new JsonException("'asset.size' is missing");
            return new PendingRelease(
                Required(json, "version"),
                release,
                new ReleaseAsset(Required(asset, "name"), Required(asset, "state"), size, (string?)asset["digest"], Required(asset, "url")),
                Required(json, "packageSha256"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
        {
            throw new KnowledgePackageException($"{Path.GetFileName(path)} cannot be read ({ex.Message}).", ex);
        }
    }

    /// <summary>Writes the file atomically.</summary>
    /// <param name="path">The file.</param>
    public void Write(string path)
    {
        var json = new JsonObject
        {
            ["schema"] = Schema,
            ["version"] = Version,
            ["tag"] = Release.Tag,
            ["notes"] = Release.Notes,
            ["publishedAt"] = Release.PublishedAt,
            ["asset"] = new JsonObject { ["name"] = Asset.Name, ["state"] = Asset.State, ["size"] = Asset.Size, ["digest"] = Asset.Digest, ["url"] = Asset.Url },
            ["packageSha256"] = PackageSha256,
        };
        AtomicFile.Write(path, Encoding.UTF8.GetBytes(json.ToJsonString(Indented) + "\n"));
    }

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private static string Required(JsonObject json, string name) =>
        json[name] is JsonValue v && v.TryGetValue<string>(out var text) ? text : throw new JsonException($"'{name}' is missing");
}
