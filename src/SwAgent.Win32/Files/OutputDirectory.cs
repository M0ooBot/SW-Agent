using System.ComponentModel;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using static SwAgent.Win32.Files.FileObservationNative;

namespace SwAgent.Win32.Files;

/// <summary>Content and NTFS identity captured from the same pinned open handle.</summary>
public sealed record OutputFileState(FileObjectIdentity Identity, long Length, string Sha256);

/// <summary>A local NTFS directory held against delete and rename while publishing an output.</summary>
public sealed class OutputDirectory : IDisposable
{
    private readonly SafeFileHandle _handle;
    private readonly IReadOnlyList<SafeFileHandle> _ancestors;

    private OutputDirectory(string path, FileObjectIdentity identity, SafeFileHandle handle,
        IReadOnlyList<SafeFileHandle> ancestors) =>
        (Path, Identity, _handle, _ancestors) = (path, identity, handle, ancestors);

    /// <summary>The approved local Windows directory path.</summary>
    public string Path { get; }

    /// <summary>The approved directory's stable identity.</summary>
    public FileObjectIdentity Identity { get; }

    /// <summary>Pins the approved directory after comparing its identity, refusing any reparse.</summary>
    public static OutputDirectory Pin(string path, FileObjectIdentity expected)
    {
        if (path.Length is < 4 or > 32762 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
            path.AsSpan(2).Contains(':') ||
            !string.Equals(System.IO.Path.GetFullPath(path), path, StringComparison.Ordinal))
            throw new IOException("Output publication requires a canonical drive-qualified directory.");
        var root = System.IO.Path.GetPathRoot(path)!;
        RequireDirectNtfs(root);
        var hierarchy = new Stack<string>();
        for (var current = System.IO.Path.GetDirectoryName(path);
             current is not null && current.Length > root.Length; current = System.IO.Path.GetDirectoryName(current))
            hierarchy.Push(current);
        var ancestors = new List<SafeFileHandle>(hierarchy.Count);
        SafeFileHandle? handle = null;
        try
        {
            foreach (var ancestor in hierarchy)
                ancestors.Add(PinOutputDirectory(ancestor));
            handle = PinOutputDirectory(path);
            if (OutputIdentity(handle) != expected)
                throw new IOException($"The directory identity changed for '{path}'.");
            return new(path, expected, handle, ancestors);
        }
        catch
        {
            handle?.Dispose();
            ReleaseAncestors(ancestors);
            throw;
        }
    }

    /// <summary>Checks the held directory is still reachable via its approved full path.</summary>
    public void RequireCurrent()
    {
        ObjectDisposedException.ThrowIf(_handle.IsClosed, this);
        using var current = PinOutputDirectory(Path);
        if (OutputIdentity(current) != Identity)
            throw new IOException($"The directory identity changed for '{Path}'.");
    }

    /// <summary>Creates a child relative to the held parent and pins its exact identity.</summary>
    public OutputDirectory CreateChild(string name, bool allowExisting = false)
    {
        RequireLeaf(name);
        RequireCurrent();
        using var child = CreateOutputDirectory(_handle, name, allowExisting);
        return Pin(System.IO.Path.Combine(Path, name), OutputIdentity(child));
    }

    /// <summary>Publishes an exact staged child directory and its contents with one non-replacing rename.</summary>
    public void PublishChild(string stagedLeaf, FileObjectIdentity expected, string finalLeaf)
    {
        RequireLeaf(stagedLeaf);
        RequireLeaf(finalLeaf);
        RequireCurrent();
        using (var staged = OpenOutputSubdirectory(_handle, stagedLeaf, rename: true))
        {
            if (OutputIdentity(staged) != expected)
                throw new IOException("The staged directory changed before publication.");
            RenameOutput(staged, _handle, finalLeaf);
        }
        using var published = OpenOutputSubdirectory(_handle, finalLeaf);
        if (OutputIdentity(published) != expected)
            throw new IOException("The published directory changed identity.");
    }

    /// <summary>Deletes only the expected empty child directory through its checked handle.</summary>
    public void DeleteEmptyChild(string leaf, FileObjectIdentity expected)
    {
        RequireLeaf(leaf);
        RequireCurrent();
        using var child = OpenOutputSubdirectory(_handle, leaf, rename: true);
        if (OutputIdentity(child) != expected)
            throw new IOException("The private directory changed before retirement.");
        DeleteOutput(child);
    }

    /// <summary>Deletes only the expected ordinary file through its checked handle.</summary>
    public void DeleteChildFile(string leaf, FileObjectIdentity expected)
    {
        RequireLeaf(leaf);
        RequireCurrent();
        using var file = OpenOutputRelative(_handle, leaf, pinFile: true, rename: true);
        if (OutputIdentity(file) != expected)
            throw new IOException("The private file changed before retirement.");
        _ = OutputSize(file);
        RequireSingleDataStream(file);
        DeleteOutput(file);
    }

    /// <summary>Reads the identity under the anchored directory, or null if the leaf is absent.</summary>
    public FileObjectIdentity? Find(string leaf)
    {
        RequireLeaf(leaf);
        RequireCurrent();
        try
        {
            using var file = OpenOutputRelative(_handle, leaf, pinFile: false);
            return OutputIdentity(file);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode is 2 or 3)
        {
            return null;
        }
    }

    /// <summary>Opens the named file for reading and rename, denying competing writes and deletes.</summary>
    public OutputFile Open(string leaf) => Open(leaf, rename: true, maximumLength: long.MaxValue);

    /// <summary>Opens the named file for reading against competing writes and deletes, without acquiring rename access.</summary>
    public OutputFile OpenForBackup(string leaf) => OpenForBackup(leaf, long.MaxValue);

    /// <summary>Opens and sizes a stable file before hashing, refusing evidence larger than the supplied bound.</summary>
    public OutputFile OpenForBackup(string leaf, long maximumLength) => Open(leaf, rename: false, maximumLength);

    /// <summary>Reads a file held open by SolidWorks while the caller maintains a separate write observation.</summary>
    public OutputFile OpenForObservedBackup(string leaf) => Open(leaf, rename: false, long.MaxValue, allowObservedBackup: true);

    /// <summary>Pins a verified private file against replacement while an external API writes its existing object.</summary>
    public SafeFileHandle PinForInPlaceEdit(string leaf, FileObjectIdentity expected)
    {
        RequireLeaf(leaf);
        RequireCurrent();
        var handle = OpenOutputRelative(_handle, leaf, pinFile: false, allowInPlaceEdit: true);
        try
        {
            if (OutputIdentity(handle) != expected)
                throw new IOException($"The private file '{leaf}' changed identity before its in-place edit.");
            _ = OutputSize(handle);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>Denies replacement while a writer is finishing the file, and reads the identity on that same handle.</summary>
    public SafeFileHandle PinAgainstReplacement(string leaf, out FileObjectIdentity identity)
    {
        RequireLeaf(leaf);
        RequireCurrent();
        var handle = OpenOutputRelative(_handle, leaf, pinFile: false, allowInPlaceEdit: true);
        try
        {
            identity = OutputIdentity(handle);
            _ = OutputSize(handle);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private OutputFile Open(string leaf, bool rename, long maximumLength, bool allowObservedBackup = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximumLength);
        RequireLeaf(leaf);
        RequireCurrent();
        var handle = OpenOutputRelative(_handle, leaf, pinFile: true, rename, allowObservedBackup: allowObservedBackup);
        try
        {
            if (OutputSize(handle) > maximumLength)
                throw new IOException("The pinned file exceeds its size limit.");
            return new OutputFile(this, leaf, handle, rename);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>Releases the directory pin.</summary>
    public void Dispose()
    {
        _handle.Dispose();
        ReleaseAncestors(_ancestors);
    }

    private static void ReleaseAncestors(IReadOnlyList<SafeFileHandle> ancestors)
    {
        for (var i = ancestors.Count - 1; i >= 0; i--)
            ancestors[i].Dispose();
    }

    internal static void RequireLeaf(string leaf)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leaf);
        if (leaf.Length > 255 || leaf[^1] is ' ' or '.' || leaf.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("Output publication accepts one ordinary file name.", nameof(leaf));
    }

    /// <summary>A stable file object, held against competing writes and deletes until disposed.</summary>
    public sealed class OutputFile : IDisposable
    {
        private readonly SafeFileHandle _handle;
        private readonly bool _canRename;
        private OutputDirectory _directory;
        private string _name;

        internal OutputFile(OutputDirectory directory, string name, SafeFileHandle handle, bool canRename)
        {
            _directory = directory;
            _name = name;
            _handle = handle;
            _canRename = canRename;
            State = ReadCurrentState();
            LastWriteUtc = File.GetLastWriteTimeUtc(handle);
        }

        /// <summary>The content and identity captured with the file pinned.</summary>
        public OutputFileState State { get; }

        /// <summary>The pinned object's observed last-write timestamp.</summary>
        public DateTime LastWriteUtc { get; }

        /// <summary>Re-fingerprints this exact pinned native file object without reopening its path.</summary>
        public OutputFileState ReadCurrentState()
        {
            ObjectDisposedException.ThrowIf(_handle.IsClosed, this);
            var identity = OutputIdentity(_handle);
            var length = OutputSize(_handle);
            RequireSingleDataStream(_handle);
            using var borrowed = new SafeFileHandle(_handle.DangerousGetHandle(), ownsHandle: false);
            using var stream = new FileStream(borrowed, FileAccess.Read, 4096, isAsync: false);
            stream.Position = 0;
            return new(identity, length, Convert.ToHexString(SHA256.HashData(stream)));
        }

        /// <summary>Reads this exact pinned file object from the beginning without reopening the path.</summary>
        public T Read<T>(Func<Stream, T> reader)
        {
            ArgumentNullException.ThrowIfNull(reader);
            ObjectDisposedException.ThrowIf(_handle.IsClosed, this);
            using var borrowed = new SafeFileHandle(_handle.DangerousGetHandle(), ownsHandle: false);
            using var stream = new FileStream(borrowed, FileAccess.Read, 4096, isAsync: false);
            stream.Position = 0;
            return reader(stream);
        }

        /// <summary>Writes an independent new backup from the same pinned object and flushes its contents.</summary>
        public void CopyBackup(string destination)
        {
            ObjectDisposedException.ThrowIf(_handle.IsClosed, this);
            using var borrowed = new SafeFileHandle(_handle.DangerousGetHandle(), ownsHandle: false);
            using var input = new FileStream(borrowed, FileAccess.Read, 4096, isAsync: false);
            input.Position = 0;
            using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            input.CopyTo(output);
            output.Flush(flushToDisk: true);
        }

        /// <summary>Moves this exact file object to the pinned destination. Any competing leaf wins.</summary>
        public void MoveNoReplace(OutputDirectory destination, string name)
        {
            ArgumentNullException.ThrowIfNull(destination);
            RequireLeaf(name);
            ObjectDisposedException.ThrowIf(_handle.IsClosed, this);
            if (!_canRename)
                throw new InvalidOperationException("A read-only backup lease cannot rename a file.");
            if (State.Identity.Volume != destination.Identity.Volume)
                throw new IOException("Output publication requires an atomic rename on the same volume.");
            if (_directory.Find(_name) != State.Identity)
                throw new IOException("The pinned output no longer occupies its original name.");
            destination.RequireCurrent();
            RenameOutput(_handle, destination._handle, name);
            _directory = destination;
            _name = name;
            if (destination.Find(name) != State.Identity)
                throw new IOException("The published output identity could not be confirmed.");
        }

        /// <summary>Releases the file pin.</summary>
        public void Dispose() => _handle.Dispose();
    }
}
