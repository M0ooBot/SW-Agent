namespace SwAgent.Core.Paths;

/// <summary>
/// Translates paths between the forms a caller writes and the Windows paths SolidWorks uses
/// (DESIGN.md §9). Pure string logic: no file system access, so every form is unit-testable.
/// </summary>
/// <remarks>
/// <para>Inputs accepted, by rule:</para>
/// <list type="table">
/// <item><term><c>C:\…</c>, <c>\\server\share\…</c>, <c>\\wsl.localhost\&lt;distro&gt;\…</c> (any caller)</term><description>as is (normalised)</description></item>
/// <item><term><c>&lt;automount&gt;/&lt;drive&gt;/…</c> from a WSL caller</term><description><c>&lt;DRIVE&gt;:\…</c></description></item>
/// <item><term>any other absolute POSIX path from a WSL caller</term><description><c>\\wsl.localhost\&lt;distro&gt;\…</c></description></item>
/// <item><term><c>/&lt;drive&gt;/…</c> (Git Bash) from a Windows caller</term><description><c>&lt;DRIVE&gt;:\…</c></description></item>
/// </list>
/// <para>Relative paths are refused. Output renders a Windows path in the caller's style; a path a
/// WSL caller cannot reach as a POSIX path (a UNC share, another distro) stays a Windows path.</para>
/// </remarks>
public static class PathTranslator
{
    /// <summary>The UNC host Windows uses for WSL distros.</summary>
    public const string WslHost = "wsl.localhost";

    /// <summary>The older UNC host for WSL distros, still accepted.</summary>
    public const string LegacyWslHost = "wsl$";

    /// <summary>Translates a path in any accepted form to a normalised Windows path.</summary>
    /// <param name="path">The path as the caller wrote it.</param>
    /// <param name="caller">Who wrote it.</param>
    /// <returns>An absolute Windows path: <c>C:\…</c> or <c>\\server\share\…</c>.</returns>
    /// <exception cref="PathFormatException">The path is relative, malformed, or a form this caller cannot use.</exception>
    /// <exception cref="ArgumentException">The caller is not valid (a WSL caller without a distro).</exception>
    public static string ToWindows(string path, CallerInfo caller)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(caller);
        caller.Validate();
        WindowsPath.CheckCharacters(path);

        // "//server/share" from a Windows caller is a UNC path; from WSL it is a POSIX path.
        if (path.StartsWith('/') && !(caller.Kind == CallerPlatform.Windows && path.StartsWith("//", StringComparison.Ordinal)))
            return PosixToWindows(path, caller);

        return WindowsPath.Parse(path).ToString();
    }

    /// <summary>As <see cref="ToWindows"/>, without throwing for a refused path.</summary>
    /// <param name="path">The path as the caller wrote it.</param>
    /// <param name="caller">Who wrote it.</param>
    /// <param name="windowsPath">The Windows path, or null when refused.</param>
    /// <param name="error">Why it was refused, or null.</param>
    /// <returns>Whether the path was accepted.</returns>
    public static bool TryToWindows(string path, CallerInfo caller, out string? windowsPath, out string? error)
    {
        try
        {
            windowsPath = ToWindows(path, caller);
            error = null;
            return true;
        }
        catch (PathFormatException ex)
        {
            windowsPath = null;
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Renders a Windows path in the caller's style (DESIGN.md §9 outputs).</summary>
    /// <param name="windowsPath">An absolute Windows path.</param>
    /// <param name="caller">Who will read it.</param>
    /// <param name="drives">
    /// Answers whether a drive letter is a mapped network drive. WSL automounts fixed drives only,
    /// so a mapped drive has no <c>/mnt/&lt;drive&gt;</c> path. Null treats every drive as fixed (for
    /// tests); production passes <see cref="WindowsPathSystem"/>.
    /// </param>
    /// <returns>
    /// For a Windows caller, the normalised Windows path. For a WSL caller: a path on a fixed drive
    /// under the automount root (<c>/mnt/c/…</c>), a path in the caller's own distro as its POSIX
    /// path (<c>/home/…</c>), anything else (a mapped drive, a UNC share, another distro)
    /// unchanged as a Windows path, as is a path with a name Windows would change (kept in the
    /// <c>\\?\</c> form so it can be passed back).
    /// </returns>
    /// <exception cref="PathFormatException">The input is not an absolute Windows path.</exception>
    public static string ToCaller(string windowsPath, CallerInfo caller, IPathSystem? drives = null)
    {
        ArgumentNullException.ThrowIfNull(caller);
        caller.Validate();
        var parsed = WindowsPath.Parse(windowsPath);
        // A name the plain Windows form would change (a file "a.") only round-trips in the \\?\
        // form; its POSIX rendering could not be passed back, so WSL callers get that form too.
        if (caller.Kind == CallerPlatform.Windows || !parsed.IsWin32Stable())
            return parsed.ToString();

        if (parsed.IsDrive)
        {
            if (drives?.GetNetworkDriveTarget(parsed.Drive) is not null)
                return parsed.ToString();
            var drive = char.ToLowerInvariant(parsed.Drive).ToString();
            return PosixPath.Join([.. caller.AutomountSegments(), drive, .. parsed.Segments]);
        }

        if (IsWslHost(parsed.Server) && string.Equals(parsed.Share, caller.Distro, StringComparison.OrdinalIgnoreCase))
            return PosixPath.Join(parsed.Segments);

        return parsed.ToString();
    }

    /// <summary>Normalises an absolute Windows path lexically (separators, <c>.</c>, <c>..</c>, drive letter case, <c>\\?\</c> prefixes).</summary>
    /// <param name="windowsPath">An absolute Windows path.</param>
    /// <returns>The normalised path.</returns>
    /// <exception cref="PathFormatException">The input is not an absolute Windows path.</exception>
    public static string NormalizeWindows(string windowsPath) => WindowsPath.Parse(windowsPath).ToString();

    /// <summary>
    /// Whether an absolute Windows path is on the WSL file system: a UNC path whose server is
    /// <c>wsl.localhost</c> or <c>wsl$</c>, in any spelling Windows accepts (forward slashes, the
    /// <c>\\?\UNC\</c> and <c>\\.\UNC\</c> forms, any case). Lexical only: a drive mapped or linked to
    /// such a share is found by its canonical identity, not here (DESIGN.md §9).
    /// </summary>
    /// <param name="windowsPath">An absolute Windows path.</param>
    /// <returns>True when the path names the WSL file system.</returns>
    /// <exception cref="PathFormatException">The input is not an absolute Windows path.</exception>
    public static bool IsOnWslFileSystem(string windowsPath)
    {
        var parsed = WindowsPath.Parse(windowsPath);
        return parsed.IsUnc && IsWslHost(parsed.Server);
    }

    /// <summary>Whether a UNC server name is the WSL host (<c>wsl.localhost</c> or <c>wsl$</c>).</summary>
    /// <param name="server">The server part of a UNC path.</param>
    /// <returns>True for a WSL host name.</returns>
    public static bool IsWslHost(string? server) =>
        string.Equals(server, WslHost, StringComparison.OrdinalIgnoreCase)
        || string.Equals(server, LegacyWslHost, StringComparison.OrdinalIgnoreCase);

    private static string PosixToWindows(string path, CallerInfo caller)
    {
        if (path.Contains('\\', StringComparison.Ordinal))
            throw new PathFormatException($"'{path}' mixes POSIX and Windows separators.");
        var segments = PosixPath.Normalize(path);

        if (caller.Kind == CallerPlatform.Windows)
        {
            // Git Bash: /c/Users/… is C:\Users\…, and its names are Windows names, normalised as
            // Windows normalises them.
            if (segments.Length >= 1 && IsDriveLetter(segments[0]))
            {
                var windows = $"{segments[0]}:\\" + string.Join('\\', segments[1..]) + (path.EndsWith('/') ? "\\" : string.Empty);
                return WindowsPath.Parse(windows).ToString();
            }
            throw new PathFormatException(
                $"'{path}' is a POSIX path; from Windows give a Windows path (C:\\...) or a Git Bash drive path (/c/...).");
        }

        var root = caller.AutomountSegments();
        if (segments.Length > root.Length
            && segments.AsSpan(0, root.Length).SequenceEqual(root)
            && IsDriveLetter(segments[root.Length]))
        {
            var drive = segments[root.Length];
            return WindowsPath.Parse($"{drive}:\\").Append(segments[(root.Length + 1)..], path, posixNames: true).ToString();
        }

        return WindowsPath.Parse($"\\\\{WslHost}\\{caller.Distro}").Append(segments, path, posixNames: true).ToString();
    }

    private static bool IsDriveLetter(string segment) => segment.Length == 1 && char.IsAsciiLetter(segment[0]);
}
