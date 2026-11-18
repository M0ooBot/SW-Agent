using SwAgent.Core.Ipc;

namespace SwAgent.Shim;

/// <summary>
/// The shim's entry point (DESIGN.md §6.3, SPEC/01 §11): the agent-side stdio end of SW-Agent.
/// Exit codes: 0 the session ended (stdin closed) or the deny check ran; 1 the bridge's pipe
/// dropped, or the deny check could not read its input; 2 a usage error.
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

        var pipeName = Endpoints.AgentPipeName(CurrentUser.Sid(), command.Instance);
        return await AgentSession.RunAsync(command.Caller!, pipeName, stdin, stdout, Console.Error, CancellationToken.None).ConfigureAwait(false);
    }
}
