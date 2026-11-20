using System.IO;

namespace SwAgent.Bridge.Knowledge;

internal sealed record ReviewScript(string Id, ScriptChangeKind Change, string Effects, bool Irreversible, string Status,
    string Code, string Metadata, string? PreviousCode, string? PreviousMetadata);

internal sealed record KnowledgeReview(string Version, string PackageHash, string? InstalledVersion, string? PublishedAt,
    string Notes, IReadOnlyList<ReviewScript> Scripts)
{
    public static KnowledgeReview Read(KnowledgePackage? installed, KnowledgePackage pending, PendingRelease release)
    {
        var before = (installed?.Scripts ?? []).ToDictionary(script => script.Id, StringComparer.Ordinal);
        var after = pending.Scripts.ToDictionary(script => script.Id, StringComparer.Ordinal);
        var scripts = new List<ReviewScript>();
        foreach (var change in ScriptChange.Between(installed, pending))
        {
            var removed = change.Kind == ScriptChangeKind.Removed;
            var metadata = removed ? before[change.Id] : after[change.Id];
            var source = removed ? installed! : pending;
            var compare = change.Kind == ScriptChangeKind.Changed ? installed : null;
            scripts.Add(new ReviewScript(change.Id, change.Kind, metadata.Effects, metadata.Irreversible, metadata.Status,
                ReadScript(source, change.Id, "script.csx"), ReadScript(source, change.Id, "script.json"),
                compare is null ? null : ReadScript(compare, change.Id, "script.csx"),
                compare is null ? null : ReadScript(compare, change.Id, "script.json")));
        }
        return new KnowledgeReview(release.Version, release.PackageSha256, installed?.Version, release.Release.PublishedAt,
            release.Release.Notes ?? string.Empty, scripts);
    }

    private static string ReadScript(KnowledgePackage package, string id, string file) =>
        File.ReadAllText(Path.Combine(package.Root, "scripts", id, file));
}
