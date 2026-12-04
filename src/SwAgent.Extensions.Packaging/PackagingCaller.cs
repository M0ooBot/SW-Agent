using SwAgent.Core.Paths;

namespace SwAgent.Extensions.Packaging;

/// <summary>The platform and path mapping used to translate an extension tool caller's arguments.</summary>
public sealed class PackagingCaller
{
    private PackagingCaller(CallerInfo caller) => Caller = caller;

    /// <summary>A caller supplying Windows paths.</summary>
    public static PackagingCaller Windows { get; } = new(CallerInfo.Windows);

    /// <summary>A WSL caller supplying paths in the given distro and drive automount root.</summary>
    /// <param name="distro">The WSL distribution name.</param>
    /// <param name="automount">The POSIX path under which Windows drives are mounted.</param>
    public static PackagingCaller Wsl(string distro, string automount = "/mnt") => new(CallerInfo.Wsl(distro, automount));

    internal CallerInfo Caller { get; }
}
