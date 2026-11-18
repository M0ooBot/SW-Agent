using System.Diagnostics;
using System.Runtime.InteropServices;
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
/// de-duplication, never for a destructive or gated operation: those use
/// <see cref="ResolveForGate"/>, which probes afresh within its own budget and reports the prefix
/// it could not reach (DESIGN.md §9, §12.3).</para>
/// <para>Paths on the WSL file system (<c>\\wsl.localhost\…</c>) compare case-insensitively too,
/// although Linux file names are case-sensitive.</para>
/// </remarks>
/// <param name="system">The file-system questions; a <see cref="TimeBoundedPathSystem"/> over <see cref="WindowsPathSystem"/> in production.</param>
public sealed class PathCanonicalizer(IPathSystem system)
{
    /// <summary>The gate's total budget for one identity probe (DESIGN.md §12.3).</summary>
    public static readonly TimeSpan GateBudget = TimeSpan.FromSeconds(10);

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

    /// <summary>
    /// The canonical form of an absolute Windows path, and whether it was verified: complete only
    /// when a prefix was found and no probe on the way failed or went unanswered. A probe that
    /// fails (access denied, a share that refused) is treated like a missing name for the lookup
    /// identity, but leaves it incomplete; so does a walk that reaches a root it cannot open.
    /// </summary>
    /// <param name="windowsPath">An absolute Windows path (normalised or not).</param>
    /// <returns>The canonical path and its completeness.</returns>
    /// <exception cref="PathFormatException">The input is not an absolute Windows path.</exception>
    public CanonicalPath Resolve(string windowsPath)
    {
        var path = WindowsPath.Parse(windowsPath);
        path = ResolveDrive(path);
        var complete = ResolveFinalPath(ref path);
        return new CanonicalPath(WithCanonicalHost(path).ToString(), complete);
    }

    private static WindowsPath WithCanonicalHost(WindowsPath path) =>
        path.IsUnc && string.Equals(path.Server, PathTranslator.LegacyWslHost, StringComparison.OrdinalIgnoreCase)
            ? path.WithServer(PathTranslator.WslHost)
            : path;

    /// <summary>
    /// The gate's identity for a path (DESIGN.md §12.3): every prefix the walk asks about is probed
    /// afresh (the skip list of unresponsive shares is neither consulted nor fed), and the whole walk
    /// shares one budget. Run in preflight, before the write slot is taken. The answer is complete
    /// only when a prefix was found and every probe before it said "not found"; a probe that fails
    /// (access denied, a share that refused), one that does not answer, the budget running out, or
    /// a root that cannot be opened all make it incomplete, with <see cref="CanonicalPath.Unreachable"/>
    /// naming the prefix and <see cref="CanonicalPath.Problem"/> saying why (with the Win32 code).
    /// The gate then refuses with <c>preflight_failed</c>.
    /// </summary>
    /// <param name="windowsPath">An absolute Windows path (normalised or not).</param>
    /// <param name="budget">The total time allowed; <see cref="GateBudget"/> when null.</param>
    /// <returns>The canonical path; when incomplete, <see cref="CanonicalPath.Unreachable"/> is set.</returns>
    /// <exception cref="PathFormatException">The input is not an absolute Windows path.</exception>
    /// <exception cref="InvalidOperationException">This canonicalizer's path system cannot run bounded fresh probes.</exception>
    public CanonicalPath ResolveForGate(string windowsPath, TimeSpan? budget = null)
    {
        if (system is not IBoundedPathSystem bounded)
            throw new InvalidOperationException("The gate's identity probe needs a path system that bounds its probes (IBoundedPathSystem).");
        var total = budget ?? GateBudget;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(total, TimeSpan.Zero, nameof(budget));
        var started = Stopwatch.GetTimestamp();

        var path = ResolveDrive(WindowsPath.Parse(windowsPath));
        for (var count = path.Segments.Length; count >= 0; count--)
        {
            var prefix = path.Take(count).ToString();
            var remaining = total - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
                return Unreached(path, prefix, $"the {total.TotalSeconds:0.#} s budget ran out before '{prefix}' was probed");
            var probe = bounded.ProbeFresh(prefix, remaining);
            switch (probe.Outcome)
            {
                case FinalPathOutcome.Found:
                    return new CanonicalPath(WithCanonicalHost(WindowsPath.Parse(probe.FinalPath!).Append(path.Segments[count..])).ToString(), true);
                case FinalPathOutcome.Unresponsive:
                    return Unreached(path, prefix, $"'{prefix}' did not answer within the {total.TotalSeconds:0.#} s budget");
                case FinalPathOutcome.Error:
                    return Unreached(path, prefix, $"'{prefix}' could not be opened: Win32 error {probe.ErrorCode} ({Marshal.GetPInvokeErrorMessage(probe.ErrorCode)})");
            }
        }
        var root = path.Take(0).ToString();
        return Unreached(path, root, $"the root '{root}' does not exist");

        static CanonicalPath Unreached(WindowsPath path, string prefix, string problem) =>
            new(WithCanonicalHost(path).ToString(), false, prefix, problem);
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
    // stuck file system, and asking again would only wait again. A probe that fails is passed over
    // like a missing name, but the result is then not verified.
    private bool ResolveFinalPath(ref WindowsPath path)
    {
        var failed = false;
        for (var count = path.Segments.Length; count >= 0; count--)
        {
            var probe = system.ProbeFinalPath(path.Take(count).ToString());
            switch (probe.Outcome)
            {
                case FinalPathOutcome.Found:
                    path = WindowsPath.Parse(probe.FinalPath!).Append(path.Segments[count..]);
                    return !failed;
                case FinalPathOutcome.Unresponsive:
                    return false;
                case FinalPathOutcome.Error:
                    failed = true;
                    break;
            }
        }
        return false; // not even the root could be opened
    }
}

/// <summary>A canonical path and whether it was fully resolved.</summary>
/// <param name="Path">The canonical path.</param>
/// <param name="Complete">
/// True when the identity was verified: a prefix was found and no probe on the way failed or went
/// unanswered. False otherwise: good for lookups, never for a destructive or gated operation.
/// </param>
/// <param name="Unreachable">From <see cref="PathCanonicalizer.ResolveForGate"/>, when incomplete: the prefix that could not be verified.</param>
/// <param name="Problem">From <see cref="PathCanonicalizer.ResolveForGate"/>, when incomplete: why, for the <c>preflight_failed</c> message (with the Win32 code when there is one).</param>
public readonly record struct CanonicalPath(string Path, bool Complete, string? Unreachable = null, string? Problem = null);
