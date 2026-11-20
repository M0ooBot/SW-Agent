using System.IO;

namespace SwAgent.Bridge.Knowledge;

internal sealed record ReviewSource(string Code, string Metadata, string Folder, bool CodeTruncated, bool MetadataTruncated)
{
    public bool Truncated => CodeTruncated || MetadataTruncated;
}

internal sealed record ReviewScript(string Id, ScriptChangeKind Change, string Effects, bool Irreversible, string Status,
    ReviewSource Source, ReviewSource? Previous);

internal sealed record KnowledgeReview(string Version, string PackageHash, string? InstalledVersion, string? PublishedAt,
    string Notes, IReadOnlyList<ReviewScript> Scripts)
{
    private const int SourceLimit = 64 * 1024;
    private const int ReviewSourceLimit = 1024 * 1024;

    public static KnowledgeReview Read(KnowledgePackage? installed, KnowledgePackage pending, PendingRelease release)
    {
        var before = (installed?.Scripts ?? []).ToDictionary(script => script.Id, StringComparer.Ordinal);
        var after = pending.Scripts.ToDictionary(script => script.Id, StringComparer.Ordinal);
        var scripts = new List<ReviewScript>();
        var remaining = ReviewSourceLimit;
        foreach (var change in ScriptChange.Between(installed, pending))
        {
            var removed = change.Kind == ScriptChangeKind.Removed;
            var metadata = removed ? before[change.Id] : after[change.Id];
            var source = removed ? installed! : pending;
            var compare = change.Kind == ScriptChangeKind.Changed ? installed : null;
            scripts.Add(new ReviewScript(change.Id, change.Kind, metadata.Effects, metadata.Irreversible, metadata.Status,
                ReadSource(source, change.Id, ref remaining), compare is null ? null : ReadSource(compare, change.Id, ref remaining)));
        }
        return new KnowledgeReview(release.Version, release.PackageSha256, installed?.Version, release.Release.PublishedAt,
            release.Release.Notes ?? string.Empty, scripts);
    }

    private static ReviewSource ReadSource(KnowledgePackage package, string id, ref int remaining)
    {
        var directory = Path.Combine(package.Root, "scripts", id);
        var metadata = ReadPreview(Path.Combine(directory, "script.json"), ref remaining);
        var code = ReadPreview(Path.Combine(directory, "script.csx"), ref remaining);
        return new ReviewSource(code.Text, metadata.Text, directory, code.Truncated, metadata.Truncated);
    }

    private static (string Text, bool Truncated) ReadPreview(string path, ref int remaining)
    {
        if (remaining == 0)
            return (string.Empty, true);
        using var reader = File.OpenText(path);
        var buffer = new char[Math.Min(remaining, SourceLimit)];
        var count = reader.ReadBlock(buffer, 0, buffer.Length);
        remaining -= count;
        return (new string(buffer, 0, count), reader.Peek() >= 0);
    }
}
