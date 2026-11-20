using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using SwAgent.Core.Ipc;

namespace SwAgent.Smoke;

internal static class UiOwnershipProbe
{
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args.Length is < 2 or > 3 || args.Length == 3 && args[2] != "--hand" || !int.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 0)
        {
            Console.Error.WriteLine("Usage: SwAgent.Smoke ui-ownership-probe <sw-pid> <worker-exe> [--hand]");
            return 2;
        }

        using var process = Process.GetProcessById(pid);
        if (!string.Equals(process.ProcessName, "SLDWORKS", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"PID {pid} is not SolidWorks.");
        var start = new DateTimeOffset(process.StartTime);
        var runId = "ui-" + Guid.NewGuid().ToString("N")[..24];
        var timeout = TimeSpan.FromSeconds(60);
        await using var driver = await WorkerDriver.StartAsync(args[1], pid, runId).ConfigureAwait(false);
        var ready = await driver.ReadyAsync(timeout).ConfigureAwait(false);
        if (ready.State != ConnectionState.Attached || driver.LastState is not { } state || state.SwPid != pid || state.SwStart != start)
            throw new InvalidOperationException($"Worker did not attach to SolidWorks PID {pid} started {start:O}.");

        Console.WriteLine(JsonSerializer.Serialize(new { runId, pid, start, state.Revision }));
        if (args.Length == 2)
            return (await SendAsync(driver, pid, "automatic", timeout).ConfigureAwait(false)).Ok ? 0 : 1;

        var prepared = await SendAsync(driver, pid, "prepareHand", timeout).ConfigureAwait(false);
        if (!prepared.Ok)
            return 1;
        var takeover = false;
        var failed = false;
        try
        {
            Console.WriteLine("Perform the named hand action in SolidWorks, then press Enter to sample. Type done to close fixtures.");
            while (Console.ReadLine() is { } line && line != "done")
            {
                var sample = await SendAsync(driver, pid, "sampleHand", timeout).ConfigureAwait(false);
                failed |= !sample.Ok;
                takeover |= sample.Ok && sample.Value is { } value &&
                    value.GetProperty("coherent").GetBoolean() && value.GetProperty("preserved").GetBoolean() &&
                    value.GetProperty("selectionChanged").GetBoolean() &&
                    value.GetProperty("selectionDisposition").GetString() == "UserTookOver" &&
                    value.GetProperty("activationDisposition").GetString() == "UserTookOver";
            }
        }
        finally
        {
            var closed = await SendAsync(driver, pid, "closeHand", timeout).ConfigureAwait(false);
            failed |= !closed.Ok;
        }
        if (!takeover)
            Console.Error.WriteLine("The hand probe did not observe a coherent, preserved takeover.");
        return takeover && !failed ? 0 : 1;
    }

    private static async Task<ResultMessage> SendAsync(WorkerDriver driver, int pid, string action, TimeSpan timeout)
    {
        var id = await driver.SendTestJobAsync("uiOwnershipProbe", new { pid, action }).ConfigureAwait(false);
        var (result, _) = await driver.ResultAsync(id, timeout).ConfigureAwait(false);
        Console.WriteLine(JsonSerializer.Serialize(new { action, result }));
        return result;
    }
}
