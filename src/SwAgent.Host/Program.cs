namespace SwAgent.Host;

/// <summary>The worker's entry point (build step 3 adds the STA runner, connection and jobs).</summary>
internal static class Program
{
    /// <summary>Placeholder: exits with code 1 (the worker is not built yet).</summary>
    /// <param name="args">The bridge's command line (<c>--pipe &lt;name&gt;</c>, Debug-only test switches).</param>
    /// <returns>1.</returns>
    [STAThread]
    private static int Main(string[] args)
    {
        _ = args;
        return 1;
    }
}
