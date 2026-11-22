using System.ComponentModel;
using System.Diagnostics;
using System.Security;
using Microsoft.Win32;

namespace SwAgent.Win32.Processes;

/// <summary>Machine-installed SolidWorks builds measured for private study desktop operation.</summary>
public static class StudyInstall
{
    private const string SetupKey = @"SOFTWARE\SolidWorks\SOLIDWORKS 2026\Setup";
    private const string ExecutableName = "SLDWORKS.exe";

    /// <summary>The measured SolidWorks API revision.</summary>
    public const string QualifiedRevision = "34.1.1";

    /// <summary>The exact installed study executable from the machine's SolidWorks setup.</summary>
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
            return IsMeasuredExecutable(path) ? path : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Validates the exact measured executable file revision before launching it.</summary>
    public static bool IsMeasuredExecutable(string path)
    {
        if (!string.Equals(Path.GetFileName(path), ExecutableName, StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            var file = FileVersionInfo.GetVersionInfo(path);
            return file.FileMajorPart == 34 && file.FileMinorPart == 1 && file.FileBuildPart == 1 && file.FilePrivatePart == 11 &&
                string.Equals(file.OriginalFilename, ExecutableName, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return false;
        }
    }
}
