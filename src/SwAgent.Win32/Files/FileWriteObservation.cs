using System.ComponentModel;
using System.Runtime.InteropServices;
using static SwAgent.Win32.Files.FileObservationNative;

namespace SwAgent.Win32.Files;

/// <summary>The reason a file observation cannot support a successful read.</summary>
public enum FileObservationFindingKind
{
    /// <summary>The kernel ended the read-handle oplock. This can happen without a write.</summary>
    OplockBroken,
    /// <summary>The watched path's identity, mtime or length changed, or the path disappeared.</summary>
    MetadataChanged,
    /// <summary>The required evidence is unavailable.</summary>
    CoverageLost,
}

/// <summary>File observation evidence, without attribution to a process.</summary>
public sealed record FileObservationFinding(
    string Path, FileObservationFindingKind Kind, string Evidence, int? NativeError = null);

/// <summary>A watched path could not be armed and baselined before dispatch.</summary>
public sealed class FileObservationUnavailableException : IOException
{
    internal FileObservationUnavailableException(string path, string message, Exception? inner = null)
        : base(message, inner) => Path = path;

    /// <summary>The path for which coverage was not established.</summary>
    public string Path { get; }
}

/// <summary>
/// One-shot disk observation for existing ordinary file streams on fixed local NTFS with
/// Windows 11 24H2 or later. Use from one owner and dispose on every exit. The release thread
/// is independent of the caller. Operations that require a break acknowledgment can wait
/// briefly for that thread to close the observer handle. Windows supplies no acknowledgment
/// timeout. No watcher restart or fingerprint comparison can restore clean coverage after
/// a break. This observes the unnamed data stream at each watched path.
/// </summary>
public sealed class FileWriteObservation : IDisposable
{
    private readonly FileOplockPort _port;
    private readonly List<FileOplock> _files = [];
    private IReadOnlyList<FileStat>? _baseline;
    private bool _disposed;

    private FileWriteObservation(FileOplockPort port) => _port = port;

    /// <summary>Arm every path before observing the baseline. Dispose the returned observation even
    /// if later preflight or verification fails. Required paths must already exist.</summary>
    /// <param name="paths">Canonical fully qualified Windows paths supplied by the caller.</param>
    /// <param name="cancellationToken">Stops arming and drains all armed requests on cancellation.</param>
    /// <returns>The owner of the armed requests.</returns>
    /// <exception cref="FileObservationUnavailableException">One or more paths could not be covered.</exception>
    public static FileWriteObservation Arm(IEnumerable<string> paths, CancellationToken cancellationToken = default) =>
        Arm(paths, static () => new FileOplockPort(), cancellationToken);

#if DEBUG
    /// <summary>Watch data through an intentional native reopen of an independently pinned private
    /// fixture file. Read caching observes stream writes but omits handle-cache notifications.
    /// Establish this witness before retiring the original observation and verify it after rearming
    /// the normal witness. The caller must deny replacement independently throughout the handoff.</summary>
    public static FileWriteObservation ArmForPinnedFixtureReopen(string path, CancellationToken cancellationToken = default) =>
        ArmForPinnedFixtureReopen([path], cancellationToken);

    /// <summary>Observe writes through intentional native reopens. The caller must independently
    /// pin all fixtures against replacement for the full observation interval.</summary>
    public static FileWriteObservation ArmForPinnedFixtureReopen(IEnumerable<string> paths,
        CancellationToken cancellationToken = default) =>
        Arm(paths, [], static () => new FileOplockPort(), CacheRead, cancellationToken);
#endif

    /// <summary>Observe directory enumeration changes, including transient entries, with one NTFS RH oplock per directory.</summary>
    public static FileWriteObservation ArmDirectories(IEnumerable<string> paths, CancellationToken cancellationToken = default) =>
        ArmTree([], paths, cancellationToken);

    /// <summary>Observe data streams and directory enumeration changes with one native completion fence.</summary>
    public static FileWriteObservation ArmTree(IEnumerable<string> files, IEnumerable<string> directories,
        CancellationToken cancellationToken = default) => Arm(files, directories, static () => new FileOplockPort(), CacheReadAndHandle, cancellationToken);

    internal static FileWriteObservation Arm(IEnumerable<string> paths, Func<FileOplockPort> createPort,
        CancellationToken cancellationToken) => Arm(paths, [], createPort, CacheReadAndHandle, cancellationToken);

    private static FileWriteObservation Arm(IEnumerable<string> files, IEnumerable<string> directories,
        Func<FileOplockPort> createPort, uint level, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(directories);
        cancellationToken.ThrowIfCancellationRequested();
        var observation = new FileWriteObservation(createPort());
        try
        {
            var checkedVolumes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var checkedDirectories = new HashSet<string>(StringComparer.Ordinal);
            var items = files.Select(path => (Path: path, Directory: false))
                .Concat(directories.Select(path => (Path: path, Directory: true))).Distinct();
            foreach (var (path, directory) in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    ValidateStorage(path, checkedVolumes, checkedDirectories);
                    var file = FileOplock.Arm(path, observation._port, directory, level);
                    observation._files.Add(file);
                }
                catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException or ArgumentException)
                {
                    throw new FileObservationUnavailableException(path, error.Message, error);
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            return observation;
        }
        catch
        {
            observation.Dispose();
            throw;
        }
    }

    /// <summary>After reconciling the caller's inventory, record metadata by path and confirm
    /// that the armed identities and coverage still hold. Any failure is a preflight refusal.</summary>
    /// <param name="cancellationToken">Stops the baseline pass.</param>
    public void CaptureBaseline(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_baseline is not null)
            throw new InvalidOperationException("The file observation already has a baseline.");

        var snapshots = new List<FileStat>(_files.Count);
        foreach (var file in _files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = ReadPath(file, out var finding);
            if (finding is not null)
                throw new FileObservationUnavailableException(finding.Path, finding.Evidence);
            if (snapshot.Identity != file.Identity)
                throw new FileObservationUnavailableException(file.Path, "The file identity changed while arming observation.");
            snapshots.Add(snapshot);
        }

        _port.Fence(cancellationToken);
        foreach (var file in _files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ReadCompletion(file) is { } finding)
                throw new FileObservationUnavailableException(finding.Path, finding.Evidence);
        }

        cancellationToken.ThrowIfCancellationRequested();
        _baseline = snapshots;
    }

    /// <summary>Verify after the final live-state pass. An empty result establishes coverage and
    /// matching corroborating metadata through this method's metadata pass. A fence enqueued
    /// after that pass also includes all earlier queued completion packets.</summary>
    /// <param name="cancellationToken">Interrupts verification. The owner must still dispose the observation.</param>
    /// <returns>All observed reasons the final comparison cannot be trusted.</returns>
    public IReadOnlyList<FileObservationFinding> Verify(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var baseline = _baseline ?? throw new InvalidOperationException("File observation has no baseline.");
        var findings = new List<FileObservationFinding>();
        for (var index = 0; index < _files.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = _files[index];
            var snapshot = ReadPath(file, out var finding);
            if (finding is not null)
                findings.Add(finding);
            else if (snapshot.Identity != baseline[index].Identity ||
                     snapshot.Modified != baseline[index].Modified || snapshot.Length != baseline[index].Length)
                findings.Add(new FileObservationFinding(file.Path, FileObservationFindingKind.MetadataChanged,
                    "The file identity, modification time or length changed."));
        }

        // The single consumer drains through the fence posted after metadata. Later completed
        // requests may also appear in the findings and conservatively invalidate the pass.
        _port.Fence(cancellationToken);
        foreach (var file in _files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ReadCompletion(file) is { } finding)
                findings.Add(finding);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return findings;
    }

    /// <summary>Cancel and drain pending I/O, release the handles, and stop the completion thread.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        foreach (var file in _files)
            file.Cancel();
        foreach (var file in _files)
            file.Dispose();
        _port.Dispose();
    }

    private FileObservationFinding? ReadCompletion(FileOplock file) =>
        _port.Failure is { } error
            ? new FileObservationFinding(file.Path, FileObservationFindingKind.CoverageLost,
                "The file oplock completion port lost coverage.", error)
            : file.ReadCompletion();

    /// <summary>
    /// The SPEC/11 safety rule an unobservable path carries, in <see cref="Exception.Data"/> under <see cref="RuleDataKey"/>. The
    /// values are SwAgent.Core's SafetyRules.ProofWriteDiskObservation and SafetyRules.DataKey, which this assembly cannot reference.
    /// A read that arms observation re-marks it as the read rule.
    /// </summary>
    public const string UnavailableRule = "proof.write-disk-observation";

    /// <summary>The <see cref="Exception.Data"/> key of a refusal's safety rule (SwAgent.Core's SafetyRules.DataKey).</summary>
    public const string RuleDataKey = "swagent.rule";

    /// <summary>
    /// The <see cref="Exception.Data"/> key (SwAgent.Core's SafetyRules.NoRelaxedPathKey) that marks this refusal as having no
    /// relaxed path where it is thrown. Only a caller that observes the unobservable paths by hash instead (SPEC/11 §6.7 item 1)
    /// has one, and it partitions the paths with <see cref="Unobservable"/> before arming.
    /// </summary>
    public const string NoRelaxedPathDataKey = "swagent.rule.no-relaxed-path";

    private static IOException Unavailable(string message)
    {
        var error = new IOException(message);
        error.Data[RuleDataKey] = UnavailableRule;
        error.Data[NoRelaxedPathDataKey] = true;
        return error;
    }

    /// <summary>
    /// Why a path cannot be observed by an oplock (the operating system, the volume, a reparse point on the way or the file
    /// itself, a remote device), or null when the storage checks pass. Arming can still fail for a path this accepts.
    /// </summary>
    /// <param name="path">A canonical fully qualified Windows path.</param>
    /// <returns>The reason, or null.</returns>
    public static string? Unobservable(string path)
    {
        try
        {
            ValidateStorage(path, new HashSet<string>(StringComparer.OrdinalIgnoreCase), new HashSet<string>(StringComparer.Ordinal));
            if (File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                return "The file is a reparse point.";
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return error.Message;
        }
    }

    private static unsafe void ValidateStorage(string path, HashSet<string> volumes, HashSet<string> directories)
    {
        if (path is null || path.Length is < 4 or > 32762 || !char.IsAsciiLetter(path[0]) ||
            path[1] != ':' || path[2] != Path.DirectorySeparatorChar || path.AsSpan(2).Contains(':') ||
            !string.Equals(Path.GetFullPath(path), path, StringComparison.Ordinal))
            throw Unavailable("A canonical local drive path without an alternate stream is required.");

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100))
            throw Unavailable("File observation requires Windows 11 version 24H2 or later.");

        var root = Path.GetPathRoot(path)!;
        if (volumes.Add(root))
        {
            // A user can remap a SUBST drive without a filesystem operation on the watched path.
            // Restrict drive syntax to direct local mount-manager mappings.
            Span<char> names = stackalloc char[1024];
            fixed (char* buffer = names)
            {
                var length = QueryDosDevice(root[..2], buffer, (uint)names.Length);
                if (length == 0 || !names[..(int)length].StartsWith(@"\Device\HarddiskVolume", StringComparison.OrdinalIgnoreCase))
                    throw Unavailable("The drive must map directly to a local disk volume.");
            }

            var drive = new DriveInfo(root);
            if (drive.DriveType != DriveType.Fixed || !string.Equals(drive.DriveFormat, "NTFS", StringComparison.Ordinal))
                throw Unavailable("File observation requires a fixed local NTFS volume.");
        }

        for (var directory = Path.GetDirectoryName(path); directory is not null && directories.Add(directory);
             directory = Path.GetDirectoryName(directory))
        {
            if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
                throw Unavailable("Reparse points in watched paths are unsupported.");
        }
    }

    private static unsafe FileStat ReadPath(FileOplock file, out FileObservationFinding? finding)
    {
        var path = file.Path;
        try
        {
            // Query by name without holding a second file handle which could interfere with a save.
            FileStat stat;
            if (!GetFileInformationByName(path, FileStatBasicByNameInfo, &stat, (uint)sizeof(FileStat)))
            {
                var error = Marshal.GetLastPInvokeError();
                var missing = error is 2 or 3;
                finding = new FileObservationFinding(path,
                    missing ? FileObservationFindingKind.MetadataChanged : FileObservationFindingKind.CoverageLost,
                    missing ? "The watched path no longer exists." : "File information by name is unavailable.", error);
                return default;
            }
            if (stat.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                stat.Attributes.HasFlag(FileAttributes.Directory) != file.IsDirectory || stat.DeviceType != FileDeviceDisk ||
                (stat.DeviceCharacteristics & FileRemoteDevice) != 0 || stat.Identity == default)
            {
                finding = new FileObservationFinding(path, FileObservationFindingKind.CoverageLost,
                    "The path no longer identifies a supported ordinary local filesystem object.");
                return default;
            }

            finding = null;
            return stat;
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            finding = new FileObservationFinding(path, FileObservationFindingKind.CoverageLost,
                "File observation requires Windows 11 version 24H2 or later.");
            return default;
        }
    }
}
