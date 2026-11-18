using SwAgent.Core.Paths;

namespace SwAgent;

/// <summary>Where the agent session that started a job runs.</summary>
public enum CallerKind
{
    /// <summary>A Windows-native client; paths are rendered as Windows paths.</summary>
    Windows,

    /// <summary>A client in a WSL distro; paths are rendered as POSIX paths where WSL can reach them.</summary>
    Wsl,
}

/// <summary>
/// The caller of the current job: decides how path strings are read (<see cref="SwPath"/>'s
/// conversion from <see cref="string"/>) and how paths are rendered in results.
/// </summary>
public sealed record CallerContext
{
    private CallerContext(CallerKind kind, string? distro, string? automountRoot)
    {
        Kind = kind;
        Distro = distro;
        AutomountRoot = automountRoot;
    }

    /// <summary>A Windows-native caller.</summary>
    public static CallerContext Windows { get; } = new(CallerKind.Windows, null, null);

    /// <summary>The caller's platform.</summary>
    public CallerKind Kind { get; }

    /// <summary>The WSL distro name, for a WSL caller; otherwise null.</summary>
    public string? Distro { get; }

    /// <summary>The WSL automount root (<c>/mnt</c> by default), for a WSL caller; otherwise null.</summary>
    public string? AutomountRoot { get; }

    /// <summary>A WSL caller.</summary>
    /// <param name="distro">The distro name, as in <c>\\wsl.localhost\&lt;distro&gt;</c>.</param>
    /// <param name="automountRoot">The automount root from <c>/etc/wsl.conf</c>; <c>/mnt</c> by default.</param>
    /// <returns>The caller.</returns>
    /// <exception cref="ArgumentException">The distro or the automount root is not valid.</exception>
    public static CallerContext Wsl(string distro, string automountRoot = CallerInfo.DefaultAutomount)
    {
        _ = CallerInfo.Wsl(distro, automountRoot); // validates
        return new CallerContext(CallerKind.Wsl, distro, automountRoot);
    }

    /// <summary>The same caller in SwAgent.Core's terms.</summary>
    internal CallerInfo ToCallerInfo() => Kind == CallerKind.Wsl
        ? new CallerInfo(CallerPlatform.Wsl, Distro, AutomountRoot)
        : CallerInfo.Windows;

    /// <summary>A Core caller in Kit's terms.</summary>
    internal static CallerContext FromCallerInfo(CallerInfo caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        caller.Validate();
        return caller.Kind == CallerPlatform.Wsl
            ? new CallerContext(CallerKind.Wsl, caller.Distro, caller.Automount ?? CallerInfo.DefaultAutomount)
            : Windows;
    }
}
