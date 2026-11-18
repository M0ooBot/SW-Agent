using System.Collections.Concurrent;

namespace SwAgent.Spikes;

/// <summary>
/// Which open documents belong to the harness: files under <see cref="SpikePaths.Root"/> (where every spike writes
/// its fixtures), fresh folders or files a caller claims (FixtureTool's <c>--out</c>), and untitled documents this
/// process made itself in one SolidWorks instance (claimed by that instance's PID, and forgotten when it stops, so a
/// "Part1" the user makes in a later instance is never mistaken for the spike's). Anything else open in the spike's
/// instance is "foreign": possibly the user's own work, routed there by an Explorer double-click. The harness never
/// closes, saves or discards a foreign document, and never ends an instance that has one open (SwSession.Stop asks
/// the user instead). A list of open documents that could not be read completely is treated the same way: unknown
/// counts as foreign.
/// </summary>
public static class OwnDocuments
{
    private static readonly ConcurrentDictionary<string, byte> Folders = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, byte> Files = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<(int Pid, string Title), byte> Untitled = new();

    static OwnDocuments() => ClaimFolder(SpikePaths.Root);

    /// <summary>Claims a folder the harness created fresh (empty) for its own files.</summary>
    public static void ClaimFolder(string folder) => Folders[Normalise(folder) + "\\"] = 0;

    /// <summary>Claims one file the harness itself writes.</summary>
    public static void ClaimFile(string path) => Files[Normalise(path)] = 0;

    /// <summary>Claims an untitled document this process just made (NewDocument) in instance <paramref name="pid"/>.</summary>
    public static void ClaimUntitled(int pid, string title) => Untitled[(pid, title.ToUpperInvariant())] = 0;

    /// <summary>Forgets the untitled-document claims for an instance that has stopped (SwSession.Stop does this).</summary>
    public static void ForgetInstance(int pid)
    {
        foreach (var key in Untitled.Keys.Where(k => k.Pid == pid)) Untitled.TryRemove(key, out _);
    }

    /// <summary>Whether a saved file is the harness's (under the spikes root, or claimed).</summary>
    public static bool IsOwnPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Length == 0) return false;
        string full = Normalise(path);
        return Files.ContainsKey(full) || Folders.Keys.Any(f => full.StartsWith(f, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Whether a document open in instance <paramref name="pid"/> is the harness's.</summary>
    public static bool IsOwnIn(DocState doc, int pid)
    {
        ArgumentNullException.ThrowIfNull(doc);
        return doc.Path.Length == 0 ? Untitled.ContainsKey((pid, doc.Title.ToUpperInvariant())) : IsOwnPath(doc.Path);
    }

    /// <summary>Whether a document is the harness's, without knowing the instance: an untitled one never is.</summary>
    public static bool IsOwn(DocState doc) => IsOwnIn(doc, pid: 0);

    /// <summary>The documents in <paramref name="snapshot"/> that are not the harness's, or null if the snapshot is
    /// not <see cref="Snapshot.Readable"/> (some open document may be missing from it).</summary>
    public static IReadOnlyList<DocState>? ForeignOrUnknown(Snapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return snapshot.Readable ? snapshot.Documents.Where(d => !IsOwnIn(d, snapshot.Pid)).ToList() : null;
    }

    /// <summary>The documents in a readable <paramref name="snapshot"/> that are not the harness's. Throws for an
    /// unreadable one, so that "unknown" can never pass for "none" (use <see cref="ForeignOrUnknown"/>).</summary>
    public static IReadOnlyList<DocState> Foreign(Snapshot snapshot) =>
        ForeignOrUnknown(snapshot) ?? throw new InvalidOperationException(
            "The open documents could not all be read, so whether any is foreign is unknown.");

    private static string Normalise(string path) => Path.GetFullPath(path).TrimEnd('\\', '/');
}
