using System.Globalization;
using SwAgent.Host.Sta;

namespace SwAgent.Smoke;

/// <summary>
/// <c>SwAgent.Smoke start-solidworks [--sw-year 2024|2026]</c>: starts a disposable SolidWorks for a test (a named test
/// instance, a live runner) the way Smoke starts its own (<see cref="OwnSolidWorks"/>: through WMI, not taking the
/// foreground), waits until its start-up has completed, answering the known informational startup messages by the
/// bridge's rule (SPEC/11 §14: the toolbar message, the second-session journal box) and naming any other dialog that holds
/// it, then lets go of it and leaves it running. Prints <c>pid=&lt;id&gt; startTicks=&lt;UTC ticks&gt; revision=&lt;revision&gt;</c>
/// for <c>--sw-pid</c> and the runners' identity checks. Exit codes: 0 started, 1 it did not complete its start-up (it is
/// left running), 2 bad arguments.
/// </summary>
internal static class StartSolidWorksCommand
{
    /// <summary>Runs the command.</summary>
    /// <param name="args">The arguments after the command name.</param>
    /// <returns>The exit code.</returns>
    public static async Task<int> RunAsync(string[] args)
    {
        var year = SolidWorksInstall.DefaultYear;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--sw-year" && i + 1 < args.Length && args[i + 1] is "2024" or "2026")
                year = args[++i];
            else
            {
                await Console.Error.WriteLineAsync("Usage: SwAgent.Smoke start-solidworks [--sw-year 2024|2026]").ConfigureAwait(false);
                return 2;
            }
        }
        using var sta = new StaRunner("SwAgent.Smoke start STA", new ComMessageFilter());
        try
        {
            using var solidWorks = await OwnSolidWorks.StartAsync(sta, SolidWorksInstall.Find(year), line => Console.Error.WriteLine(line)).ConfigureAwait(false);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"pid={solidWorks.Pid} startTicks={solidWorks.Started.UtcTicks} revision={solidWorks.Revision}"));
            return 0; // disposing lets go of it; it keeps running
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException)
        {
            await Console.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);
            return 1;
        }
    }
}
