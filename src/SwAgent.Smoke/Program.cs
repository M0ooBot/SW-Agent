namespace SwAgent.Smoke;

/// <summary>Smoke tests against a SolidWorks 2026 the tool starts itself (build step 10). Never run without the user's consent.</summary>
internal static class Program
{
    /// <summary>Placeholder: does nothing and exits with code 2.</summary>
    /// <param name="args">The command line.</param>
    /// <returns>2.</returns>
    private static int Main(string[] args)
    {
        _ = args;
        Console.Error.WriteLine("SwAgent.Smoke is not built yet (Phase A build step 10). It never starts SolidWorks in this state.");
        return 2;
    }
}
