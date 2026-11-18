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
    private const string Corp = @"C:\Program Files\SOLIDWORKS Corp";

    /// <summary>The install folder. Each version went into its own folder, named in installation order.</summary>
    public static string InstallDir(SwVersion version) => version switch
    {
        SwVersion.Sw2024 => Path.Combine(Corp, "SOLIDWORKS (2)"),
        SwVersion.Sw2025 => Path.Combine(Corp, "SOLIDWORKS"),
        SwVersion.Sw2026 => Path.Combine(Corp, "SOLIDWORKS (3)"),
        _ => throw new ArgumentOutOfRangeException(nameof(version), version, null),
    };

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
            if (string.Equals(Path.GetFullPath(imagePath), Path.GetFullPath(Exe(v)), StringComparison.OrdinalIgnoreCase))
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
