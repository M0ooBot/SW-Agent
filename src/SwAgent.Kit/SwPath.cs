using System.Diagnostics.CodeAnalysis;
using SwAgent.Core.Paths;
using SwAgent.Internal;

namespace SwAgent;

/// <summary>
/// A path to a SolidWorks file or folder. Converts from any path form the caller may write
/// (<c>C:\…</c>, <c>\\server\share\…</c>, <c>\\wsl.localhost\&lt;distro&gt;\…</c>, <c>/mnt/c/…</c> and
/// <c>/home/…</c> from WSL, <c>/c/…</c> from Git Bash) and converts to <see cref="string"/> as the
/// Windows path. Two paths are equal when they name the same file: the comparison resolves
/// <c>subst</c> drives, mapped drives, junctions and symbolic links, and ignores case. In results
/// a path is shown in the caller's style.
/// </summary>
/// <remarks>
/// A path's identity is worked out once, the first time it is compared or hashed; after that
/// equality and hashing are plain string operations, and they never throw. Working it out may
/// look at the file system for up to 1.5 s when a network share does not answer; then the path
/// compares by its drive-resolved, normalised form, and other paths on that share skip the wait
/// for a minute. This identity is for lookups and de-duplication only; operations that change
/// files resolve identity again themselves.
/// </remarks>
/// <example>
/// <code>
/// SwPath p = "/mnt/c/Work/bracket.SLDPRT";   // from a WSL session
/// string windows = p;                       // C:\Work\bracket.SLDPRT
/// Read.FeatureTree(p);
/// </code>
/// </example>
public sealed class SwPath : IEquatable<SwPath>
{
    private static readonly WindowsPathSystem Drives = new();

    private string? _canonical;

    private SwPath(string windowsPath) => WindowsPath = windowsPath;

    /// <summary>The absolute Windows path (normalised: backslashes, upper-case drive letter, no <c>.</c> or <c>..</c>).</summary>
    public string WindowsPath { get; }

    /// <summary>The file or folder name, with its extension: <c>bracket.SLDPRT</c>.</summary>
    public string Name => System.IO.Path.GetFileName(WindowsPath);

    /// <summary>The extension with its dot, as written: <c>.SLDPRT</c>; empty when there is none.</summary>
    public string Extension => System.IO.Path.GetExtension(WindowsPath);

    /// <summary>
    /// The canonical identity used by <see cref="Equals(SwPath)"/>; computed once, on first use, and
    /// never throws: if it cannot be worked out, the normalised Windows path stands in.
    /// </summary>
    private string Canonical
    {
        get
        {
            if (Volatile.Read(ref _canonical) is { } known)
                return known;
            string computed;
            try
            {
                computed = PathCanonicalizer.Windows.Canonicalize(WindowsPath);
            }
            catch (Exception ex) when (ex is PathFormatException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                computed = WindowsPath;
            }
            return Interlocked.CompareExchange(ref _canonical, computed, null) ?? computed;
        }
    }

    /// <summary>
    /// Where this path lies on the WSL file system (<c>\\wsl.localhost\…</c> or <c>\\wsl$\…</c>): the path
    /// itself when it is written so, or its canonical identity when a drive mapping, a <c>subst</c>
    /// drive or a link leads there; null when it is not on the WSL file system. Never throws.
    /// </summary>
    internal string? WslFileSystemLocation
    {
        get
        {
            if (PathTranslator.IsOnWslFileSystem(WindowsPath))
                return WindowsPath;
            var canonical = Canonical;
            try
            {
                return PathTranslator.IsOnWslFileSystem(canonical) ? canonical : null;
            }
            catch (PathFormatException)
            {
                return null; // an identity that is no path (it never is): not on the WSL file system
            }
        }
    }

    /// <summary>Reads a path written by <paramref name="caller"/>.</summary>
    /// <param name="path">The path in any accepted form. Relative paths are refused.</param>
    /// <param name="caller">Who wrote it.</param>
    /// <returns>The path.</returns>
    /// <exception cref="ArgumentException">The path is relative or malformed, or a form this caller cannot use.</exception>
    public static SwPath From(string path, CallerContext caller)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(caller);
        try
        {
            return new SwPath(PathTranslator.ToWindows(path, caller.ToCallerInfo()));
        }
        catch (PathFormatException ex)
        {
            throw new KitArgumentException(ex.Message, nameof(path), ex);
        }
    }

    /// <summary>
    /// Reads a path written by the current job's caller (a Windows caller outside a job).
    /// Null converts to null.
    /// </summary>
    /// <param name="path">The path in any accepted form.</param>
    /// <exception cref="ArgumentException">The path is relative or malformed, or a form the caller cannot use.</exception>
    [return: NotNullIfNotNull(nameof(path))]
    public static implicit operator SwPath?(string? path) =>
        path is null ? null : From(path, KitRuntime.Current?.Caller ?? CallerContext.Windows);

    /// <summary>The Windows path. Null converts to null.</summary>
    /// <param name="path">The path.</param>
    [return: NotNullIfNotNull(nameof(path))]
    public static implicit operator string?(SwPath? path) => path?.WindowsPath;

    /// <summary>Whether two paths name the same file.</summary>
    /// <param name="left">One path.</param>
    /// <param name="right">The other path.</param>
    /// <returns>True when equal (both null counts as equal).</returns>
    public static bool operator ==(SwPath? left, SwPath? right) => left is null ? right is null : left.Equals(right);

    /// <summary>Whether two paths name different files.</summary>
    /// <param name="left">One path.</param>
    /// <param name="right">The other path.</param>
    /// <returns>True when not equal.</returns>
    public static bool operator !=(SwPath? left, SwPath? right) => !(left == right);

    /// <summary>Reads a path written by the current job's caller; the named alternative to the implicit conversion.</summary>
    /// <param name="path">The path in any accepted form.</param>
    /// <returns>The path.</returns>
    /// <exception cref="ArgumentException">The path is relative or malformed, or a form the caller cannot use.</exception>
    public static SwPath FromString(string path) => From(path, KitRuntime.Current?.Caller ?? CallerContext.Windows);

    /// <summary>Whether this path names the same file as <paramref name="other"/>.</summary>
    /// <param name="other">The other path.</param>
    /// <returns>True when their canonical forms are equal, ignoring case.</returns>
    public bool Equals(SwPath? other) =>
        other is not null && (ReferenceEquals(this, other) || PathIdentity.Comparer.Equals(Canonical, other.Canonical));

    /// <inheritdoc/>
    public override bool Equals(object? obj) => Equals(obj as SwPath);

    /// <inheritdoc/>
    public override int GetHashCode() => PathIdentity.Comparer.GetHashCode(Canonical);

    /// <summary>The Windows path.</summary>
    /// <returns><see cref="WindowsPath"/>.</returns>
    public override string ToString() => WindowsPath;

    /// <summary>
    /// The path as <paramref name="caller"/> writes it: for a WSL caller <c>/mnt/c/…</c> on a fixed
    /// drive or <c>/home/…</c> in its own distro; otherwise (a Windows caller, a mapped network
    /// drive, a UNC share, another distro) the Windows path.
    /// </summary>
    /// <param name="caller">The reader.</param>
    /// <returns>The rendered path.</returns>
    public string ToString(CallerContext caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return PathTranslator.ToCaller(WindowsPath, caller.ToCallerInfo(), Drives);
    }
}
