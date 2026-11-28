using SwAgent.Core;
using SwAgent.Core.Paths;

namespace SwAgent.Shim;

/// <summary>What the shim was asked to do.</summary>
internal enum ShimMode
{
    /// <summary>An agent session: relay to the bridge, or answer as the no-bridge MCP server.</summary>
    Agent,

    /// <summary>The PreToolUse deny check for SolidWorks files (SPEC/01 §10).</summary>
    DenyCheck,

    /// <summary>The Codex PreToolUse guard for shell commands and patches.</summary>
    CodexDenyCheck,

    /// <summary>The advisory PreToolUse hook for Claude Code shell commands.</summary>
    ShellWarning,
}

/// <summary>A parsed command line.</summary>
/// <param name="Mode">The mode.</param>
/// <param name="Caller">Who is calling (agent mode only).</param>
/// <param name="Instance">The test instance whose pipe to use (agent mode, Debug builds only), or null.</param>
/// <param name="WslRoot">The calling WSL distro's Windows path of <c>/</c> (shell hook modes, from the WSL hook scripts), or null.</param>
internal sealed record ShimCommand(ShimMode Mode, CallerInfo? Caller = null, string? Instance = null, string? WslRoot = null);

/// <summary>
/// The shim's command line (SPEC/01 §11, DESIGN.md §6.1). The caller is stated, never inferred:
/// <c>--caller windows</c>, or <c>--caller wsl --distro &lt;name&gt; --automount &lt;root&gt;</c>; or
/// <c>--deny-check</c> alone; or <c>--codex-deny-check</c> or <c>--shell-warning</c>, each optionally with
/// <c>--wsl-root &amp;lt;path&amp;gt;</c> (the WSL hook scripts pass <c>wslpath -w /</c>, so the hook can read the
/// distro's files; an empty value means none). Debug builds also take <c>--instance &lt;name&gt;</c> with
/// <c>--caller</c> (SPEC/01 §2); Release builds refuse it. Anything else is a usage error (exit 2).
/// </summary>
internal static class CommandLine
{
    /// <summary>The usage text.</summary>
    /// <param name="testSwitches">Whether this build takes the test switches.</param>
    /// <returns>The text, ending in a newline.</returns>
    public static string Usage(bool testSwitches) =>
        """
        usage: SwAgent.Shim --caller windows
               SwAgent.Shim --caller wsl --distro <name> --automount <root>
               SwAgent.Shim --deny-check
               SwAgent.Shim --codex-deny-check [--wsl-root <path>]
               SwAgent.Shim --shell-warning [--wsl-root <path>]

        """ + (testSwitches
            ? "  Debug build: --instance <name> with --caller connects to that test instance's bridge.\n"
            : string.Empty);

    /// <summary>Parses a command line.</summary>
    /// <param name="args">The arguments.</param>
    /// <param name="testSwitches">Whether to accept the Debug-only test switches.</param>
    /// <param name="command">The command, when valid.</param>
    /// <param name="error">Why not, when invalid.</param>
    /// <returns>Whether the command line is valid.</returns>
    public static bool TryParse(IReadOnlyList<string> args, bool testSwitches, out ShimCommand? command, out string? error)
    {
        ArgumentNullException.ThrowIfNull(args);
        command = null;
        error = null;
        if (args.Count == 0)
        {
            error = "--caller is required.";
            return false;
        }

        if (args.Any(arg => arg is "--deny-check" or "--codex-deny-check" or "--shell-warning"))
        {
            var shellHook = args[0] is "--codex-deny-check" or "--shell-warning";
            if (!(args.Count == 1 || (shellHook && args.Count == 3 && args[1] == "--wsl-root")))
            {
                error = args[0] is "--deny-check" or "--codex-deny-check" or "--shell-warning"
                    ? "Hook modes take no other options than --wsl-root <path> (--codex-deny-check and --shell-warning only)."
                    : "Hook modes come first and take no other options than --wsl-root <path>.";
                return false;
            }
            command = new ShimCommand(args[0] switch
            {
                "--deny-check" => ShimMode.DenyCheck,
                "--codex-deny-check" => ShimMode.CodexDenyCheck,
                _ => ShimMode.ShellWarning,
            }, WslRoot: args.Count == 3 && args[2].Length > 0 ? args[2] : null);
            return true;
        }

        string? caller = null, distro = null, automount = null, instance = null;
        for (var i = 0; i < args.Count; i++)
        {
            var name = args[i];
            ref var slot = ref caller;
            switch (name)
            {
                case "--caller":
                    break;
                case "--distro":
                    slot = ref distro;
                    break;
                case "--automount":
                    slot = ref automount;
                    break;
                case "--instance" when testSwitches:
                    slot = ref instance;
                    break;
                case "--instance":
                    error = "--instance is a test switch; only Debug builds take it.";
                    return false;
                default:
                    error = $"Unknown argument '{name}'.";
                    return false;
            }
            if (slot is not null)
            {
                error = $"{name} is given twice.";
                return false;
            }
            if (i + 1 >= args.Count)
            {
                error = $"{name} needs a value.";
                return false;
            }
            slot = args[++i];
        }

        if (instance is not null && !InstanceName.IsValid(instance))
        {
            error = $"'{instance}' is not a valid instance name (1-32 lower-case letters, digits or '-', not starting with '-').";
            return false;
        }

        switch (caller)
        {
            case null:
                error = "--caller is required.";
                return false;
            case "windows":
                if (distro is not null || automount is not null)
                {
                    error = "--distro and --automount belong to --caller wsl.";
                    return false;
                }
                command = new ShimCommand(ShimMode.Agent, CallerInfo.Windows, instance);
                return true;
            case "wsl":
                if (distro is null || automount is null)
                {
                    error = "--caller wsl needs --distro <name> and --automount <root>.";
                    return false;
                }
                try
                {
                    command = new ShimCommand(ShimMode.Agent, CallerInfo.Wsl(distro, automount), instance);
                    return true;
                }
                catch (ArgumentException ex)
                {
                    // The message without ArgumentException's " (Parameter '…')" suffix: it names a C# property, not an option.
                    error = ex.ParamName is null ? ex.Message : ex.Message.Replace($" (Parameter '{ex.ParamName}')", string.Empty, StringComparison.Ordinal);
                    return false;
                }
            default:
                error = $"--caller must be windows or wsl (got '{caller}').";
                return false;
        }
    }
}
