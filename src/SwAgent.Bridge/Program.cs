namespace SwAgent.Bridge;

/// <summary>The bridge's entry point (build step 5 adds the tray, pipe server, sessions and worker lifecycle).</summary>
internal static class Program
{
    /// <summary>Placeholder: exits with code 1 (the bridge is not built yet).</summary>
    /// <param name="args">The command line.</param>
    /// <returns>1.</returns>
    [STAThread]
    private static int Main(string[] args)
    {
        _ = args;
        return 1;
    }
}
