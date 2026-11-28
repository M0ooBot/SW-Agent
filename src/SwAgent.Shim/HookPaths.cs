using System.Security;
using System.Text;
using System.Text.RegularExpressions;

namespace SwAgent.Shim;

/// <summary>
/// Turns the paths a shell hook sees (the hook's <c>cwd</c>, script arguments) into Windows paths
/// the shim can read, and reads small local text files from them. Everything here fails open: a
/// path it cannot map or a file it cannot read gives null, never an error.
/// </summary>
/// <remarks>
/// Only local files are read: drive paths on fixed, removable or RAM drives, and the calling WSL
/// distro's own files through its <c>\\wsl.localhost\&lt;distro&gt;\</c> root (passed by the WSL hook
/// script as <c>--wsl-root</c>). Other UNC paths, device paths, mapped network drives and cloud
/// placeholders that would download on access are never opened.
/// </remarks>
internal sealed partial class HookPaths
{
    /// <summary>The most characters read from one file.</summary>
    public const int MaxTextChars = 256 * 1024;

    // FILE_ATTRIBUTE_RECALL_ON_OPEN and FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS: cloud files not on this disk.
    private const FileAttributes Remote = FileAttributes.Offline | (FileAttributes)0x00040000 | (FileAttributes)0x00400000;

    private readonly string? _wslRoot;

    /// <summary>Uses the WSL distro root the hook script passed, when it is one.</summary>
    /// <param name="wslRoot">The distro's Windows path of <c>/</c> (<c>wslpath -w /</c>), or null.</param>
    public HookPaths(string? wslRoot)
    {
        _wslRoot = wslRoot is not null && WslRoot().IsMatch(wslRoot) && Path.GetFileName(wslRoot.TrimEnd('\\')) is not ("." or "..")
            ? wslRoot.TrimEnd('\\')
            : null;
    }

    /// <summary>Whether the hook runs for a WSL caller (a usable WSL root was given).</summary>
    public bool HasWslRoot => _wslRoot is not null;

    /// <summary>A path as a full Windows path to read, or null when it is not local or cannot be mapped.</summary>
    /// <param name="path">A Windows, POSIX (WSL or Git Bash) or relative path.</param>
    /// <param name="baseDirectory">The Windows folder a relative path is relative to, or null.</param>
    public string? ToWindows(string path, string? baseDirectory)
    {
        if (path.Length == 0 || path.Contains('\0', StringComparison.Ordinal) || path.StartsWith('~') || HasExpansion(path))
            return null;
        try
        {
            string full;
            if (path.StartsWith('/') && !path.StartsWith("//", StringComparison.Ordinal))
            {
                if (Posix(path) is not { } mapped)
                    return null;
                full = Path.GetFullPath(mapped);
            }
            else if (Path.IsPathFullyQualified(path))
            {
                full = Path.GetFullPath(path);
            }
            else if (baseDirectory is not null && !Path.IsPathRooted(path))
            {
                full = Path.GetFullPath(Path.Combine(baseDirectory, path));
            }
            else
            {
                return null;
            }
            return IsLocal(full) ? full : null;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException or IOException or SecurityException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The start of a local text file (at most <see cref="MaxTextChars"/> characters), or null.</summary>
    /// <param name="path">A path from <see cref="ToWindows"/>.</param>
    public string? ReadText(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || (info.Attributes & (FileAttributes.Directory | FileAttributes.Device | Remote)) != 0 ||
                info.Length == 0 || IsSolidWorksName(info.Name))
                return null;
            // A link is read only when its final target is a local file too (not a share, not a SolidWorks file).
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                if (info.ResolveLinkTarget(returnFinalTarget: true) is not FileInfo target || !IsLocal(target.FullName) ||
                    IsSolidWorksName(target.Name) || (target.Attributes & Remote) != 0)
                    return null;
                info = target;
            }
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var buffer = new char[(int)Math.Min(MaxTextChars, info.Length)];
            var read = reader.ReadBlock(buffer, 0, buffer.Length);
            return new string(buffer, 0, read);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
        {
            return null;
        }
    }

    /// <summary>Whether a file of this name exists in the folder or any folder above it (local folders only).</summary>
    /// <param name="directory">A full Windows folder path.</param>
    /// <param name="name">The file name.</param>
    public bool ExistsAbove(string directory, string name)
    {
        try
        {
            string? folder = directory;
            for (var depth = 0; folder is not null && depth < 64 && IsLocal(folder); depth++)
            {
                if (File.Exists(Path.Combine(folder, name)))
                    return true;
                folder = Path.GetDirectoryName(folder);
            }
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException or IOException or SecurityException or UnauthorizedAccessException)
        {
            // An unreadable folder is treated as having no such file.
        }
        return false;
    }

    // /mnt/<d>/… is a drive in WSL (and /<d>/… in Git Bash); any other POSIX path is the distro's own.
    private string? Posix(string path)
    {
        if (_wslRoot is null)
            return DenyCheck.PosixDrivePath(path);
        if (path.StartsWith("/mnt/", StringComparison.Ordinal) && DenyCheck.PosixDrivePath(path) is { } drive)
            return drive;
        return _wslRoot + path.Replace('/', '\\');
    }

    private bool IsLocal(string full)
    {
        if (full.StartsWith(@"\\", StringComparison.Ordinal))
            return _wslRoot is not null && full.StartsWith(_wslRoot + @"\", StringComparison.OrdinalIgnoreCase);
        if (full.Length < 3 || !char.IsAsciiLetter(full[0]) || full[1] != ':')
            return false;
        return new DriveInfo(full[..1]).DriveType is DriveType.Fixed or DriveType.Removable or DriveType.Ram;
    }

    // A shell variable or substitution ($HOME, ${x}, $(…)): the path is not known before the shell runs.
    private static bool HasExpansion(string path)
    {
        for (var i = path.IndexOf('$', StringComparison.Ordinal); i >= 0 && i + 1 < path.Length; i = path.IndexOf('$', i + 1))
        {
            var next = path[i + 1];
            if (char.IsAsciiLetter(next) || next is '_' or '{' or '(')
                return true;
        }
        return false;
    }

    private static bool IsSolidWorksName(string name) =>
        name.EndsWith(".sldprt", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".sldasm", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".slddrw", StringComparison.OrdinalIgnoreCase);

    // \\wsl.localhost\<distro>\ or \\wsl$\<distro>\, as wslpath -w / prints it.
    [GeneratedRegex(@"^\\\\wsl(?:\.localhost|\$)\\[^\\/:*?""<>|]+\\?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WslRoot();
}
