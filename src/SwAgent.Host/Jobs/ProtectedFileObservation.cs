using SwAgent.Core.Safety;
using SwAgent.Host.Documents;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>
/// Disk observation of the files a write must leave alone, with the relaxed path of SPEC/11 §6.7 item 1
/// (<see cref="Core.Safety.SafetyRules.ProofWriteDiskObservation"/>): the paths an oplock can observe are armed as always; with
/// the rule waived, the rest (a USB drive, a network share, a reparse point on the way) are compared by size, modified time and
/// hash before and after instead, and are listed as observed by hash only.
/// </summary>
internal sealed class ProtectedFileObservation : IDisposable
{
    private readonly FileWriteObservation? _armed;
    private readonly IReadOnlyList<(string Path, FileStamp Baseline)> _hashed;

    private ProtectedFileObservation(FileWriteObservation? armed, IReadOnlyList<(string, FileStamp)> hashed) =>
        (_armed, _hashed) = (armed, hashed);

    /// <summary>The paths observed by size, modified time and hash only.</summary>
    internal IReadOnlyList<string> HashedPaths => [.. _hashed.Select(item => item.Path)];

    /// <summary>The paths an oplock cannot observe, with the reason.</summary>
    /// <param name="paths">The paths.</param>
    /// <returns>The unobservable ones.</returns>
    internal static IReadOnlyList<(string Path, string Reason)> Unobservable(IEnumerable<string> paths) =>
        [.. paths.Select(path => (Path: path, Reason: FileWriteObservation.Unobservable(path))).Where(item => item.Reason is not null)
            .Select(item => (item.Path, item.Reason!))];

    /// <summary>
    /// Arms observation. Without <paramref name="hashUnobservable"/>, every path is armed, and an unobservable one refuses as it
    /// always has. With it, the unobservable paths are fingerprinted instead.
    /// </summary>
    /// <param name="paths">Canonical paths of existing files.</param>
    /// <param name="hashUnobservable">Whether the disk observation rule is waived.</param>
    /// <param name="cancel">Stops arming.</param>
    /// <returns>The observation; dispose it on every exit.</returns>
    internal static ProtectedFileObservation Arm(IReadOnlyList<string> paths, bool hashUnobservable, CancellationToken cancel)
    {
        var unobservable = hashUnobservable ? Unobservable(paths).Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase) : [];
        var observable = paths.Where(path => !unobservable.Contains(path)).ToArray();
        var armed = observable.Length == 0 ? null : FileWriteObservation.Arm(observable, cancel);
        try
        {
            var hashed = new List<(string, FileStamp)>(unobservable.Count);
            foreach (var path in paths.Where(unobservable.Contains))
            {
                cancel.ThrowIfCancellationRequested();
                ReparsePaths.RequireHydrated(path);
                hashed.Add((path, FileStamp.Read(path, cancel, requireBounded: true)));
            }
            return new(armed, hashed);
        }
        catch
        {
            armed?.Dispose();
            throw;
        }
    }

    /// <summary>Records the armed paths' baseline; the hashed paths were fingerprinted when armed.</summary>
    /// <param name="cancel">Stops the pass.</param>
    internal void CaptureBaseline(CancellationToken cancel) => _armed?.CaptureBaseline(cancel);

    /// <summary>Every reason the files cannot be shown unchanged: oplock findings and changed fingerprints.</summary>
    /// <param name="cancel">Stops the pass.</param>
    /// <returns>The findings; empty when everything is unchanged.</returns>
    internal IReadOnlyList<FileObservationFinding> Verify(CancellationToken cancel)
    {
        var findings = new List<FileObservationFinding>(_armed?.Verify(cancel) ?? []);
        foreach (var (path, baseline) in _hashed)
        {
            cancel.ThrowIfCancellationRequested();
            FileStamp current;
            try { current = FileStamp.Read(path, cancel); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                findings.Add(new(path, FileObservationFindingKind.CoverageLost, $"The file could not be fingerprinted again: {error.Message}"));
                continue;
            }
            if (current != baseline)
                findings.Add(new(path, FileObservationFindingKind.MetadataChanged,
                    "The file's size, modified time or hash changed (observed by hash only)."));
        }
        return findings;
    }

    /// <inheritdoc/>
    public void Dispose() => _armed?.Dispose();

    /// <summary>
    /// The largest file observed by hash only (SPEC/11 §6.7 item 1). Hashing a larger one before and after the act would hold the
    /// job too long, so it is refused instead.
    /// </summary>
    internal const long MaxHashBytes = 2L * 1024 * 1024 * 1024;

    // What a hash-only observation compares: size, last write time and content hash.
    private sealed record FileStamp(long Length, DateTime ModifiedUtc, string Sha256)
    {
        internal static FileStamp Read(string path, CancellationToken cancel, bool requireBounded = false)
        {
            var modified = File.GetLastWriteTimeUtc(path);
            using var input = ClosedPartSnapshot.OpenForBackup(path);
            if (requireBounded && input.Length > MaxHashBytes)
                throw SafetyRules.MarkNoRelaxedPath(SafetyRules.Attach(new IOException(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"'{path}' cannot be watched on disk, and at {input.Length / (1024 * 1024):N0} MB it is too large to compare by hash before and after the change (limit {MaxHashBytes / (1024 * 1024):N0} MB). Close it, or move it to a local NTFS folder.")),
                    SafetyRules.ProofWriteDiskObservation));
            using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            var buffer = new byte[1024 * 1024];
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancel.ThrowIfCancellationRequested();
                hash.AppendData(buffer, 0, read);
            }
            return new(input.Length, modified, Convert.ToHexString(hash.GetHashAndReset()));
        }
    }
}
