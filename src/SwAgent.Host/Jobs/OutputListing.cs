using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;

namespace SwAgent.Host.Jobs;

/// <summary>
/// The output folder of an unrestricted snippet before and after it ran (SPEC/11 §7.4, floor.overwrite-undeclared): every file
/// below it with its length, write time and, up to a size cap, its hash. A file that changed or went away was replaced without
/// being declared; its earlier content is in the disk copy taken before the act.
/// </summary>
internal static class OutputListing
{
    /// <summary>A listing.</summary>
    internal sealed record Snapshot(string Folder, UnrestrictedOutputFile[] Files, bool Truncated);

    /// <summary>One file that changed, with the copy of its earlier content when one was taken.</summary>
    internal sealed record Changed(string Path, string? DiskCopy);

    /// <summary>What changed in the output folder.</summary>
    internal sealed record Changes(string? Folder, Changed[] Replaced, Changed[] Removed, string[] Added, bool Truncated)
    {
        internal static Changes None { get; } = new(null, [], [], [], false);

        internal JsonObject ToJson() => new()
        {
            ["folder"] = Folder,
            ["replaced"] = new JsonArray([.. Replaced.Select(Row)]),
            ["removed"] = new JsonArray([.. Removed.Select(Row)]),
            ["added"] = new JsonArray([.. Added.Select(path => (JsonNode?)path)]),
            ["truncated"] = Truncated,
        };

        private static JsonNode Row(Changed file) => new JsonObject { ["path"] = file.Path, ["diskCopy"] = file.DiskCopy };
    }

    /// <summary>Lists the folder, or returns null without one. A folder that cannot be read lists as empty.</summary>
    internal static Snapshot? Read(string? folder, CancellationToken cancel)
    {
        if (folder is null)
            return null;
        var files = new List<UnrestrictedOutputFile>();
        var truncated = false;
        try
        {
            foreach (var path in Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
            {
                cancel.ThrowIfCancellationRequested();
                if (files.Count == UnrestrictedCopies.OutputListLimit)
                {
                    truncated = true;
                    break;
                }
                if (Describe(folder, path) is { } file)
                    files.Add(file);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            truncated = true;
        }
        return new(folder, [.. files], truncated);
    }

    private static UnrestrictedOutputFile? Describe(string folder, string path)
    {
        try
        {
            var info = new FileInfo(path);
            string? hash = null;
            if (info.Length <= UnrestrictedCopies.OutputHashLimitBytes)
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                hash = Convert.ToHexStringLower(SHA256.HashData(stream));
            }
            return new(Path.GetRelativePath(folder, path), info.Length, info.LastWriteTimeUtc, hash);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Compares the listing in the copy manifest with the folder now.</summary>
    internal static Changes Compare(UnrestrictedCopies copies, Snapshot? after)
    {
        if (copies.Output is not { } before || after is null)
            return Changes.None;
        var now = after.Files.ToDictionary(file => file.RelativePath, PathIdentity.Comparer);
        var copied = copies.Disk.Where(copy => copy.Output).ToDictionary(copy => copy.Source, copy => copy.Copy, PathIdentity.Comparer);
        var replaced = new List<Changed>();
        var removed = new List<Changed>();
        foreach (var file in before)
        {
            var path = Path.Combine(after.Folder, file.RelativePath);
            if (!now.TryGetValue(file.RelativePath, out var current))
            {
                // A listing cut short says nothing about the files it left out.
                if (!after.Truncated)
                    removed.Add(new(path, copied.GetValueOrDefault(path)));
                continue;
            }
            if (current.Length != file.Length || current.LastWriteUtc != file.LastWriteUtc ||
                (current.Sha256 is not null && file.Sha256 is not null && current.Sha256 != file.Sha256))
                replaced.Add(new(path, copied.GetValueOrDefault(path)));
        }
        var known = before.Select(file => file.RelativePath).ToHashSet(PathIdentity.Comparer);
        var added = after.Files.Where(file => !known.Contains(file.RelativePath)).Select(file => Path.Combine(after.Folder, file.RelativePath)).ToArray();
        return new(after.Folder, [.. replaced], [.. removed], added, copies.OutputTruncated || after.Truncated);
    }

    internal static string Describe(Changes changes) => string.Create(CultureInfo.InvariantCulture,
        $"{changes.Replaced.Length} replaced, {changes.Removed.Length} removed, {changes.Added.Length} added");
}
