using SwAgent.Core;
using SwAgent.Core.Ipc;

namespace SwAgent.Shim;

/// <summary>
/// The shim's entry point (DESIGN.md §6.3, SPEC/01 §11, SPEC/02 §10): the agent-side stdio end of SW-Agent.
/// Exit codes for an agent session: 0 the session ended (stdin closed); 2 a usage error. It never exits because
/// the bridge is missing or went away. For <c>--deny-check</c>: 0 decided (allowed, or denied with the hook's
/// deny JSON on stdout); 2 blocked because it could not decide (the reason on stderr); never 1.
/// </summary>
internal static class Program
{
    /// <summary>Whether this build takes the test switches (Debug only, SPEC/01 §2).</summary>
#if DEBUG
    private const bool TestSwitches = true;
#else
    private const bool TestSwitches = false;
#endif

    /// <summary>Runs the shim.</summary>
    /// <param name="args">The command line.</param>
    /// <returns>The exit code.</returns>
    private static async Task<int> Main(string[] args)
    {
        if (!CommandLine.TryParse(args, TestSwitches, out var command, out var error))
        {
            await Console.Error.WriteLineAsync("SwAgent.Shim: " + error).ConfigureAwait(false);
            await Console.Error.WriteAsync(CommandLine.Usage(TestSwitches)).ConfigureAwait(false);
            return 2;
        }

        using var stdin = Console.OpenStandardInput();
        using var stdout = Console.OpenStandardOutput();
        if (command!.Mode == ShimMode.DenyCheck)
            return DenyCheck.Run(stdin, stdout, Console.Error);
        if (command.Mode is ShimMode.CodexDenyCheck or ShimMode.ShellWarning)
        {
            // The installed shim's data root keeps the hook's session markers and monitor records.
            var installed = ShellComWarning.InstalledDataRoot(AppContext.BaseDirectory);
            var client = command.Mode == ShimMode.CodexDenyCheck ? "codex" : "claude-code";
            var context = new ShellHookContext(client, installed?.HookSessionsDir, command.WslRoot, ShellComWarning.ReadSafetyMode(installed));
            void Record(string tool) => ShellComWarning.Record(client, tool, installed);
            return command.Mode == ShimMode.CodexDenyCheck
                ? CodexDenyCheck.Run(stdin, Console.Out, Console.Error, context, Record)
                : ShellComWarning.Run(stdin, Console.Out, context, Record);
        }

        var caller = command.Caller!;
        var sid = CurrentUser.Sid();
        var dataRoot = DataRoot.ForCurrentUser(command.Instance);
        var pipeName = Endpoints.AgentPipeName(sid, command.Instance);
        var hello = new AgentHello(ClientRole.Agent, HelloLine.ProtocolVersion, ShimVersion.Text, Guid.NewGuid().ToString(), caller.Kind, caller.Distro, caller.Automount);
        var timings = ShimTimings.Default;
        var quitByUser = dataRoot.QuitByUserPath;
        var startFailed = dataRoot.StartFailedPath;
        var policy = new StartPolicy(timings, () => File.Exists(quitByUser), () => BridgeStartMarkers.ReadStartFailed(startFailed));
        var catalog = ShimCatalog.Load(dataRoot.ToolsJsonPath, ShimVersion.Text, Console.Error);
        using var session = new ShimSession(
            new ShimSessionSetup(hello, catalog, timings),
            stdin,
            stdout,
            Console.Error,
            new NamedPipeProbe(pipeName),
            new BridgeConnector(pipeName),
            new ScheduledTaskTrigger(Endpoints.BridgeTaskName(sid, command.Instance)),
            policy,
            TimeProvider.System);
        return await session.RunAsync(CancellationToken.None).ConfigureAwait(false);
    }
}

/// <summary>The shim's version, as sent in the hello and the built-in <c>serverInfo</c>.</summary>
internal static class ShimVersion
{
    /// <summary>Major.minor.patch of the assembly version (the repository's &lt;Version&gt;).</summary>
    public static string Text { get; } = (typeof(ShimVersion).Assembly.GetName().Version ?? new Version(0, 0, 0)).ToString(3);
}
