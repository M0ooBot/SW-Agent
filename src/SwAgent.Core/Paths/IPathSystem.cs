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
    /// <returns>
    /// Found with the final path (any <c>\\?\</c> prefix is allowed); Missing only when the file
    /// system said the path does not exist; Error with the Win32 code for any other failure (access
    /// denied, a share that refused or does not exist); Unresponsive when it did not answer in time.
    /// </returns>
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
    /// <returns>As <see cref="IPathSystem.ProbeFinalPath"/>: Found, Missing, Error, or Unresponsive when the file system did not answer in time.</returns>
    FinalPathProbe ProbeFresh(string windowsPath, TimeSpan timeout);
}

/// <summary>How a final-path probe ended.</summary>
public enum FinalPathOutcome
{
    /// <summary>The path exists; <see cref="FinalPathProbe.FinalPath"/> holds its final path.</summary>
    Found,

    /// <summary>The file system said the path does not exist (file or path not found).</summary>
    Missing,

    /// <summary>The path could not be opened for another reason; <see cref="FinalPathProbe.ErrorCode"/> holds the Win32 code. Nothing is known about it.</summary>
    Error,

    /// <summary>The file system did not answer in time; nothing is known.</summary>
    Unresponsive,
}

/// <summary>The answer to <see cref="IPathSystem.ProbeFinalPath"/>.</summary>
/// <param name="Outcome">How the probe ended.</param>
/// <param name="FinalPath">The final path, when found.</param>
/// <param name="ErrorCode">The Win32 error code, for <see cref="FinalPathOutcome.Error"/>.</param>
public readonly record struct FinalPathProbe(FinalPathOutcome Outcome, string? FinalPath = null, int ErrorCode = 0)
{
    /// <summary>The file system said the path does not exist.</summary>
    public static FinalPathProbe Missing => new(FinalPathOutcome.Missing);

    /// <summary>The file system did not answer in time.</summary>
    public static FinalPathProbe Unresponsive => new(FinalPathOutcome.Unresponsive);

    /// <summary>The path exists.</summary>
    /// <param name="finalPath">Its final path.</param>
    /// <returns>The probe.</returns>
    public static FinalPathProbe Found(string finalPath) => new(FinalPathOutcome.Found, finalPath);

    /// <summary>The path could not be opened.</summary>
    /// <param name="errorCode">The Win32 error code.</param>
    /// <returns>The probe.</returns>
    public static FinalPathProbe Error(int errorCode) => new(FinalPathOutcome.Error, ErrorCode: errorCode);
}
