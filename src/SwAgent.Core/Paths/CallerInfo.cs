using System.Text.Json.Serialization;
using SwAgent.Core.Ipc;

namespace SwAgent.Core.Paths;

/// <summary>Where an agent session runs, which decides how paths are read and written (DESIGN.md §6.1, §9).</summary>
[JsonConverter(typeof(StrictStringEnumConverter<CallerPlatform>))]
public enum CallerPlatform
{
    /// <summary>A Windows-native client: paths are Windows paths (Git Bash drive paths are accepted too).</summary>
    [JsonStringEnumMemberName("windows")]
    Windows,

    /// <summary>A client inside a WSL distro: POSIX paths are translated through the automount root and \\wsl.localhost.</summary>
    [JsonStringEnumMemberName("wsl")]
    Wsl,
}

/// <summary>
/// The caller a path belongs to: its platform and, for WSL, the distro and the automount root
/// (from <c>/etc/wsl.conf</c>, default <c>/mnt</c>). Carried in the hello and in every <c>run</c>
/// message (SPEC/01 §5.1, §11).
/// </summary>
/// <param name="Kind">The caller's platform.</param>
/// <param name="Distro">The WSL distro name (WSL callers only), as in <c>\\wsl.localhost\&lt;distro&gt;</c>.</param>
/// <param name="Automount">The WSL automount root (WSL callers only); <see langword="null"/> means <c>/mnt</c>.</param>
public sealed record CallerInfo(CallerPlatform Kind, string? Distro = null, string? Automount = null)
{
    /// <summary>The default WSL automount root.</summary>
    public const string DefaultAutomount = "/mnt";

    /// <summary>A Windows-native caller.</summary>
    public static CallerInfo Windows { get; } = new(CallerPlatform.Windows);

    /// <summary>A WSL caller, validated.</summary>
    /// <param name="distro">The distro name (<c>$WSL_DISTRO_NAME</c>).</param>
    /// <param name="automount">The automount root; <c>/mnt</c> by default.</param>
    /// <exception cref="ArgumentException">The distro or the automount root is not valid.</exception>
    public static CallerInfo Wsl(string distro, string automount = DefaultAutomount)
    {
        var caller = new CallerInfo(CallerPlatform.Wsl, distro, automount);
        caller.Validate();
        return caller;
    }

    /// <summary>Checks the fields fit together; a WSL caller needs a distro and an absolute automount root.</summary>
    /// <exception cref="ArgumentException">They do not.</exception>
    public void Validate()
    {
        switch (Kind)
        {
            case CallerPlatform.Windows:
                return;
            case CallerPlatform.Wsl:
                if (string.IsNullOrWhiteSpace(Distro) || Distro.AsSpan().IndexOfAny('\\', '/') >= 0)
                    throw new ArgumentException($"A WSL caller needs a distro name without slashes (got '{Distro}').", nameof(Distro));
                _ = AutomountSegments();
                return;
            default:
                throw new ArgumentException($"Unknown caller kind {Kind}.", nameof(Kind));
        }
    }

    /// <summary>The automount root split into its POSIX segments: <c>/mnt</c> is ["mnt"], <c>/</c> is [].</summary>
    internal string[] AutomountSegments()
    {
        var root = Automount ?? DefaultAutomount;
        if (!root.StartsWith('/'))
            throw new ArgumentException($"The WSL automount root must be an absolute POSIX path (got '{root}').", nameof(Automount));
        return PosixPath.Normalize(root);
    }
}
