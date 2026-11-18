namespace SwAgent.Shim;

/// <summary>The shim's entry point (build step 6 adds the handshake, relay and no-bridge mode).</summary>
internal static class Program
{
    private const string Usage = """
        usage: SwAgent.Shim --caller windows
               SwAgent.Shim --caller wsl --distro <name> --automount <root>
               SwAgent.Shim --deny-check
        (not built yet: Phase A build step 6)
        """;

    /// <summary>Placeholder: prints usage and exits with code 2, as every unrecognised command line will.</summary>
    /// <param name="args">The command line.</param>
    /// <returns>2.</returns>
    private static int Main(string[] args)
    {
        _ = args;
        Console.Error.WriteLine(Usage);
        return 2;
    }
}
