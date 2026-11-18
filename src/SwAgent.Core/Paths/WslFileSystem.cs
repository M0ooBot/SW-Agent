namespace SwAgent.Core.Paths;

/// <summary>How <see cref="WslFileSystem.Check"/> ended.</summary>
public enum WslCheckOutcome
{
    /// <summary>The path is verified not to be on the WSL file system.</summary>
    NotOnWsl,

    /// <summary>The path is on the WSL file system, as written or through what it leads to.</summary>
    OnWsl,

    /// <summary>Where the path leads could not be verified (a probe failed or did not answer).</summary>
    Unverified,
}

/// <summary>What <see cref="WslFileSystem.Check"/> found.</summary>
/// <param name="Outcome">How it ended.</param>
/// <param name="Location">For <see cref="WslCheckOutcome.OnWsl"/>: where on the WSL file system the path is (or leads).</param>
/// <param name="Problem">For <see cref="WslCheckOutcome.Unverified"/>: why it could not be verified.</param>
public readonly record struct WslCheck(WslCheckOutcome Outcome, string? Location = null, string? Problem = null)
{
    /// <summary>Verified not on the WSL file system.</summary>
    public static WslCheck NotOnWsl => new(WslCheckOutcome.NotOnWsl);
}

/// <summary>
/// Whether a path is on the WSL file system (DESIGN.md §9, spike 8): <c>\\wsl.localhost\…</c> or
/// <c>\\wsl$\…</c> as written, or once a <c>subst</c> drive, a mapped drive or a link on the way is
/// resolved. The lookup identity is used when it is complete; when it is not (a probe failed or did
/// not answer), the gate's fresh probe is tried (<see cref="PathCanonicalizer.ResolveForGate"/>), and
/// an identity that is still incomplete is <see cref="WslCheckOutcome.Unverified"/>: a caller that
/// must keep documents off the WSL file system refuses it.
/// </summary>
public static class WslFileSystem
{
    /// <summary>Checks one path.</summary>
    /// <param name="windowsPath">An absolute Windows path.</param>
    /// <param name="canonicalizer">The identity resolver; <see cref="PathCanonicalizer.Windows"/> in production (its path system must bound its probes).</param>
    /// <param name="gateBudget">The fresh probe's total budget; <see cref="PathCanonicalizer.GateBudget"/> when null.</param>
    /// <returns>What was found.</returns>
    /// <exception cref="PathFormatException">The input is not an absolute Windows path.</exception>
    public static WslCheck Check(string windowsPath, PathCanonicalizer canonicalizer, TimeSpan? gateBudget = null)
    {
        ArgumentNullException.ThrowIfNull(canonicalizer);
        if (PathTranslator.IsOnWslFileSystem(windowsPath))
            return new WslCheck(WslCheckOutcome.OnWsl, PathTranslator.NormalizeWindows(windowsPath));

        var identity = canonicalizer.Resolve(windowsPath);
        if (!identity.Complete && !PathTranslator.IsOnWslFileSystem(identity.Path))
            identity = canonicalizer.ResolveForGate(windowsPath, gateBudget);

        // A drive mapping or subst onto the WSL host is decisive even when what lies below did not answer.
        if (PathTranslator.IsOnWslFileSystem(identity.Path))
            return new WslCheck(WslCheckOutcome.OnWsl, identity.Path);
        if (!identity.Complete)
            return new WslCheck(WslCheckOutcome.Unverified, Problem: identity.Problem ?? $"'{identity.Unreachable ?? windowsPath}' could not be resolved");
        return WslCheck.NotOnWsl;
    }
}
