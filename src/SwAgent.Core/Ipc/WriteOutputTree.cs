using System.Text.Json.Serialization;

namespace SwAgent.Core.Ipc;

/// <summary>An ordinary existing directory or file under the declared output root.</summary>
public sealed record WriteOutputEntry(string RelativePath, WriteFileIdentity Identity, bool IsDirectory,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? Length, DateTime LastWriteUtc,
    string? Sha256 = null);

/// <summary>The exact ordered output tree bound into write approval and checked again by the worker.</summary>
public static class WriteOutputTree
{
    internal static void RequireSelected(IReadOnlyList<WriteOutputEntry> entries, WriteFileIdentity root,
        string selected, WriteFileState? state)
    {
        Validate(entries, root);
        var entry = entries.SingleOrDefault(row => string.Equals(row.RelativePath, selected, StringComparison.OrdinalIgnoreCase));
        if (state is null ? entry is not null : entry is null || entry.IsDirectory || entry.Identity != state.Identity ||
            entry.Length != state.Length || !string.Equals(entry.Sha256, state.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The selected STEP state disagrees with the approved output tree.", nameof(entries));
    }

    /// <summary>Validates complete ordered identities, fingerprints and parents without following filesystem paths.</summary>
    public static void Validate(IReadOnlyList<WriteOutputEntry> entries, WriteFileIdentity root)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(root);
        var identities = new HashSet<WriteFileIdentity> { root };
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { string.Empty };
        var previous = string.Empty;
        foreach (var entry in entries)
        {
            if (entry is null || !IsRelativePath(entry.RelativePath) || !ClosedStepPlan.IsIdentity(entry.Identity) ||
                entry.LastWriteUtc == default || entry.LastWriteUtc.Kind != DateTimeKind.Utc ||
                entry.Identity.Volume != root.Volume || !identities.Add(entry.Identity) ||
                StringComparer.OrdinalIgnoreCase.Compare(previous, entry.RelativePath) >= 0)
                throw new ArgumentException("The approved tree contains an invalid, aliased or unordered entry.", nameof(entries));
            var split = entry.RelativePath.LastIndexOf('\\');
            if (!directories.Contains(split < 0 ? string.Empty : entry.RelativePath[..split]))
                throw new ArgumentException("An approved tree entry is missing its parent directory.", nameof(entries));
            if (entry.IsDirectory)
            {
                if (entry.Length is not null || entry.Sha256 is not null)
                    throw new ArgumentException("An approved directory must not have a file fingerprint.", nameof(entries));
                directories.Add(entry.RelativePath);
            }
            else if (entry.Length is not { } length || entry.Sha256 is not { } sha256 ||
                !ClosedStepPlan.IsFingerprint(new(entry.Identity, length, sha256)))
            {
                throw new ArgumentException("An approved file requires a verified fingerprint.", nameof(entries));
            }
            previous = entry.RelativePath;
        }
    }

    private static bool IsRelativePath(string? path) => !string.IsNullOrEmpty(path) &&
        path.Split('\\').All(segment => segment.Length is > 0 and <= 255 && segment[^1] is not (' ' or '.') &&
            !segment.Any(char.IsControl) && segment.IndexOfAny(['/', ':', '<', '>', '"', '|', '?', '*']) < 0);
}
