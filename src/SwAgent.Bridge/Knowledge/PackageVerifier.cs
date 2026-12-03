using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using SwAgent.Core;

namespace SwAgent.Bridge.Knowledge;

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

/// <summary>A package extracted and verified into <c>skills.staging\&lt;version&gt;\</c>, its index built.</summary>
/// <param name="Folder">The extracted package.</param>
/// <param name="Package">It, loaded.</param>
internal sealed record VerifiedPackage(string Folder, KnowledgePackage Package);

/// <summary>How a script differs between two packages (SPEC/03 §13.3, §14).</summary>
internal enum ScriptChangeKind
{
    /// <summary>Only in the new package.</summary>
    Added,

    /// <summary>In both, with another hash.</summary>
    Changed,

    /// <summary>Only in the installed package.</summary>
    Removed,
}

/// <summary>One script that differs.</summary>
/// <param name="Id">The script id.</param>
/// <param name="Kind">How.</param>
internal sealed record ScriptChange(string Id, ScriptChangeKind Kind)
{
    /// <summary>
    /// The scripts that differ between the installed package and a new one, by id and the hash <c>package.json</c>
    /// lists (SPEC/03 §13.3): none means the new package installs at once; any means it waits for review.
    /// </summary>
    /// <param name="installed">The current package, or null (every script is then added).</param>
    /// <param name="next">The new package.</param>
    /// <returns>The changes, by id.</returns>
    public static IReadOnlyList<ScriptChange> Between(KnowledgePackage? installed, KnowledgePackage next)
    {
        ArgumentNullException.ThrowIfNull(next);
        var before = (installed?.Scripts ?? []).ToDictionary(s => s.Id, s => s.Sha256, StringComparer.Ordinal);
        var after = next.Scripts.ToDictionary(s => s.Id, s => s.Sha256, StringComparer.Ordinal);
        var changes = new List<ScriptChange>();
        foreach (var id in before.Keys.Union(after.Keys).Order(StringComparer.Ordinal))
        {
            var (had, has) = (before.TryGetValue(id, out var old), after.TryGetValue(id, out var now));
            if (had && has && !string.Equals(old, now, StringComparison.Ordinal))
                changes.Add(new ScriptChange(id, ScriptChangeKind.Changed));
            else if (!had)
                changes.Add(new ScriptChange(id, ScriptChangeKind.Added));
            else if (!has)
                changes.Add(new ScriptChange(id, ScriptChangeKind.Removed));
        }
        return changes;
    }
}

/// <summary>
/// SPEC/03 §13.3 steps 3–6 on a downloaded (or local) release zip, and steps 4–6 again on a pending package before it is
/// installed (§13.4). A content problem throws <see cref="KnowledgeRefusedException"/>; a file-system problem throws
/// <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> (transient). On failure the caller deletes
/// what was extracted.
/// </summary>
internal static class PackageVerifier
{
    private const string PackageJson = "package.json";

    /// <summary>The skill folders every package carries (SPEC/03 §8.1).</summary>
    public static readonly IReadOnlyList<string> RequiredSkills = [KnowledgePackage.SkillFolder, "skills/sw-macro-contribute"];
    private const int SymbolicLink = 0xA000; // S_IFLNK
    private const int FileTypeMask = 0xF000; // S_IFMT

    /// <summary>Steps 3–6: extracts the zip into <c>skills.staging\&lt;version&gt;\</c> and checks it.</summary>
    /// <param name="dataRoot">The data root (its staging folder and index folder).</param>
    /// <param name="zipPath">The zip, its size and digest already checked (step 2) when it came from a release.</param>
    /// <param name="tagVersion">The version the release's tag names; null for a local zip, whose own <c>package.json</c> version is used.</param>
    /// <param name="kit">The running Kit version.</param>
    /// <param name="limits">The limits.</param>
    /// <param name="expectedZipSha256">The release or pin digest, when supplied by a trusted source.</param>
    /// <returns>The verified package.</returns>
    public static VerifiedPackage Verify(DataRoot dataRoot, string zipPath, SemanticVersion? tagVersion, SemanticVersion kit, VerifierLimits limits, string? expectedZipSha256 = null)
    {
        ArgumentNullException.ThrowIfNull(dataRoot);
        ArgumentNullException.ThrowIfNull(kit);
        ArgumentNullException.ThrowIfNull(limits);
        using var zipFile = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (zipFile.Length > limits.MaxAssetBytes)
            throw new KnowledgeRefusedException($"the zip is {zipFile.Length} bytes, more than {limits.MaxAssetBytes}");
        if (expectedZipSha256 is not null)
        {
            var actual = Convert.ToHexStringLower(SHA256.HashData(zipFile));
            if (actual != expectedZipSha256)
                throw new KnowledgeRefusedException("the zip no longer matches the verified download digest");
            zipFile.Position = 0;
        }
        ZipArchive zip;
        try
        {
            zip = new ZipArchive(zipFile, ZipArchiveMode.Read, leaveOpen: true);
        }
        catch (InvalidDataException ex)
        {
            throw new KnowledgeRefusedException($"the download is not a zip file ({ex.Message})", ex);
        }
        string folder;
        SemanticVersion version;
        string manifestSha256;
        using (zip)
        {
            try
            {
                if (zip.Entries.Count > limits.MaxEntries)
                    throw new KnowledgeRefusedException($"the zip has {zip.Entries.Count} entries, more than {limits.MaxEntries}");
                var manifest = ManifestInZip(zip, limits);
                manifestSha256 = Sha256(manifest);
                version = tagVersion ?? ReadVersion(manifest);
                folder = Path.Combine(dataRoot.SkillsStagingDir, version.Text);
                if (Directory.Exists(folder))
                    Directory.Delete(folder, recursive: true);
                Extract(zip, folder, limits);
            }
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or KnowledgePackageException)
            {
                throw new KnowledgeRefusedException($"the zip cannot be read ({ex.Message})", ex);
            }
        }
        return new VerifiedPackage(folder, CheckFolder(dataRoot, folder, version, kit, manifestSha256, limits));
    }

    /// <summary>
    /// Steps 4–6 on an extracted package folder (after <see cref="Verify"/>'s extraction, or a pending package before
    /// it is installed, SPEC/03 §13.4: every file's hash checked again).
    /// </summary>
    /// <param name="dataRoot">The data root (its index folder).</param>
    /// <param name="folder">The package folder.</param>
    /// <param name="version">The version it must be.</param>
    /// <param name="kit">The running Kit version.</param>
    /// <param name="expectedPackageSha256">The SHA-256 its <c>package.json</c> must have.</param>
    /// <param name="limits">The package limits.</param>
    /// <returns>The package, loaded, its index built.</returns>
    public static KnowledgePackage CheckFolder(DataRoot dataRoot, string folder, SemanticVersion version, SemanticVersion kit, string expectedPackageSha256, VerifierLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(dataRoot);
        limits ??= VerifierLimits.Default;
        var packageBytes = ReadPackageJson(folder, limits.MaxExtractedBytes);
        var sha256 = Sha256(packageBytes);
        if (!string.Equals(sha256, expectedPackageSha256, StringComparison.Ordinal))
            throw new KnowledgeRefusedException("package.json is not the one expected");
        var packageJson = CheckPackageJson(packageBytes, version, kit);
        CheckFiles(folder, packageJson, limits, packageBytes.Length);
        return LoadAndIndex(dataRoot, folder, version, limits, sha256);
    }

    /// <summary>Whether a package's <c>minKit</c> is newer than the Kit (SPEC/03 §13.3 step 4, §13.4's unusable current).</summary>
    /// <param name="minKit">The package's <c>minKit</c>.</param>
    /// <param name="kit">The running Kit.</param>
    /// <returns>The refusal text, or null when the Kit is new enough.</returns>
    public static string? KitProblem(string minKit, SemanticVersion kit)
    {
        ArgumentNullException.ThrowIfNull(kit);
        if (!SemanticVersion.TryParse(minKit, out var needed))
            return $"package.json: 'minKit' '{minKit}' is not a SemVer version";
        return needed!.IsNewerThan(kit) ? $"needs SW-Agent with Kit {needed.Text} or later" : null;
    }

    /// <summary>The SHA-256 of bytes, 64 lower-case hex digits.</summary>
    /// <param name="bytes">The bytes.</param>
    /// <returns>The hash.</returns>
    public static string Sha256(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>The SHA-256 of a file, 64 lower-case hex digits.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The hash.</returns>
    public static string Sha256File(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    internal static string ManifestHash(string path) => Sha256(KnowledgeFiles.Read(path, KnowledgeFiles.MaxJsonBytes));

    // The receipt comes from the archive before any path on the staging filesystem is trusted.
    private static byte[] ManifestInZip(ZipArchive zip, VerifierLimits limits)
    {
        var matches = zip.Entries.Where(e => string.Equals(e.FullName, PackageJson, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length > 1)
            throw new KnowledgeRefusedException("the zip has two entries named 'package.json' (ignoring case)");
        if (matches.Length != 1 || matches[0].FullName != PackageJson)
            throw new KnowledgeRefusedException("the zip has no package.json at its root");
        var entry = matches[0];
        using var stream = entry.Open();
        return KnowledgeFiles.Read(stream, entry.Length, Math.Min(KnowledgeFiles.MaxJsonBytes, limits.MaxExtractedBytes), PackageJson);
    }

    private static SemanticVersion ReadVersion(byte[] manifest)
    {
        var version = Text(ParseObject(manifest), "version");
        return SemanticVersion.TryParse(version, out var parsed) ? parsed! : throw new KnowledgeRefusedException($"package.json: 'version' '{version}' is not a SemVer version");
    }

    // Step 3: one entry at a time, counting the bytes actually written.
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
                throw new KnowledgeRefusedException($"the zip entry '{name}' breaks the path rule: {problem}");
            if (!names.Add(name))
                throw new KnowledgeRefusedException($"the zip has two entries named '{name}' (ignoring case)");
            if ((int)(((uint)entry.ExternalAttributes >> 16) & FileTypeMask) == SymbolicLink)
                throw new KnowledgeRefusedException($"the zip entry '{name}' is a symbolic link");
            files.Add(entry);
        }
        // A file named as another's folder ("a" and "a/b") could not be written: the content is wrong.
        var folders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folderPath in files.SelectMany(f => Parents(f.FullName)))
        {
            if (!folders.TryAdd(folderPath, folderPath) && folders[folderPath] != folderPath)
                throw new KnowledgeRefusedException($"the zip names the folder '{folders[folderPath]}' as '{folderPath}' too");
        }
        if (files.FirstOrDefault(f => folders.ContainsKey(f.FullName)) is { } clash)
            throw new KnowledgeRefusedException($"the zip entry '{clash.FullName}' is a file and a folder");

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
                        throw new KnowledgeRefusedException($"the zip extracts to more than {limits.MaxExtractedBytes >> 20} MiB");
                    output.Write(buffer, 0, read);
                }
            }
            catch (InvalidDataException ex)
            {
                throw new KnowledgeRefusedException($"the zip entry '{entry.FullName}' cannot be read ({ex.Message})", ex);
            }
        }
    }

    private static IEnumerable<string> Parents(string path)
    {
        for (var slash = path.IndexOf('/', StringComparison.Ordinal); slash >= 0; slash = path.IndexOf('/', slash + 1))
            yield return path[..slash];
    }

    private static byte[] ReadPackageJson(string folder, long packageLimit)
    {
        var path = Path.Combine(folder, PackageJson);
        try
        {
            return KnowledgeFiles.Read(path, Math.Min(KnowledgeFiles.MaxJsonBytes, packageLimit));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new KnowledgeRefusedException("the package has no package.json", ex);
        }
        catch (KnowledgePackageException ex)
        {
            throw new KnowledgeRefusedException(ex.Message, ex);
        }
    }

    // Step 4: schema 2, the version the tag names, a minKit the running Kit satisfies.
    private static JsonObject CheckPackageJson(byte[] bytes, SemanticVersion version, SemanticVersion kit)
    {
        var json = ParseObject(bytes);
        if (json["schema"] is not JsonValue schema || !schema.TryGetValue<int>(out var number))
            throw new KnowledgeRefusedException("package.json: 'schema' must be an integer");
        if (number != KnowledgePackage.SupportedSchema)
            throw new KnowledgeRefusedException($"package.json: schema {number} is not supported; this bridge reads schema {KnowledgePackage.SupportedSchema}");
        var written = Text(json, "version");
        if (!string.Equals(written, version.Text, StringComparison.Ordinal))
            throw new KnowledgeRefusedException($"package.json: 'version' is '{written}', not {version.Text} as the release says");
        if (KitProblem(Text(json, "minKit"), kit) is { } problem)
            throw new KnowledgeRefusedException(problem);
        return json;
    }

    // Step 5: exactly the files package.json lists, each of its size and hash; its scripts as the folders and their script.json say.
    private static void CheckFiles(string folder, JsonObject packageJson, VerifierLimits limits, int manifestLength)
    {
        if (packageJson["files"] is not JsonArray files)
            throw new KnowledgeRefusedException("package.json: 'files' must be an array");
        if (files.Count >= limits.MaxEntries)
            throw new KnowledgeRefusedException($"package.json lists too many files (limit {limits.MaxEntries} entries)");
        var remaining = limits.MaxExtractedBytes - manifestLength;
        var listed = new Dictionary<string, (string Sha256, long Size)>(StringComparer.Ordinal);
        foreach (var item in files)
        {
            if (item is not JsonObject file)
                throw new KnowledgeRefusedException("package.json: 'files' must hold objects");
            var path = Text(file, "path");
            if (path == PackageJson || PackagePath.Problem(path) is not null)
                throw new KnowledgeRefusedException($"package.json: 'files' lists '{path}', which breaks the path rule");
            var size = file["size"] is JsonValue s && s.TryGetValue<long>(out var bytes) && bytes >= 0
                ? bytes
                : throw new KnowledgeRefusedException($"package.json: the size of '{path}' must be a non-negative integer");
            if (size > remaining)
                throw new KnowledgeRefusedException($"the package exceeds the {limits.MaxExtractedBytes}-byte extracted size limit");
            remaining -= size;
            if (!listed.TryAdd(path, (Text(file, "sha256"), size)))
                throw new KnowledgeRefusedException($"package.json: 'files' lists '{path}' twice");
        }

        var extracted = ExtractedFiles(folder, limits.MaxEntries);
        extracted.Remove(PackageJson);
        if (extracted.Where(p => !listed.ContainsKey(p)).Order(StringComparer.Ordinal).FirstOrDefault() is { } unlisted)
            throw new KnowledgeRefusedException($"'{unlisted}' is in the package but not in package.json's files");
        if (listed.Keys.Where(p => !extracted.Contains(p)).Order(StringComparer.Ordinal).FirstOrDefault() is { } missing)
            throw new KnowledgeRefusedException($"'{missing}' is listed in package.json but not in the package");
        // The plugin copies both skill folders (SPEC/03 §8.1, §15): a package without either is not one.
        foreach (var skill in RequiredSkills)
        {
            if (!listed.ContainsKey(skill + "/SKILL.md"))
                throw new KnowledgeRefusedException($"the package has no {skill}/ (its SKILL.md is missing)");
        }
        foreach (var (path, (sha256, size)) in listed.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            var full = Path.Combine(folder, path.Replace('/', Path.DirectorySeparatorChar));
            using var stream = OpenVerifiedSize(full, path, size);
            if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(stream)), sha256, StringComparison.Ordinal))
                throw new KnowledgeRefusedException($"'{path}' does not have the SHA-256 package.json lists");
        }
        CheckScripts(folder, packageJson, listed);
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
                    throw new KnowledgeRefusedException("the package folder has too many entries");
                var attributes = File.GetAttributes(path);
                var relative = Path.GetRelativePath(folder, path).Replace(Path.DirectorySeparatorChar, '/');
                if (attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new KnowledgeRefusedException($"'{relative}' is a redirect within the package");
                if (attributes.HasFlag(FileAttributes.Directory))
                {
                    if (directory.Depth >= PackagePath.MaxSegments)
                        throw new KnowledgeRefusedException($"'{relative}' is nested too deeply");
                    directories.Push((path, directory.Depth + 1));
                }
                else if (files.Add(relative) && files.Count > maxEntries)
                    throw new KnowledgeRefusedException($"the package folder has more than {maxEntries} files");
            }
        }
        return files;
    }

    private static FileStream OpenVerifiedSize(string fullPath, string relative, long expected)
    {
        var stream = File.OpenRead(fullPath);
        try
        {
            if (stream.Length != expected)
                throw new KnowledgeRefusedException($"'{relative}' is not the size package.json lists");
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    // R12-17: the scripts package.json lists are exactly the scripts/ folders, with their hashes, and say what their script.json says.
    private static void CheckScripts(string folder, JsonObject packageJson, Dictionary<string, (string Sha256, long Size)> files)
    {
        if (packageJson["scripts"] is not JsonArray scripts)
            throw new KnowledgeRefusedException("package.json: 'scripts' must be an array");
        var folders = files.Keys.Where(p => p.StartsWith("scripts/", StringComparison.Ordinal))
            .Select(p => p.Split('/'))
            .Where(s => s.Length >= 3)
            .Select(s => s[1])
            .ToHashSet(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var buffer = new byte[1 << 16];
        foreach (var item in scripts)
        {
            if (item is not JsonObject script)
                throw new KnowledgeRefusedException("package.json: 'scripts' must hold objects");
            var id = Text(script, "id");
            if (!ids.Add(id))
                throw new KnowledgeRefusedException($"package.json: 'scripts' lists '{id}' twice");
            if (!folders.Contains(id))
                throw new KnowledgeRefusedException($"package.json: 'scripts' lists '{id}', which has no scripts/{id}/ folder");
            var jsonPath = $"scripts/{id}/script.json";
            var csxPath = $"scripts/{id}/script.csx";
            if (!files.TryGetValue(jsonPath, out var metadata) || !files.TryGetValue(csxPath, out var source))
                throw new KnowledgeRefusedException($"scripts/{id}/ must hold script.json and script.csx");
            using var metaStream = OpenVerifiedSize(Path.Combine(folder, jsonPath), jsonPath, metadata.Size);
            using var codeStream = OpenVerifiedSize(Path.Combine(folder, csxPath), csxPath, source.Size);
            byte[] jsonBytes;
            try
            {
                jsonBytes = KnowledgeFiles.Read(metaStream, metadata.Size, KnowledgeFiles.MaxJsonBytes, jsonPath);
            }
            catch (KnowledgePackageException ex)
            {
                throw new KnowledgeRefusedException(ex.Message, ex);
            }
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(jsonBytes);
            for (int read; (read = codeStream.Read(buffer)) != 0;)
                hash.AppendData(buffer.AsSpan(0, read));
            if (!string.Equals(Convert.ToHexStringLower(hash.GetHashAndReset()), Text(script, "sha256"), StringComparison.Ordinal))
                throw new KnowledgeRefusedException($"package.json: the hash of script '{id}' is not that of its script.json and script.csx");
            var own = ParseObject(jsonBytes, $"scripts/{id}/script.json");
            foreach (var key in new[] { "effects", "irreversible", "status" })
            {
                if (!JsonNode.DeepEquals(script[key], own[key]))
                    throw new KnowledgeRefusedException($"package.json: script '{id}' says {key} {script[key]?.ToJsonString() ?? "null"}, its script.json {own[key]?.ToJsonString() ?? "null"}");
            }
        }
        if (folders.Where(f => !ids.Contains(f)).Order(StringComparer.Ordinal).FirstOrDefault() is { } unlistedScript)
            throw new KnowledgeRefusedException($"scripts/{unlistedScript}/ is not in package.json's scripts");
    }

    // Step 6: the reader loads it and its index builds (A§9's temporary-file rule, inside KnowledgeIndex).
    private static KnowledgePackage LoadAndIndex(DataRoot dataRoot, string folder, SemanticVersion version, VerifierLimits limits, string manifestSha256)
    {
        try
        {
            var package = KnowledgePackage.Load(folder, limits);
            if (package.PackageJsonSha256 != manifestSha256)
                throw new KnowledgeRefusedException("package.json changed during verification");
            if (!string.Equals(package.Version, version.Text, StringComparison.Ordinal))
                throw new KnowledgeRefusedException($"package.json: 'version' is '{package.Version}', not {version.Text}");
            using (KnowledgeIndex.OpenOrBuild(KnowledgeIndex.PathFor(dataRoot, package), package))
            {
            }
            return package;
        }
        catch (KnowledgePackageException ex)
        {
            throw new KnowledgeRefusedException(ex.Message, ex);
        }
        catch (SqliteException ex)
        {
            throw new IOException($"the search index could not be built ({ex.Message})", ex);
        }
    }

    private static JsonObject ParseObject(byte[] bytes, string where = PackageJson)
    {
        if (!System.Text.Unicode.Utf8.IsValid(bytes) || bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
            throw new KnowledgeRefusedException($"{where} is not UTF-8 without a byte-order mark");
        try
        {
            return JsonNode.Parse(bytes) as JsonObject ?? throw new KnowledgeRefusedException($"{where} is not a JSON object");
        }
        catch (JsonException ex)
        {
            throw new KnowledgeRefusedException($"{where} is not valid JSON ({ex.Message})", ex);
        }
    }

    private static string Text(JsonObject json, string name) =>
        json[name] is JsonValue v && v.TryGetValue<string>(out var text) && text.Length > 0
            ? text
            : throw new KnowledgeRefusedException($"package.json: '{name}' must be a non-empty string");
}
