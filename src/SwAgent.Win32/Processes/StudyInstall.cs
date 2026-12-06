using System.ComponentModel;
using System.Diagnostics;
using System.Security;
using Microsoft.Win32;

namespace SwAgent.Win32.Processes;

/// <summary>The machine-installed SolidWorks 2026 executable for private study desktop operation.</summary>
public static class StudyInstall
{
    private const string SetupKey = @"SOFTWARE\SolidWorks\SOLIDWORKS 2026\Setup";
    private const string ExecutableName = "SLDWORKS.exe";

    /// <summary>The installed SolidWorks 2026 study executable from the machine's setup.</summary>
    public static string? Discover()
    {
        try
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var setup = machine.OpenSubKey(SetupKey);
            if (setup?.GetValue("SolidWorks Folder") is not string directory || !Path.IsPathFullyQualified(directory))
                return null;
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var path = Path.GetFullPath(Path.Combine(directory, ExecutableName));
            if (programFiles.Length == 0 || !path.StartsWith(Path.TrimEndingDirectorySeparator(programFiles) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
                return null;
            return IsSupportedExecutable(path) ? path : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Validates that the executable is SolidWorks 2026 (file major 34) before launching it. Study desktop operation was
    /// measured on 34.1.1; like every route, that evidence covers every service pack of the major version. Pre-release
    /// (beta) builds are refused: their version resource is flagged pre-release or names more than a numeric version.
    /// </summary>
    public static bool IsSupportedExecutable(string path)
    {
        if (!string.Equals(Path.GetFileName(path), ExecutableName, StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            var file = FileVersionInfo.GetVersionInfo(path);
            return file.FileMajorPart == 34 && !file.IsPreRelease && IsReleaseVersion(file.ProductVersion) &&
                string.Equals(file.OriginalFilename, ExecutableName, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return false;
        }
    }

    /// <summary>The executable's exact file version, for the study evidence, or null when it cannot be read.</summary>
    public static string? FileVersion(string path)
    {
        try { return FileVersionInfo.GetVersionInfo(path).FileVersion; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception) { return null; }
    }

    /// <summary>Whether a product version string is a plain numeric release version such as 34.1.1.0011.</summary>
    public static bool IsReleaseVersion(string? productVersion) =>
        !string.IsNullOrEmpty(productVersion) && productVersion.Split('.') is { Length: >= 2 and <= 4 } parts &&
        parts.All(part => part.Length > 0 && part.All(char.IsAsciiDigit));
}
