using System.Reflection;
using System.Runtime.Loader;
using Microsoft.Win32;
using IO = System.IO;

namespace SwAgent.Release;

/// <summary>Resolves the SolidWorks PIAs from the machine's licensed x64 installation.</summary>
internal static class InstalledInterop
{
    private static readonly Dictionary<string, string> PublicKeyTokens = new(StringComparer.Ordinal)
    {
        ["SolidWorks.Interop.sldworks"] = "7c4797c3e4eeac03",
        ["SolidWorks.Interop.swconst"] = "19f43e188e4269d8",
        ["SolidWorks.Interop.swcommands"] = "0fda92720ba7919f",
    };
    private static readonly (string Year, int Major)[] SupportedInstalls = [("2024", 32), ("2026", 34)];

    internal static string? PrerequisiteProblem() => FindDirectory() is null
        ? "Install SolidWorks 2024 or 2026 with its API interop, then choose Retry from the SW-Agent tray."
        : null;

    internal static void RegisterResolver() => AssemblyLoadContext.Default.Resolving += Resolve;

    private static string? FindDirectory()
    {
        foreach (var (year, major) in SupportedInstalls)
        {
            using var setup = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\SolidWorks\SOLIDWORKS {year}\Setup");
            if (setup?.GetValue("SolidWorks Folder") is not string folder || !IO.Path.IsPathFullyQualified(folder))
                continue;
            var redist = IO.Path.Combine(folder, "api", "redist");
            if (PublicKeyTokens.All(pia => IsInterop(redist, pia.Key, pia.Value, major)))
                return redist;
        }
        return null;
    }

    private static bool IsInterop(string directory, string name, string token, int major)
    {
        var file = IO.Path.Combine(directory, name + ".dll");
        if (!IO.File.Exists(file))
            return false;
        try
        {
            var assembly = AssemblyName.GetAssemblyName(file);
            return assembly.Name == name && assembly.Version?.Major == major &&
                Convert.ToHexStringLower(assembly.GetPublicKeyToken() ?? []) == token;
        }
        catch (Exception ex) when (ex is IO.IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return false;
        }
    }

    private static Assembly? Resolve(AssemblyLoadContext context, AssemblyName requested)
    {
        if (requested.Name is null || !PublicKeyTokens.ContainsKey(requested.Name) || FindDirectory() is not { } directory)
            return null;
        var file = IO.Path.Combine(directory, requested.Name + ".dll");
        var installed = AssemblyName.GetAssemblyName(file);
        if (installed.Version < requested.Version ||
            !(requested.GetPublicKeyToken() ?? []).AsSpan().SequenceEqual(installed.GetPublicKeyToken() ?? []))
            return null;
        return context.LoadFromAssemblyPath(file);
    }
}
