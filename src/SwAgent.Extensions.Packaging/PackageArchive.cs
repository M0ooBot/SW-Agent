using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace SwAgent.Extensions.Packaging;

/// <summary>The verifier's limits (SPEC/03 §13.2, §13.3); tests make them small.</summary>
/// <param name="MaxAssetBytes">The largest release asset (64 MiB).</param>
/// <param name="MaxEntries">The most zip entries (20,000).</param>
/// <param name="MaxExtractedBytes">The most bytes written by an extraction (256 MiB).</param>
internal sealed record VerifierLimits(long MaxAssetBytes, int MaxEntries, long MaxExtractedBytes)
{
    /// <summary>SPEC/03's limits.</summary>
    public static readonly VerifierLimits Default = new(64L << 20, 20_000, 256L << 20);
}

/// <summary>
/// SPEC/03 §8.2's path rule for every file of a package, which the database's <c>validate</c> and <c>build_package</c>
/// enforce too, so no release can be built that the bridge refuses: segments of <c>[A-Za-z0-9_-][A-Za-z0-9._-]*</c>, none
/// ending in <c>.</c> nor a Windows device name, at most 150 characters and 12 segments.
/// </summary>
internal static partial class PackagePath
{
    /// <summary>The longest path.</summary>
    public const int MaxLength = 150;

    /// <summary>The most segments.</summary>
    public const int MaxSegments = 12;

    private static readonly HashSet<string> DeviceNames = new(
        ["CON", "PRN", "AUX", "NUL", .. Enumerable.Range(0, 10).SelectMany(i => new[] { $"COM{i}", $"LPT{i}" })],
        StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"\A[A-Za-z0-9_-][A-Za-z0-9._-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex Segment();

    /// <summary>Why a path breaks the rule, or null when it follows it.</summary>
    /// <param name="path">A package path, with <c>/</c>.</param>
    /// <returns>The problem, or null.</returns>
    public static string? Problem(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Length > MaxLength)
            return $"longer than {MaxLength} characters";
        var segments = path.Split('/');
        if (segments.Length > MaxSegments)
            return $"more than {MaxSegments} segments";
        foreach (var segment in segments)
        {
            if (!Segment().IsMatch(segment))
                return $"the segment '{segment}' is not letters, digits, '.', '_' and '-' (not starting with '.')";
            if (segment.EndsWith('.'))
                return $"the segment '{segment}' ends in '.'";
            if (DeviceNames.Contains(segment.Split('.')[0]))
                return $"the segment '{segment}' is a Windows device name";
        }
        return null;
    }
}

internal sealed class PackageContentException(string message, Exception? inner = null) : Exception(message, inner);

internal static class PackageArchive
{
    private const int SymbolicLink = 0xA000; // S_IFLNK
    private const int FileTypeMask = 0xF000; // S_IFMT

    /// <summary>The SHA-256 of a file, 64 lower-case hex digits.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The hash.</returns>
    public static string Sha256File(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    // Count the actual decompressed bytes, independent of the ZIP metadata.
    internal static void Extract(ZipArchive zip, string folder, VerifierLimits limits)
    {
        var entries = zip.Entries;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<ZipArchiveEntry>();
        foreach (var entry in entries)
        {
            var name = entry.FullName;
            if (name.EndsWith('/'))
                continue; // a directory entry: ignored
            if (PackagePath.Problem(name) is { } problem)
                throw new PackageContentException($"the zip entry '{name}' breaks the path rule: {problem}");
            if (!names.Add(name))
                throw new PackageContentException($"the zip has two entries named '{name}' (ignoring case)");
            if ((int)(((uint)entry.ExternalAttributes >> 16) & FileTypeMask) == SymbolicLink)
                throw new PackageContentException($"the zip entry '{name}' is a symbolic link");
            files.Add(entry);
        }
        // A file named as another's folder ("a" and "a/b") could not be written: the content is wrong.
        var folders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folderPath in files.SelectMany(f => Parents(f.FullName)))
        {
            if (!folders.TryAdd(folderPath, folderPath) && folders[folderPath] != folderPath)
                throw new PackageContentException($"the zip names the folder '{folders[folderPath]}' as '{folderPath}' too");
        }
        if (files.FirstOrDefault(f => folders.ContainsKey(f.FullName)) is { } clash)
            throw new PackageContentException($"the zip entry '{clash.FullName}' is a file and a folder");

        Directory.CreateDirectory(folder);
        long written = 0;
        var buffer = new byte[1 << 16];
        foreach (var entry in files)
        {
            var target = Path.Combine(folder, entry.FullName.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            try
            {
                using var source = entry.Open();
                using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                int read;
                while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    written += read;
                    if (written > limits.MaxExtractedBytes)
                        throw new PackageContentException($"the zip extracts to more than {limits.MaxExtractedBytes >> 20} MiB");
                    output.Write(buffer, 0, read);
                }
            }
            catch (InvalidDataException ex)
            {
                throw new PackageContentException($"the zip entry '{entry.FullName}' cannot be read ({ex.Message})", ex);
            }
        }
    }

    private static IEnumerable<string> Parents(string path)
    {
        for (var slash = path.IndexOf('/', StringComparison.Ordinal); slash >= 0; slash = path.IndexOf('/', slash + 1))
            yield return path[..slash];
    }

    internal static HashSet<string> ExtractedFiles(string folder, int maxEntries)
    {
        var files = new HashSet<string>(StringComparer.Ordinal);
        var directories = new Stack<(string Path, int Depth)>();
        directories.Push((folder, 0));
        long remaining = (long)maxEntries * PackagePath.MaxSegments;
        while (directories.TryPop(out var directory))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(directory.Path))
            {
                if (--remaining < 0)
                    throw new PackageContentException("the package folder has too many entries");
                var attributes = File.GetAttributes(path);
                var relative = Path.GetRelativePath(folder, path).Replace(Path.DirectorySeparatorChar, '/');
                if (attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new PackageContentException($"'{relative}' is a redirect within the package");
                if (attributes.HasFlag(FileAttributes.Directory))
                {
                    if (directory.Depth >= PackagePath.MaxSegments)
                        throw new PackageContentException($"'{relative}' is nested too deeply");
                    directories.Push((path, directory.Depth + 1));
                }
                else if (files.Add(relative) && files.Count > maxEntries)
                    throw new PackageContentException($"the package folder has more than {maxEntries} files");
            }
        }
        return files;
    }

}
