using System.Diagnostics;
using Microsoft.Win32;

namespace SwAgent.Smoke;

/// <summary>The selected SolidWorks installation and the matching standard fixture templates.</summary>
internal sealed record SolidWorksInstall(string Year, int Major, string Exe, string Templates)
{
    public const string DefaultYear = "2026";

    public static SolidWorksInstall Find(string year)
    {
        var major = year switch
        {
            "2024" => 32,
            "2026" => 34,
            _ => throw new ArgumentException($"Unsupported SolidWorks year: {year}.", nameof(year)),
        };
        var setupKey = $@"SOFTWARE\SolidWorks\SOLIDWORKS {year}\Setup";
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var setup = machine.OpenSubKey(setupKey);
        if (setup?.GetValue("SolidWorks Folder") is not string folder || !Path.IsPathFullyQualified(folder))
            throw new InvalidOperationException($@"SolidWorks {year} has no absolute SolidWorks Folder in HKLM\{setupKey}.");

        var exe = Path.Combine(folder, "SLDWORKS.exe");
        if (!File.Exists(exe))
            throw new FileNotFoundException($"The registered SolidWorks {year} executable is missing.", exe);
        var version = FileVersionInfo.GetVersionInfo(exe);
        if (version.FileMajorPart != major)
            throw new InvalidOperationException($"The registered SolidWorks {year} executable at {exe} has file version {version.FileVersion}; expected major {major}.");

        var templates = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "SOLIDWORKS", $"SOLIDWORKS {year}", "templates");
        var install = new SolidWorksInstall(year, major, exe, templates);
        _ = install.Template("Part.PRTDOT");
        _ = install.Template("Assembly.ASMDOT");
        return install;
    }

    public string Template(string name)
    {
        var path = Path.Combine(Templates, name);
        return File.Exists(path) ? path : throw new FileNotFoundException($"A SolidWorks {Year} template that the fixtures require is missing.", path);
    }
}
