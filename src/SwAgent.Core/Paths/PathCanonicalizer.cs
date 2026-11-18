using System.Runtime.Versioning;

namespace SwAgent.Core.Paths;

/// <summary>
/// Computes a path's canonical identity for comparisons (DESIGN.md §9): the full path with
/// <c>subst</c> drives, mapped drives (to UNC), junctions and symbolic links resolved, compared
/// case-insensitively with <see cref="PathIdentity.Comparer"/>.
/// </summary>
/// <remarks>
/// <para>Steps: (1) a <c>subst</c> drive is replaced by its target (repeatedly, for a
/// <c>subst</c> onto another <c>subst</c> drive), and a mapped drive by its UNC root; (2) the longest
/// existing prefix of the path is replaced by its final path, which resolves links on the way
/// and fixes case, and the rest is appended unchanged, so a file that does not exist yet still gets
/// a stable identity; (3) <c>\\wsl$\</c> becomes <c>\\wsl.localhost\</c>.</para>
/// <para>Step 2 opens handles on the path; over a share that does not answer that can block for
/// tens of seconds, so production bounds it with <see cref="TimeBoundedPathSystem"/>. When a probe
/// does not answer, the walk stops and the identity is the result of step 1 only, marked
/// incomplete (<see cref="CanonicalPath.Complete"/>). Such an identity is good for lookups and
/// de-duplication, never for a destructive or gated operation: those resolve again with a fresh
/// probe and refuse when it is incomplete (DESIGN.md §9, §12).</para>
/// <para>Paths on the WSL file system (<c>\\wsl.localhost\…</c>) compare case-insensitively too,
/// although Linux file names are case-sensitive.</para>
/// </remarks>
/// <param name="system">The file-system questions; a <see cref="TimeBoundedPathSystem"/> over <see cref="WindowsPathSystem"/> in production.</param>
public sealed class PathCanonicalizer(IPathSystem system)
{
    private const int MaxSubstDepth = 26;

    /// <summary>
    /// The canonicalizer over the real Windows file system, with file-system probes bounded by
    /// <see cref="TimeBoundedPathSystem"/> (1.5 s; an unresponsive share skipped for a minute).
    /// For lookups only; see the remarks.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static PathCanonicalizer Windows { get; } = new(new TimeBoundedPathSystem(new WindowsPathSystem()));

    /// <summary>The canonical form of an absolute Windows path, complete or not.</summary>
    /// <param name="windowsPath">An absolute Windows path (normalised or not).</param>
    /// <returns>The canonical path; compare two of them with <see cref="PathIdentity.Comparer"/>.</returns>
    /// <exception cref="PathFormatException">The input is not an absolute Windows path.</exception>
    public string Canonicalize(string windowsPath) => Resolve(windowsPath).Path;

    /// <summary>The canonical form of an absolute Windows path, and whether every probe answered.</summary>
    /// <param name="windowsPath">An absolute Windows path (normalised or not).</param>
    /// <returns>The canonical path and its completeness.</returns>
    /// <exception cref="PathFormatException">The input is not an absolute Windows path.</exception>
    public CanonicalPath Resolve(string windowsPath)
    {
        var path = WindowsPath.Parse(windowsPath);
        path = ResolveDrive(path);
        var complete = ResolveFinalPath(ref path);
        if (path.IsUnc && string.Equals(path.Server, PathTranslator.LegacyWslHost, StringComparison.OrdinalIgnoreCase))
            path = path.WithServer(PathTranslator.WslHost);
        return new CanonicalPath(path.ToString(), complete);
    }

    /// <summary>Whether two absolute Windows paths name the same file or folder (for lookups; see the remarks).</summary>
    /// <param name="a">One path.</param>
    /// <param name="b">The other path.</param>
    /// <returns>True when their canonical forms are equal, ignoring case.</returns>
    public bool AreSame(string a, string b) => PathIdentity.Comparer.Equals(Canonicalize(a), Canonicalize(b));

    private WindowsPath ResolveDrive(WindowsPath path)
    {
        for (var depth = 0; depth < MaxSubstDepth && path.IsDrive; depth++)
        {
            var subst = system.GetSubstTarget(path.Drive);
            if (subst is not null)
            {
                path = WindowsPath.Parse(subst).Append(path.Segments);
                continue;
            }

            var unc = system.GetNetworkDriveTarget(path.Drive);
            if (unc is not null)
                path = WindowsPath.Parse(unc).Append(path.Segments);
            break;
        }
        return path;
    }

    // Walks from the full path towards the root; the first prefix that exists supplies the final
    // path. A probe that does not answer stops the walk: the shorter prefixes are on the same
    // stuck file system, and asking again would only wait again.
    private bool ResolveFinalPath(ref WindowsPath path)
    {
        for (var count = path.Segments.Length; count >= 0; count--)
        {
            var probe = system.ProbeFinalPath(path.Take(count).ToString());
            switch (probe.Outcome)
            {
                case FinalPathOutcome.Found:
                    path = WindowsPath.Parse(probe.FinalPath!).Append(path.Segments[count..]);
                    return true;
                case FinalPathOutcome.Unresponsive:
                    return false;
            }
        }
        return true;
    }
}

/// <summary>A canonical path and whether it was fully resolved.</summary>
/// <param name="Path">The canonical path.</param>
/// <param name="Complete">
/// True when every file-system probe answered. False when one did not, so links beyond the
/// drive mapping were not resolved: good for lookups, never for a destructive or gated operation.
/// </param>
public readonly record struct CanonicalPath(string Path, bool Complete);
