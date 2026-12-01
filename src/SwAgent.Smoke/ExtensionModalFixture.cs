using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using SwAgent.Host.Sta;
using SwAgent.Win32.Windows;

namespace SwAgent.Smoke;

/// <summary>Holds a test-owned SolidWorks box from a separate STA while a worker job spins.</summary>
internal static class ExtensionModalFixture
{
    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            return await HoldAsync(args).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The standalone fixture reports failures to its parent without Windows Error Reporting.
        catch (Exception error)
#pragma warning restore CA1031
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static async Task<int> HoldAsync(string[] args)
    {
        if (args is not [var pidText, var ticksText, var token, "--disposable"] ||
            !int.TryParse(pidText, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 0 ||
            !long.TryParse(ticksText, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) || ticks <= 0 ||
            !Guid.TryParseExact(token, "N", out _))
        {
            Console.Error.WriteLine("Usage: SwAgent.Smoke extension-modal-fixture <pid> <UTC start ticks> <32-digit token> --disposable");
            return 2;
        }

        using var process = Process.GetProcessById(pid);
        bool MatchesGeneration() => !process.HasExited &&
            string.Equals(process.ProcessName, "SLDWORKS", StringComparison.OrdinalIgnoreCase) &&
            process.StartTime.ToUniversalTime().Ticks == ticks;
        var detector = new Win32DialogDetector();
        if (!MatchesGeneration() || !Win32DialogDetector.Snapshot().Any(window => window.Pid == pid && window.Visible) ||
            detector.FindModal(pid) is not null)
            throw new InvalidOperationException("The pinned disposable SolidWorks must have a visible window and no modal dialog.");

        var text = $"SW-Agent X2 fixture {token}";
        using var sta = new StaRunner("SwAgent.Smoke extension fixture STA", new ComMessageFilter());
        var call = sta.RunAsync(() => MatchesGeneration() ? SmokeDialogs.Raise(pid, text) :
            throw new InvalidOperationException("The pinned SolidWorks generation changed."));
        SolidWorksDialog? dialog = null;
        var answered = false;
        try
        {
            dialog = await SmokeDialogs.WaitForFixtureAsync(pid, text, call).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The exact SolidWorks fixture dialog did not appear.");
            if (detector.FindModal(pid)?.Hwnd != dialog.Hwnd)
                throw new InvalidOperationException("The watchdog detector could not identify the fixture as modal.");

            Console.WriteLine(JsonSerializer.Serialize(new
            {
                pid, ticks, text, dialog.ClassName, title = dialog.Name,
                hwnd = dialog.Hwnd.ToString("X", CultureInfo.InvariantCulture),
            }));
            // A crashed parent closes stdin. Also bound the hold when a live parent stops responding.
            await Task.Run(Console.ReadLine).WaitAsync(TimeSpan.FromSeconds(100)).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (MatchesGeneration() && !call.IsCompleted)
                {
                    // A late lookup retries the exact test text within the pinned generation.
                    // The watchdog could now select a different window, which we never answer.
                    dialog ??= await SmokeDialogs.WaitForFixtureAsync(pid, text, call, TimeSpan.FromSeconds(8)).ConfigureAwait(false);
                    if (dialog is not null && MatchesGeneration() && !call.IsCompleted &&
                        await SmokeDialogs.PressOkAsync(pid, dialog, text, TimeSpan.FromSeconds(10), requireOpen: true).ConfigureAwait(false))
                    {
                        await call.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                        answered = true;
                    }
                }
            }
#pragma warning disable CA1031 // Report cleanup separately so the initial qualification failure survives.
            catch (Exception error)
#pragma warning restore CA1031
            {
                Console.Error.WriteLine($"Fixture cleanup failed: {error}");
            }
            if (answered)
                Console.WriteLine("Fixture answered.");
            else
                Console.Error.WriteLine($"Guarded cleanup did not confirm closure for '{text}'.");
        }
        return answered ? 0 : 1;
    }
}
