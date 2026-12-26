using System.Globalization;
using Microsoft.Win32;

namespace SwAgent.Spikes;

/// <summary>The SolidWorks versions installed on the development machine (SPEC/00 "Machine and prerequisites").</summary>
public enum SwVersion
{
    Sw2024 = 2024,
    Sw2025 = 2025,
    Sw2026 = 2026,
}

public static class SwInstalls
{
    /// <summary>The install folder the version registered. Folders are named in installation order, so the name does not
    /// say the year and differs from one PC to another.</summary>
    public static string InstallDir(SwVersion version) => RegisteredDir(version)
        ?? throw new InvalidOperationException($"SolidWorks {(int)version} has no absolute SolidWorks Folder in HKLM\\{SetupKey(version)}.");

    private static string SetupKey(SwVersion version) => string.Create(CultureInfo.InvariantCulture, $@"SOFTWARE\SolidWorks\SOLIDWORKS {(int)version}\Setup");

    private static string? RegisteredDir(SwVersion version)
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var setup = machine.OpenSubKey(SetupKey(version));
        return setup?.GetValue("SolidWorks Folder") is string folder && Path.IsPathFullyQualified(folder) ? folder : null;
    }

    public static string Exe(SwVersion version) => Path.Combine(InstallDir(version), "SLDWORKS.exe");

    /// <summary>The major of <c>ISldWorks.RevisionNumber</c> ("34.0.0" for 2026).</summary>
    public static int Major(SwVersion version) => (int)version - 1992;

    /// <summary>That version's own templates, named explicitly (GOTCHAS §25: the default can be another year's,
    /// and in inches).</summary>
    public static string TemplateDir(SwVersion version) =>
        Path.Combine(@"C:\ProgramData\SOLIDWORKS", $"SOLIDWORKS {(int)version}", "templates");

    public static string PartTemplate(SwVersion version) => Path.Combine(TemplateDir(version), "Part.PRTDOT");

    public static string AssemblyTemplate(SwVersion version) => Path.Combine(TemplateDir(version), "Assembly.ASMDOT");

    public static string DrawingTemplate(SwVersion version) => Path.Combine(TemplateDir(version), "Drawing.DRWDOT");

    /// <summary>Which installed version an image path belongs to, if any.</summary>
    public static SwVersion? FromImagePath(string? imagePath)
    {
        if (string.IsNullOrEmpty(imagePath)) return null;
        foreach (var v in Enum.GetValues<SwVersion>())
        {
            if (RegisteredDir(v) is { } folder
                && string.Equals(Path.GetFullPath(imagePath), Path.GetFullPath(Path.Combine(folder, "SLDWORKS.exe")), StringComparison.OrdinalIgnoreCase))
                return v;
        }
        return null;
    }

    public static SwVersion Parse(string text) => text.Trim() switch
    {
        "2024" => SwVersion.Sw2024,
        "2025" => SwVersion.Sw2025,
        "2026" => SwVersion.Sw2026,
        _ => throw new ArgumentException($"Unknown SolidWorks version '{text}' (2024, 2025 or 2026)."),
    };
}
