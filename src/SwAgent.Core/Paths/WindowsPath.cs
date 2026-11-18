using System.Buffers;

namespace SwAgent.Core.Paths;

/// <summary>
/// A parsed absolute Windows path, normalised the way Win32 normalises it: a root (<c>C:\</c> or
/// <c>\\server\share</c>) and its segments. No file system access.
/// </summary>
/// <remarks>
/// <para>Normalisation mirrors <c>GetFullPathName</c> (and so <see cref="System.IO.Path.GetFullPath(string)"/>):
/// separators are collapsed, <c>.</c> and <c>..</c> are resolved (never above the root), then a
/// segment that is not the last loses one trailing period if it ends in exactly one (<c>a.</c> →
/// <c>a</c>, but <c>a..</c>, <c>...</c> and <c>a </c> stay), and the last segment loses all trailing
/// periods and spaces unless the path ends in a separator (then it is treated like the others).
/// A path given in the <c>\\?\</c> form is not trimmed at all: Windows passes it through as written.</para>
/// <para><see cref="ToString"/> gives the plain form, or the <c>\\?\</c> form when a name would be
/// changed by that normalisation (a file named <c>a.</c>, found through a final path), so the
/// string always names the same file.</para>
/// </remarks>
internal sealed class WindowsPath
{
    private static readonly SearchValues<char> InvalidNameChars = SearchValues.Create("<>:\"|?*");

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

    /// <summary>The segments below the root, exactly as the file system names them.</summary>
    public string[] Segments { get; }

    public bool IsDrive => Drive != '\0';

    public bool IsUnc => !IsDrive;

    /// <summary><c>C:\</c> or <c>\\server\share</c>.</summary>
    public string Root => IsDrive ? $"{Drive}:\\" : $"\\\\{Server}\\{Share}";

    /// <summary>
    /// Parses an absolute Windows path: <c>C:\…</c>, <c>\\server\share\…</c>, either with
    /// forward slashes, and the <c>\\?\</c> / <c>\\.\</c> forms of those, normalised as Win32 does.
    /// </summary>
    /// <exception cref="PathFormatException">The path is relative, drive-relative, rooted on the current drive, a device or volume path, or has characters Windows does not allow.</exception>
    public static WindowsPath Parse(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        CheckCharacters(path);
        var p = path.Replace('/', '\\');
        var verbatim = p.StartsWith(@"\\?\", StringComparison.Ordinal);

        // Extended-length (\\?\) and device (\\.\) prefixes.
        if (verbatim || p.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            var rest = p[4..];
            if (rest.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase))
                p = @"\\" + rest[4..];
            else if (IsDriveRooted(rest))
                p = rest;
            else
                throw new PathFormatException($"'{path}' is a device or volume path; use a drive letter or UNC path.");
        }

        var endsInSeparator = p.EndsWith('\\');
        char drive;
        string? server = null, share = null;
        IEnumerable<string> raw;
        if (p.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var parts = SplitSegments(p[2..]);
            if (parts.Count < 2)
                throw new PathFormatException($"'{path}' is not a complete UNC path (\\\\server\\share\\...).");
            drive = '\0';
            server = CheckRootName(parts[0], "server", path);
            share = CheckRootName(parts[1], "share", path);
            raw = parts.Skip(2);
        }
        else if (IsDriveRooted(p))
        {
            drive = char.ToUpperInvariant(p[0]);
            raw = SplitSegments(p[3..]);
        }
        else if (p.Length >= 2 && char.IsAsciiLetter(p[0]) && p[1] == ':')
        {
            throw new PathFormatException($"'{path}' is relative to the current folder of drive {char.ToUpperInvariant(p[0])}:; give a full path.");
        }
        else if (p.StartsWith('\\'))
        {
            throw new PathFormatException($"'{path}' is relative to the current drive; give a full path.");
        }
        else
        {
            throw new PathFormatException($"'{path}' is a relative path; give a full path.");
        }

        var segments = ResolveRelative(raw);
        if (!verbatim)
            TrimLikeWin32(segments, endsInSeparator);
        CheckNames(segments, path);
        return new WindowsPath(drive, server, share, [.. segments]);
    }

    /// <summary>
    /// This path with more segments appended as they are: they are names already (from a final
    /// path, a normalised path or a POSIX path) and are not trimmed.
    /// </summary>
    /// <param name="more">The names to append.</param>
    /// <param name="original">The path to name in an error message; this path by default.</param>
    /// <param name="posixNames">
    /// The names come from a WSL path: refuse any that the plain Windows form would change (a name
    /// ending in a dot, or the last name ending in a space), since the path given to SolidWorks
    /// would then name another file.
    /// </param>
    public WindowsPath Append(IEnumerable<string> more, string? original = null, bool posixNames = false)
    {
        var where = original ?? ToString();
        var segments = Segments.Concat(more).ToList();
        CheckNames(segments, where);
        var result = new WindowsPath(Drive, Server, Share, [.. segments]);
        if (posixNames && !result.IsWin32Stable())
        {
            throw new PathFormatException(
                $"'{where}' has a name Windows would change (a name ending in a dot, or the last name ending in a space), so it cannot be opened from Windows by that name.");
        }
        return result;
    }

    /// <summary>The ancestor made of the root and the first <paramref name="count"/> segments.</summary>
    public WindowsPath Take(int count) => new(Drive, Server, Share, Segments[..count]);

    /// <summary>This path with another UNC server name.</summary>
    public WindowsPath WithServer(string server) => new(Drive, server, Share, Segments);

    /// <summary>The path without any <c>\\?\</c> prefix, even where Win32 would change a name (a key, not a path to open).</summary>
    public string PlainForm => Segments.Length == 0
        ? Root
        : (IsDrive ? Root : Root + "\\") + string.Join('\\', Segments);

    /// <summary>The plain path, or its <c>\\?\</c> form when Win32 normalisation would change a name.</summary>
    public override string ToString()
    {
        var plain = PlainForm;
        if (IsWin32Stable())
            return plain;
        return IsDrive ? @"\\?\" + plain : @"\\?\UNC\" + plain[2..];
    }

    /// <summary>Whether Win32 normalisation of the plain form leaves every name as it is.</summary>
    private bool IsWin32Stable()
    {
        for (var i = 0; i < Segments.Length; i++)
        {
            var name = Segments[i];
            var unstable = i < Segments.Length - 1
                ? EndsInSinglePeriod(name)
                : name.EndsWith('.') || name.EndsWith(' ');
            if (unstable)
                return false;
        }
        return true;
    }

    private static List<string> ResolveRelative(IEnumerable<string> raw)
    {
        var segments = new List<string>();
        foreach (var part in raw)
        {
            if (part == ".")
                continue;
            if (part == "..")
            {
                if (segments.Count > 0)
                    segments.RemoveAt(segments.Count - 1);
                continue;
            }
            segments.Add(part);
        }
        return segments;
    }

    // GetFullPathName's trimming: one trailing period from every segment but the last; all trailing
    // periods and spaces from the last, unless the path ends in a separator. A last name made only
    // of periods and spaces disappears.
    private static void TrimLikeWin32(List<string> segments, bool endsInSeparator)
    {
        for (var i = 0; i < segments.Count; i++)
        {
            var isLast = i == segments.Count - 1 && !endsInSeparator;
            if (!isLast)
            {
                if (EndsInSinglePeriod(segments[i]))
                    segments[i] = segments[i][..^1];
                continue;
            }
            var trimmed = segments[i].TrimEnd('.', ' ');
            if (trimmed.Length == 0)
                segments.RemoveAt(i);
            else
                segments[i] = trimmed;
        }
    }

    private static bool EndsInSinglePeriod(string name) =>
        name.EndsWith('.') && !(name.Length >= 2 && name[^2] == '.');

    private static bool IsDriveRooted(string p) =>
        p.Length >= 3 && char.IsAsciiLetter(p[0]) && p[1] == ':' && p[2] == '\\';

    private static List<string> SplitSegments(string s) =>
        [.. s.Split('\\', StringSplitOptions.RemoveEmptyEntries)];

    private static string CheckRootName(string name, string what, string original)
    {
        if (name is "." or ".." || name.AsSpan().IndexOfAny(InvalidNameChars) >= 0)
            throw new PathFormatException($"'{original}' has an invalid UNC {what} name '{name}'.");
        return name;
    }

    private static void CheckNames(IEnumerable<string> segments, string original)
    {
        foreach (var name in segments)
        {
            if (name.Length == 0 || name is "." or "..")
                throw new PathFormatException($"'{original}' has an empty or relative name.");
            if (name.AsSpan().IndexOfAny(InvalidNameChars) >= 0)
                throw new PathFormatException($"'{original}' has a character Windows does not allow in a file name (one of < > : \" | ? *).");
        }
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
