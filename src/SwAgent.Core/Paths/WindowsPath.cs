using System.Buffers;

namespace SwAgent.Core.Paths;

/// <summary>
/// A parsed, lexically normalised absolute Windows path: a root (<c>C:\</c> or
/// <c>\\server\share</c>) and its segments. No file system access.
/// </summary>
internal sealed class WindowsPath
{
    private static readonly SearchValues<char> InvalidSegmentChars = SearchValues.Create("<>:\"|?*");

    private WindowsPath(char drive, string? server, string? share, string[] segments)
    {
        Drive = drive;
        Server = server;
        Share = share;
        Segments = segments;
    }

    /// <summary>The upper-case drive letter, or <c>'\0'</c> for a UNC path.</summary>
    public char Drive { get; }

    /// <summary>The UNC server (as written), or null for a drive path.</summary>
    public string? Server { get; }

    /// <summary>The UNC share (as written), or null for a drive path.</summary>
    public string? Share { get; }

    /// <summary>The segments below the root.</summary>
    public string[] Segments { get; }

    public bool IsDrive => Drive != '\0';

    public bool IsUnc => !IsDrive;

    /// <summary><c>C:\</c> or <c>\\server\share</c>.</summary>
    public string Root => IsDrive ? $"{Drive}:\\" : $"\\\\{Server}\\{Share}";

    /// <summary>
    /// Parses an absolute Windows path: <c>C:\…</c>, <c>\\server\share\…</c>, either with
    /// forward slashes, and the <c>\\?\</c> / <c>\\.\</c> forms of those. Collapses repeated
    /// separators, drops <c>.</c>, resolves <c>..</c> lexically (never above the root).
    /// </summary>
    /// <exception cref="PathFormatException">The path is relative, drive-relative, rooted on the current drive, a device or volume path, or has characters Windows does not allow.</exception>
    public static WindowsPath Parse(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        CheckCharacters(path);
        var p = path.Replace('/', '\\');

        // Extended-length and device prefixes.
        if (p.StartsWith(@"\\?\", StringComparison.Ordinal) || p.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            var rest = p[4..];
            if (rest.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase))
                p = @"\\" + rest[4..];
            else if (IsDriveRooted(rest))
                p = rest;
            else
                throw new PathFormatException($"'{path}' is a device or volume path; use a drive letter or UNC path.");
        }

        if (p.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var parts = SplitSegments(p[2..]);
            if (parts.Count < 2)
                throw new PathFormatException($"'{path}' is not a complete UNC path (\\\\server\\share\\...).");
            var server = CheckRootName(parts[0], "server", path);
            var share = CheckRootName(parts[1], "share", path);
            return new WindowsPath('\0', server, share, NormalizeSegments(parts.Skip(2), path, posixNames: false));
        }

        if (IsDriveRooted(p))
        {
            var drive = char.ToUpperInvariant(p[0]);
            return new WindowsPath(drive, null, null, NormalizeSegments(SplitSegments(p[3..]), path, posixNames: false));
        }

        if (p.Length >= 2 && char.IsAsciiLetter(p[0]) && p[1] == ':')
            throw new PathFormatException($"'{path}' is relative to the current folder of drive {char.ToUpperInvariant(p[0])}:; give a full path.");
        if (p.StartsWith('\\'))
            throw new PathFormatException($"'{path}' is relative to the current drive; give a full path.");
        throw new PathFormatException($"'{path}' is a relative path; give a full path.");
    }

    /// <summary>This path with more segments appended (normalised the same way).</summary>
    /// <param name="more">The segments to append.</param>
    /// <param name="original">The path to name in an error message; this path by default.</param>
    /// <param name="posixNames">
    /// The segments are POSIX names (from a WSL path): a name ending in a dot or a space is refused,
    /// because Windows would trim it and name another file. Otherwise such names are trimmed, as
    /// Windows does.
    /// </param>
    public WindowsPath Append(IEnumerable<string> more, string? original = null, bool posixNames = false) =>
        new(Drive, Server, Share, NormalizeSegments(Segments.Concat(more), original ?? ToString(), posixNames));

    /// <summary>The ancestor made of the root and the first <paramref name="count"/> segments.</summary>
    public WindowsPath Take(int count) => new(Drive, Server, Share, Segments[..count]);

    /// <summary>This path with another UNC server name.</summary>
    public WindowsPath WithServer(string server) => new(Drive, server, Share, Segments);

    public override string ToString()
    {
        if (Segments.Length == 0)
            return Root;
        var tail = string.Join('\\', Segments);
        return IsDrive ? Root + tail : Root + "\\" + tail;
    }

    private static bool IsDriveRooted(string p) =>
        p.Length >= 3 && char.IsAsciiLetter(p[0]) && p[1] == ':' && p[2] == '\\';

    private static List<string> SplitSegments(string s) =>
        [.. s.Split('\\', StringSplitOptions.RemoveEmptyEntries)];

    private static string CheckRootName(string name, string what, string original)
    {
        if (name is "." or ".." || name.EndsWith(' ') || name.AsSpan().IndexOfAny(InvalidSegmentChars) >= 0
            || (what == "share" && name.EndsWith('.')))
            throw new PathFormatException($"'{original}' has an invalid UNC {what} name '{name}'.");
        return name;
    }

    private static string[] NormalizeSegments(IEnumerable<string> parts, string original, bool posixNames)
    {
        var segments = new List<string>();
        foreach (var raw in parts)
        {
            var part = raw;
            if (part.Length == 0 || part == ".")
                continue;
            if (part != ".." && (part.EndsWith('.') || part.EndsWith(' ')))
            {
                // Windows drops trailing dots and spaces from a name; a POSIX name that has them
                // cannot be reached from Windows under that name.
                if (posixNames)
                    throw new PathFormatException($"'{original}' has a name ending in a dot or a space ('{part}'), which Windows cannot open.");
                part = part.TrimEnd('.', ' ');
                if (part.Length == 0)
                    throw new PathFormatException($"'{original}' has a name made only of dots and spaces ('{raw}').");
            }
            if (part == "..")
            {
                if (segments.Count > 0)
                    segments.RemoveAt(segments.Count - 1);
                continue;
            }
            if (part.AsSpan().IndexOfAny(InvalidSegmentChars) >= 0)
                throw new PathFormatException($"'{original}' has a character Windows does not allow in a file name (one of < > : \" | ? *).");
            segments.Add(part);
        }
        return [.. segments];
    }

    /// <summary>Refuses an empty path and control characters.</summary>
    public static void CheckCharacters(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new PathFormatException("The path is empty.");
        foreach (var c in path)
        {
            if (c < ' ')
                throw new PathFormatException($"The path has a control character (U+{(int)c:X4}).");
        }
    }
}
