using System.Collections.Concurrent;

namespace SwAgent.Spikes;

/// <summary>
/// Which open documents belong to the harness: files under <see cref="SpikePaths.Root"/> (where every spike writes
/// its fixtures), files or fresh folders a caller claims (FixtureTool's <c>--out</c>), and untitled documents this
/// process made itself. Anything else open in the spike's instance is "foreign": possibly the user's own work, routed
/// there by an Explorer double-click. The harness never closes, saves or discards a foreign document, and never ends
/// an instance that has one open (SwSession.Stop asks the user instead).
/// </summary>
public static class OwnDocuments
{
    private static readonly ConcurrentDictionary<string, byte> Folders = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, byte> Files = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, byte> Untitled = new(StringComparer.OrdinalIgnoreCase);

    static OwnDocuments() => ClaimFolder(SpikePaths.Root);

    /// <summary>Claims a folder the harness created fresh (empty) for its own files.</summary>
    public static void ClaimFolder(string folder) => Folders[Normalise(folder) + "\\"] = 0;

    /// <summary>Claims one file the harness itself writes.</summary>
    public static void ClaimFile(string path) => Files[Normalise(path)] = 0;

    /// <summary>Claims an untitled document this process just made (NewDocument), by its title.</summary>
    public static void ClaimUntitled(string title) => Untitled[title] = 0;

    public static bool IsOwn(DocState doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (doc.Path.Length == 0) return Untitled.ContainsKey(doc.Title);
        string path = Normalise(doc.Path);
        return Files.ContainsKey(path) || Folders.Keys.Any(f => path.StartsWith(f, StringComparison.OrdinalIgnoreCase));
    }

    public static IReadOnlyList<DocState> Foreign(Snapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return snapshot.Documents.Where(d => !IsOwn(d)).ToList();
    }

    private static string Normalise(string path) => Path.GetFullPath(path).TrimEnd('\\', '/');
}
