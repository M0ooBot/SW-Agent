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
    /// The final path of an existing file or folder, with every junction, symbolic link,
    /// <c>subst</c> drive, mapped drive and 8.3 short name resolved and the on-disk case;
    /// null when the path does not exist or cannot be opened.
    /// </summary>
    /// <param name="windowsPath">A normalised absolute Windows path.</param>
    /// <returns>The final path (any <c>\\?\</c> prefix is allowed), or null.</returns>
    string? TryGetFinalPath(string windowsPath);
}
