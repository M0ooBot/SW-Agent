using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Windows.Threading;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Tray;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Bridge.Tests.Tray;

public sealed class OwnedStopDesktopTests
{
    [Fact]
    public async Task Capture_real_owned_stop_controls()
    {
        var driver = Environment.GetEnvironmentVariable("SWAGENT_OWNED_STOP_DRIVER");
        var output = Environment.GetEnvironmentVariable("SWAGENT_OWNED_STOP_CAPTURE");
        var dpi = Environment.GetEnvironmentVariable("SWAGENT_OWNED_STOP_NATIVE_DPI");
        Assert.SkipUnless(driver is not null && output is not null && dpi is "96" or "144",
            "Set the driver, capture folder, and native DPI on a dedicated interactive Windows desktop.");
        Assert.True(Path.IsPathFullyQualified(driver!));
        Assert.True(Path.IsPathFullyQualified(output!));

        const string instance = "f7-fixture";
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            Instance = instance,
            KillEnabled = true,
            WorkerArgs = ["--fake-ignore-cancel", "--fake-job-clock"],
            Supervisor = options => options with { StopJobWait = TimeSpan.FromSeconds(40) },
        });
        var plan = new OwnedStagePlan([new(null, "setup", 45_000), new(null, "saveMember", 45_000)]);
        using var payload = JsonDocument.Parse("""{}""");
        var job = bridge.Host.UserSlot.Scheduler.Submit(new JobRequest(
            "owned-stop-desktop", "test_owned_stop_hold", JobKind.Tool, payload.RootElement.Clone(), CallerInfo.Windows,
            new JobDeadlines(plan.ComputeMs, 60_000) { FollowBridgeClock = true }, JobResultReader.Client,
            StopMode: TrayStopMode.OwnedDocumentAct, OwnedStagePlan: plan));
        bool Holding() => bridge.Host.Supervisor.Snapshot() is
            { HoldOffDeadline: not null, HoldOffStage: "saveMember", CanForceStop: true };
        var observation = Stopwatch.StartNew();
        while (!Holding() && !job.IsDone && observation.Elapsed < TimeSpan.FromSeconds(10))
            await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.True(Holding(), string.Join(Environment.NewLine, bridge.Log.Lines));

        try
        {
            WriteApprovalRenderTests.RunSta(() =>
            {
                // This test is run alone. Establish PMv2 before creating any WPF or WinForms HWND.
                Assert.True(System.Windows.Forms.Application.SetHighDpiMode(System.Windows.Forms.HighDpiMode.PerMonitorV2));
                using var tray = new TrayIcon(bridge.Host, instance, () => { }, bridge.Log);
                var identity = TrayPresence.Identity(tray.NotifyIcon);
                Assert.NotNull(identity);
                var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                };
                foreach (var argument in new[]
                {
                    "-NoProfile", "-NonInteractive", "-File", driver!,
                    "-TargetPid", Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
                    "-IconWindow", identity.Value.Window.ToInt64().ToString(CultureInfo.InvariantCulture),
                    "-IconId", identity.Value.Id.ToString(CultureInfo.InvariantCulture),
                    "-Dpi", dpi!, "-OutputFolder", output!,
                })
                    start.ArgumentList.Add(argument);
                using var approval = Process.Start(start);
                Assert.NotNull(approval);
                var errors = approval.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
                var frame = new DispatcherFrame();
                var timeout = Stopwatch.StartNew();
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
                timer.Tick += (_, _) => frame.Continue = !approval.HasExited && timeout.Elapsed < TimeSpan.FromSeconds(60);
                timer.Start();
                try
                {
                    Dispatcher.PushFrame(frame);
                    Assert.True(approval.HasExited, "The desktop approval driver timed out.");
                    Assert.True(approval.ExitCode == 0, errors.GetAwaiter().GetResult());
                }
                finally
                {
                    timer.Stop();
                    if (!approval.HasExited)
                        approval.Kill();
                }
            }, TimeSpan.FromSeconds(70));
        }
        finally
        {
            // Release only this disposable fake worker after a capture failure.
            if (bridge.Host.Supervisor.Snapshot() is { RunningJob: { } running, WorkerGeneration: { } generation } &&
                running == job.Id)
                _ = await bridge.Host.Supervisor.ReleaseInputAsync(job.Id, generation);
        }

        await FakeWorkers.Until(() => job.IsDone, TimeSpan.FromSeconds(10), "the confirmed force stop");
        var result = Assert.IsType<SwAgent.Bridge.Tools.ToolResult>(job.Result);
        Assert.Equal(ErrorCode.Cancelled, result.Error);
        Assert.True(result.ToJson()["workerTerminated"]!.GetValue<bool>());
        File.WriteAllText(Path.Combine(output!, $"owned-act-result-{dpi}.json"), result.ToJson().ToJsonString());
        Assert.Contains(bridge.Log.Lines, line => line.Contains("worker.stopCancelsJob", StringComparison.Ordinal));
        Assert.Contains(bridge.Log.Lines, line => line.Contains("tray Force stop", StringComparison.Ordinal));
    }
}
