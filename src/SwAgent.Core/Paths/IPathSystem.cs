namespace SwAgent.Core.Paths;

/// <summary>
/// The file-system questions canonical path identity needs (DESIGN.md §9). Injected into
/// <see cref="PathCanonicalizer"/> so the resolution rules are unit-testable without real
/// <c>subst</c> drives, mapped drives or junctions.
/// </summary>
public interface IPathSystem
{
    /// <summary>The target of a <c>subst</c> drive (<c>C:\work</c> or <c>\\server\share\x</c>), or null when the drive is not a <c>subst</c> drive.</summary>
    /// <param name="driveLetter">An upper-case drive letter.</param>
    /// <returns>The absolute Windows path the drive stands for, or null.</returns>
    string? GetSubstTarget(char driveLetter);

    /// <summary>The UNC root of a mapped network drive (<c>\\server\share</c>), connected or remembered, or null when the drive is not mapped.</summary>
    /// <param name="driveLetter">An upper-case drive letter.</param>
    /// <returns>The UNC path the drive is mapped to, or null.</returns>
    string? GetNetworkDriveTarget(char driveLetter);

    /// <summary>
    /// The final path of a file or folder, with every junction, symbolic link, <c>subst</c> drive,
    /// mapped drive and 8.3 short name resolved and the on-disk case.
    /// </summary>
    /// <param name="windowsPath">An absolute Windows path, as <c>WindowsPath.ToString()</c> gives it (plain or <c>\\?\</c> form).</param>
    /// <returns>Found with the final path (any <c>\\?\</c> prefix is allowed), Missing, or Unresponsive when the file system did not answer in time.</returns>
    FinalPathProbe ProbeFinalPath(string windowsPath);
}

/// <summary>
/// An <see cref="IPathSystem"/> that can also run a fresh probe with its own time limit, ignoring
/// whatever it remembers about unresponsive shares: the gate's identity probe
/// (<see cref="PathCanonicalizer.ResolveForGate"/>, DESIGN.md §12.3).
/// </summary>
public interface IBoundedPathSystem : IPathSystem
{
    /// <summary>Probes <paramref name="windowsPath"/> now, waiting at most <paramref name="timeout"/>, without consulting or feeding any skip list.</summary>
    /// <param name="windowsPath">An absolute Windows path, as <c>WindowsPath.ToString()</c> gives it.</param>
    /// <param name="timeout">The longest to wait.</param>
    /// <returns>Found, Missing, or Unresponsive when the file system did not answer in time.</returns>
    FinalPathProbe ProbeFresh(string windowsPath, TimeSpan timeout);
}

/// <summary>How a final-path probe ended.</summary>
public enum FinalPathOutcome
{
    /// <summary>The path exists; <see cref="FinalPathProbe.FinalPath"/> holds its final path.</summary>
    Found,

    /// <summary>The path does not exist or cannot be opened.</summary>
    Missing,

    /// <summary>The file system did not answer in time; nothing is known.</summary>
    Unresponsive,
}

/// <summary>The answer to <see cref="IPathSystem.ProbeFinalPath"/>.</summary>
/// <param name="Outcome">How the probe ended.</param>
/// <param name="FinalPath">The final path, when found.</param>
public readonly record struct FinalPathProbe(FinalPathOutcome Outcome, string? FinalPath = null)
{
    /// <summary>The path does not exist or cannot be opened.</summary>
    public static FinalPathProbe Missing => new(FinalPathOutcome.Missing);

    /// <summary>The file system did not answer in time.</summary>
    public static FinalPathProbe Unresponsive => new(FinalPathOutcome.Unresponsive);

    /// <summary>The path exists.</summary>
    /// <param name="finalPath">Its final path.</param>
    /// <returns>The probe.</returns>
    public static FinalPathProbe Found(string finalPath) => new(FinalPathOutcome.Found, finalPath);
}
