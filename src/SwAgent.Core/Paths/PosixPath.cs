namespace SwAgent.Core.Paths;

/// <summary>Lexical handling of absolute POSIX paths (no file system access).</summary>
internal static class PosixPath
{
    /// <summary>
    /// Splits an absolute POSIX path into its segments, dropping empty and <c>.</c> segments and
    /// resolving <c>..</c> lexically (never above the root).
    /// </summary>
    public static string[] Normalize(string absolutePath)
    {
        var segments = new List<string>();
        foreach (var part in absolutePath.Split('/'))
        {
            if (part.Length == 0 || part == ".")
                continue;
            if (part == "..")
            {
                if (segments.Count > 0)
                    segments.RemoveAt(segments.Count - 1);
                continue;
            }
            segments.Add(part);
        }
        return [.. segments];
    }

    /// <summary>Joins segments into an absolute POSIX path; no segments is <c>/</c>.</summary>
    public static string Join(IEnumerable<string> segments) => "/" + string.Join('/', segments);
}
