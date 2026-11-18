using System.Globalization;

namespace SwAgent.Spikes.Spike08;

/// <summary>Spike 8's command line.</summary>
internal sealed record Options
{
    /// <summary>Set only by --run-beside-existing-solidworks: the user's explicit confirmation (SPEC/00).</summary>
    public ForeignInstancePolicy Policy { get; init; } = ForeignInstancePolicy.Refuse;

    public SwVersion Version { get; init; } = SwVersion.Sw2026;

    /// <summary>A folder on the WSL filesystem, as Windows sees it (<c>\\wsl.localhost\&lt;distro&gt;\...</c> or
    /// <c>\\wsl$\&lt;distro&gt;\...</c>). The spike makes a new folder for the run inside it.</summary>
    public string WslRoot { get; init; } = "";

    /// <summary>Open / rebuild / close cycles per document and location (the first also saves and SaveAs-es).</summary>
    public int Repeats { get; init; } = 3;

    /// <summary>The longest one SolidWorks call may take before the spike stops measuring that location.</summary>
    public int CallTimeoutMinutes { get; init; } = 5;

    public const string Usage = """
        Spike08.WslPaths --wsl-root <folder> [options]

          --wsl-root <folder>               A folder on the WSL filesystem as Windows sees it, e.g.
                                            \\wsl.localhost\Ubuntu\home\<you>\SwAgentSpikes (from WSL:
                                            "$(wslpath -w ~)\SwAgentSpikes"). It must exist; the spike makes a new
                                            folder for the run inside it and writes only there.
          --repeats N                       Open/rebuild/close cycles per document and location (default 3).
          --call-timeout-minutes M          Give up on a location when one call takes longer (default 5).
          --run-beside-existing-solidworks  The user confirmed the spike may run while another SolidWorks is open.
          --version 2026|2025|2024          SolidWorks to start (default 2026, the test target).
        """;

    public static Options Parse(string[] args)
    {
        var o = new Options();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{a} needs a value.");
            o = a switch
            {
                "--run-beside-existing-solidworks" => o with { Policy = ForeignInstancePolicy.RunBesideConfirmedByUser },
                "--version" => o with { Version = SwInstalls.Parse(Next()) },
                "--wsl-root" => o with { WslRoot = Next() },
                "--repeats" => o with { Repeats = int.Parse(Next(), NumberStyles.None, CultureInfo.InvariantCulture) },
                "--call-timeout-minutes" => o with { CallTimeoutMinutes = int.Parse(Next(), NumberStyles.None, CultureInfo.InvariantCulture) },
                _ => throw new ArgumentException($"Unknown option {a}."),
            };
        }
        if (o.WslRoot.Length == 0) throw new ArgumentException("--wsl-root is required.");
        if (WslPaths.Split(o.WslRoot) is null)
            throw new ArgumentException($"--wsl-root must be under \\\\wsl.localhost\\<distro>\\ or \\\\wsl$\\<distro>\\, not '{o.WslRoot}'.");
        if (o.Repeats < 1 || o.CallTimeoutMinutes < 1) throw new ArgumentException("--repeats and --call-timeout-minutes must be at least 1.");
        return o;
    }
}

/// <summary>The two spellings Windows has for the WSL filesystem: <c>\\wsl.localhost\&lt;distro&gt;\…</c> (current) and
/// <c>\\wsl$\&lt;distro&gt;\…</c> (older, still served).</summary>
internal static class WslPaths
{
    private static readonly string[] Hosts = ["wsl.localhost", "wsl$"];

    /// <summary>The host and the rest of a WSL UNC path, or null if it is not one.</summary>
    public static (string Host, string Tail)? Split(string path)
    {
        if (!path.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        string tail = path[2..];
        int slash = tail.IndexOf('\\', StringComparison.Ordinal);
        if (slash <= 0) return null;
        string host = tail[..slash];
        string after = tail[(slash + 1)..];
        return Hosts.Contains(host, StringComparer.OrdinalIgnoreCase) && after.Length > 0 ? (host, after) : null;
    }

    /// <summary>The same folder through the other host name.</summary>
    public static string Alias(string path)
    {
        var (host, after) = Split(path) ?? throw new ArgumentException($"Not a WSL path: {path}", nameof(path));
        string other = string.Equals(host, "wsl$", StringComparison.OrdinalIgnoreCase) ? "wsl.localhost" : "wsl$";
        return $@"\\{other}\{after}";
    }
}
